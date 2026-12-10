using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class JoinToMergeJoinRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "JoinToMergeJoin";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStage Stages => EngineStage.Search1 | EngineStage.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) =>
        context.ForceMerge ? 30 : 12;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (!context.AllowMergeJoin || expr.Op is not RelJoin join || expr.ChildGroupIds.Count != 2 || join.IsApply)
        {
            return false;
        }

        if ((context.ForceLoop || context.ForceHash) && !context.ForceMerge)
        {
            return false;
        }

        return join.Predicates.Any(p => p.Operator == ComparisonOperator.Equal);
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var join = (RelJoin)expr.Op;
        var eqPreds = join.Predicates.Where(p => p.Operator == ComparisonOperator.Equal).ToList();
        var leftKeys = EquatableList.From(eqPreds.Select(p => new ColRefSortKey(p.LeftCol)));
        var rightKeys = EquatableList.From(eqPreds.Select(p => new ColRefSortKey(p.RightCol)));

        var leftId = expr.ChildGroupIds[0];
        var rightId = expr.ChildGroupIds[1];
        var leftGroup = context.Memo.GetGroup(leftId);
        var rightGroup = context.Memo.GetGroup(rightId);
        var group = context.Group;
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };

        var leftPlan = context.OptimizeChild(leftId, new RequiredProperties(leftKeys, parallel));
        var rightPlan = context.OptimizeChild(rightId, new RequiredProperties(rightKeys, parallel));
        if (leftPlan is null || rightPlan is null)
        {
            yield break;
        }

        var isManyToMany = group.EstimatedRows > Math.Max(leftGroup.EstimatedRows, rightGroup.EstimatedRows);
        var mergeOpts = new MergeJoinOptions(
            IsManyToMany: isManyToMany,
            DistinctGroups: Math.Max(1.0, Math.Min(leftGroup.EstimatedRows, rightGroup.EstimatedRows)),
            IsFullOuter: join.Kind == JoinKind.FullOuter);

        var cost = OperatorCostModel.CostMergeJoin(
            new JoinChildInput(leftPlan.Node.Cost, leftGroup.EstimatedRows, leftGroup.AverageRowBytes),
            new JoinChildInput(rightPlan.Node.Cost, rightGroup.EstimatedRows, rightGroup.AverageRowBytes),
            group.EstimatedRows,
            ctx,
            mergeOpts);

        var joinPreds = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, context.Memo.ColRefs);
        var node = new PhysicalPlanNode(
            PhysicalOperatorKind.MergeJoin,
            $"Merge Join ({join.Kind})",
            group.EstimatedRows,
            group.AverageRowBytes,
            cost,
            [leftPlan.Node, rightPlan.Node],
            new PhysicalPlanMetadata(JoinKind: join.Kind) { IsManyToMany = isManyToMany, JoinPredicates = joinPreds })
        {
            IsParallel = parallel,
        };

        var deliveredOrder = join.Kind is JoinKind.Inner or JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi
            ? leftKeys
            : EquatableList<ColRefSortKey>.Empty;
        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(node, deliveredOrder, ColRefSet.Empty, parallel, IsBatchMode: false));
    }
}
