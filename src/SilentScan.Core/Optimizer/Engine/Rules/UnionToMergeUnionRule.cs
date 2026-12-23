using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class UnionToMergeUnionRule : IEngineRule
{
    private const int MaximumInputs = 64;

    private const int MaximumRobustPlanInputs = 20;

    public int RuleId { get; set; }

    public string Name => "UnionToMergeUnion";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => EngineImplementationPromise.Default;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        (context.Memo.UnionForms & UnionHintForms.Merge) != 0
        && UnionArms.IsUnion(expr, context.Memo)
        && ReferenceEquals(expr, context.Group.Expressions[0]);

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var outputs = ((RelGroupBy)expr.Op).GroupByCols;
        if ((context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1)
            || UnionArms.Of(expr, context.Memo) is not { Count: <= MaximumInputs } arms
            || (context.Memo.RowLimit.RobustPlan && arms.Count > MaximumRobustPlanInputs)
            || UnionArms.RowWidth(outputs, context.Memo.ColRefs) is null)
        {
            yield break;
        }

        var keys = SortColumns(outputs, context.RequiredProperties.RequiredOrder);
        var children = new List<PhysicalPlanNode>(arms.Count);
        var unbound = false;
        foreach (var arm in arms)
        {
            var groupId = UnionArms.Distinct(arm, context);
            var input = context.Memo.GetGroup(groupId);
            unbound |= !input.Properties.OuterRefs.IsEmpty;
            var order = InputOrder(keys, outputs, arm, input);
            var childContext = LoopJoinChildContext.Rebind(context.RequiredProperties.Context, !input.Properties.OuterRefs.IsEmpty);
            var required = context.ForInput(new RequiredProperties(order, Parallel: false, Context: childContext), PhysicalOperatorKind.MergeUnion);
            if (context.OptimizeChild(groupId, required) is not { } child)
            {
                yield break;
            }

            children.Add(child.Node);
        }

        var group = context.Group;
        var cost = UnionArmsToConcatRule.MergeUnionCost(
            children,
            group.EstimatedRows,
            context.CostContext with { EffectiveDop = 1 },
            unbound);
        var node = new PhysicalPlanNode(
            PhysicalOperatorKind.MergeUnion,
            "Merge Join (Union)",
            group.EstimatedRows,
            group.AverageRowBytes,
            cost,
            children,
            new PhysicalPlanMetadata());
        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(node, keys, ColRefSet.Empty, IsParallel: false, IsBatchMode: false));
    }

    private static EquatableList<ColRefSortKey> SortColumns(EquatableList<ColRefId> outputs, EquatableList<ColRefSortKey> required)
    {
        var keys = required.All(key => outputs.Contains(key.ColRef))
            ? required.DistinctBy(static key => key.ColRef).ToList()
            : [];
        keys.AddRange(outputs.Where(column => !keys.Exists(key => key.ColRef == column)).Distinct().Select(static column => new ColRefSortKey(column)).ToList());
        return EquatableList.From(keys);
    }

    private static EquatableList<ColRefSortKey> InputOrder(
        EquatableList<ColRefSortKey> keys,
        EquatableList<ColRefId> outputs,
        UnionArm arm,
        EngineGroup input)
    {
        var order = new List<ColRefSortKey>(keys.Count);
        foreach (var key in keys)
        {
            var position = 0;
            while (outputs[position] != key.ColRef)
            {
                position++;
            }

            var column = arm.Columns[position];
            if (order.Exists(chosen => chosen.ColRef == column))
            {
                continue;
            }

            order.Add(new ColRefSortKey(column, key.Descending));
            if (input.Properties.HasUniqueKey(ColRefSet.From(order.Select(static chosen => chosen.ColRef))))
            {
                break;
            }
        }

        return EquatableList.From(order);
    }
}
