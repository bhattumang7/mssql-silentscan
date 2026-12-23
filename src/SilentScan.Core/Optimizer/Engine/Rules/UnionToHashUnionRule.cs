using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class UnionToHashUnionRule : IEngineRule
{
    private const int MaximumInputs = 20;

    public int RuleId { get; set; }

    public string Name => "UnionToHashUnion";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => EngineImplementationPromise.Default;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        (context.Memo.UnionForms & UnionHintForms.Hash) != 0
        && UnionArms.IsUnion(expr, context.Memo)
        && ReferenceEquals(expr, context.Group.Expressions[0]);

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        if ((context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1)
            || UnionArms.Of(expr, context.Memo) is not { Count: <= MaximumInputs } arms)
        {
            yield break;
        }

        var written = Enumerable.Range(0, arms.Count).ToArray();
        if (Build(expr, context, arms, written) is { } plan)
        {
            yield return EngineSubstitute.FromPhysical(plan);
        }

        var sorted = UnionArms.SortByCard(arms, context.Memo);
        if (!sorted.SequenceEqual(written) && Build(expr, context, arms, sorted) is { } reordered)
        {
            yield return EngineSubstitute.FromPhysical(reordered);
        }
    }

    private static DeliveredPlan? Build(EngineGroupExpr expr, EngineRuleContext context, List<UnionArm> arms, int[] order)
    {
        var outputs = ((RelGroupBy)expr.Op).GroupByCols;
        if (UnionArms.RowWidth(outputs, context.Memo.ColRefs) is not { } width)
        {
            return null;
        }

        var children = new List<PhysicalPlanNode>(order.Length);
        var unbound = false;
        for (var i = 0; i < order.Length; i++)
        {
            var arm = arms[order[i]];
            var groupId = i == 0 ? arm.GroupId : UnionArms.Distinct(arm, context);
            var input = context.Memo.GetGroup(groupId);
            unbound |= !input.Properties.OuterRefs.IsEmpty;
            var childContext = LoopJoinChildContext.Rebind(context.RequiredProperties.Context, !input.Properties.OuterRefs.IsEmpty);
            var required = new RequiredProperties(EquatableList<ColRefSortKey>.Empty, Parallel: false, Context: childContext);
            required = i == 0
                ? context.ForHashBuildInput(required, input)
                : context.ForInput(required, PhysicalOperatorKind.HashUnion);
            if (context.OptimizeChild(groupId, required) is not { } child)
            {
                return null;
            }

            children.Add(child.Node);
        }

        var group = context.Group;
        var first = arms[order[0]];
        var columns = first.Columns.Distinct().ToList();
        var firstGroup = context.Memo.GetGroup(first.GroupId);
        var distinct = GroupByAndSetOpCeCalculator.EstimateGroupBy(firstGroup.Stats, columns, false, context.CeOptions).EstimatedRows;
        var buildRows = children[0].EstimatedRows;
        var keys = columns.Select(context.Memo.ColRefs.Get).Select(static column => new HashKeyColumn(column.Type, column.IsNullable)).ToList();
        var costContext = context.CostContext with { EffectiveDop = 1 };
        var local = HashUnionCost.Local(
            new HashUnionLocalInput(
                buildRows,
                children.Sum(static child => child.EstimatedRows) - buildRows,
                group.EstimatedRows,
                distinct,
                width,
                columns.Count,
                HashKeyTypes.IsFastHash(keys)),
            costContext);
        var cost = HashUnionCost.Combine(
            children.Select(static child => child.Cost).ToList(),
            local,
            group.EstimatedRows,
            unbound,
            children.Max(static child => child.Cost.MemoryGrantKb));
        var node = new PhysicalPlanNode(
            PhysicalOperatorKind.HashUnion,
            "Hash Match (Union)",
            group.EstimatedRows,
            group.AverageRowBytes,
            cost,
            children,
            new PhysicalPlanMetadata { IsCorrelatedJoin = unbound });
        return new DeliveredPlan(node, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, IsParallel: false, IsBatchMode: false);
    }
}
