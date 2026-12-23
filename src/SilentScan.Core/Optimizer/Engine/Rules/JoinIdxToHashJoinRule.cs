using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class JoinIdxToHashJoinRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "JoinIdxToHashJoin";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.TrivialPlan | EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(context);

        return context.RequiredProperties.PreferBatchMode && context.CeOptions.EffectiveCompatibilityLevel < 150
            ? 0
            : JoinImplementationPromise.Hash(
                context.Memo.GetGroup(expr.ChildGroupIds[0]).EstimatedRows,
                context.Memo.GetGroup(expr.ChildGroupIds[1]).EstimatedRows);
    }

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelJoinIdx && expr.ChildGroupIds.Count == 2;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(context);

        var join = (RelJoinIdx)expr.Op;
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };
        var childRequired = new RequiredProperties(EquatableList<ColRefSortKey>.Empty, parallel);
        var left = context.OptimizeChild(expr.ChildGroupIds[0], context.JoinBitmaps(childRequired, JoinKind.Inner, 0, expr.ChildGroupIds[0], expr.ChildGroupIds[1]));
        var right = context.OptimizeChild(expr.ChildGroupIds[1], context.JoinBitmaps(childRequired, JoinKind.Inner, 1, expr.ChildGroupIds[1], expr.ChildGroupIds[0]));
        if (left is null || right is null)
        {
            yield break;
        }

        var cost = OperatorCostModel.CostHashJoin(
            new JoinChildInput(left.Node.Cost, left.Node.EstimatedRows, left.Node.AverageRowBytes),
            new JoinChildInput(right.Node.Cost, right.Node.EstimatedRows, right.Node.AverageRowBytes),
            join.Rows,
            ctx,
            EngineAccessHelper.UnderRowGoal(
                new HashJoinOptions(HashKeyColumns: join.Predicates.Count, BuildKeysDistinct: true, BuildRecordWidth: RecordWidth(join.BuildColumns, context.Memo.ColRefs), PredicateUnits: LoopJoinCostModel.ResidualPredicateUnits(join.Predicates.Count)),
                right.Node.EstimatedRows,
                join.Rows,
                context.RequiredProperties.RowGoal));
        var node = new PhysicalPlanNode(
            PhysicalOperatorKind.HashJoin,
            "Hash Match (Inner Join)",
            join.Rows,
            context.Group.AverageRowBytes,
            cost,
            [left.Node, right.Node],
            new PhysicalPlanMetadata(JoinKind: JoinKind.Inner)
            {
                JoinPredicates = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, context.Memo.ColRefs),
                IsIndexIntersection = true,
                JoinPredicateUnits = LoopJoinCostModel.ResidualPredicateUnits(join.Predicates.Count),
            })
        {
            IsParallel = parallel,
            ActiveRowGoal = cost.Lines is null ? 0.0 : context.RequiredProperties.RowGoal,
        };
        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(node, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, parallel, IsBatchMode: false));
    }

    private static double? RecordWidth(ColRefSet? columns, ColRefTable colRefs)
    {
        if (columns is not { } built)
        {
            return null;
        }

        var records = built.ToList().Select(id => RecordColumn.From(colRefs.Get(id).Type)).ToList();
        return records.TrueForAll(static record => record is not null)
            ? HashRecordWidth.Compute(records.OfType<RecordColumn>().ToList())
            : null;
    }
}
