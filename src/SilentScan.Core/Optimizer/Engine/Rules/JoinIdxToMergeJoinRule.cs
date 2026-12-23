using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class JoinIdxToMergeJoinRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "JoinIdxToMergeJoin";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.TrivialPlan | EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(context);

        return JoinImplementationPromise.Merge(
            context.Memo.GetGroup(expr.ChildGroupIds[0]).EstimatedRows,
            context.Memo.GetGroup(expr.ChildGroupIds[1]).EstimatedRows);
    }

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelJoinIdx { Predicates.Count: > 0 } && expr.ChildGroupIds.Count == 2;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(context);

        var join = (RelJoinIdx)expr.Op;
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };
        var leftKeys = EquatableList.From(join.Predicates.Select(static predicate => new ColRefSortKey(predicate.LeftCol)).ToList());
        var rightKeys = EquatableList.From(join.Predicates.Select(static predicate => new ColRefSortKey(predicate.RightCol)).ToList());
        var left = context.OptimizeChild(expr.ChildGroupIds[0], context.JoinBitmaps(new RequiredProperties(leftKeys, parallel), JoinKind.Inner, 0, expr.ChildGroupIds[0], expr.ChildGroupIds[1]));
        var right = context.OptimizeChild(expr.ChildGroupIds[1], context.JoinBitmaps(new RequiredProperties(rightKeys, parallel), JoinKind.Inner, 1, expr.ChildGroupIds[1], expr.ChildGroupIds[0]));
        if (left is null || right is null)
        {
            yield break;
        }

        var predicateUnits = LoopJoinCostModel.ResidualPredicateUnits(join.Predicates.Count);
        var cost = OperatorCostModel.CostMergeJoin(
            new JoinChildInput(left.Node.Cost, left.Node.EstimatedRows, left.Node.AverageRowBytes),
            new JoinChildInput(right.Node.Cost, right.Node.EstimatedRows, right.Node.AverageRowBytes),
            join.Rows,
            ctx,
            new MergeJoinOptions(KeyColumnCount: join.Predicates.Count, PredicateUnits: predicateUnits));
        var node = new PhysicalPlanNode(
            PhysicalOperatorKind.MergeJoin,
            "Merge Join (Inner Join)",
            join.Rows,
            context.Group.AverageRowBytes,
            cost,
            [left.Node, right.Node],
            new PhysicalPlanMetadata(JoinKind: JoinKind.Inner)
            {
                JoinPredicates = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, context.Memo.ColRefs),
                IsIndexIntersection = true,
                JoinPredicateUnits = predicateUnits,
            })
        {
            IsParallel = parallel,
        };
        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(node, left.DeliveredOrder, ColRefSet.Empty, parallel, IsBatchMode: false));
    }
}
