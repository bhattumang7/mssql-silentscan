using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class JoinToHashJoinRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "JoinToHashJoin";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) =>
        context.ForceHash ? 30 : 14;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelJoin join || expr.ChildGroupIds.Count != 2 || join.IsApply)
        {
            return false;
        }

        if ((context.ForceLoop || context.ForceMerge) && !context.ForceHash)
        {
            return false;
        }

        if (!context.ForceHash)
        {
            return JoinEquiKeyAvailability.HasKeys(join, context.Memo.GetGroup(expr.ChildGroupIds[0]), context.Memo.GetGroup(expr.ChildGroupIds[1]));
        }

        return join.Predicates.Any(p => p.Operator == ComparisonOperator.Equal);
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var join = (RelJoin)expr.Op;
        var leftId = expr.ChildGroupIds[0];
        var rightId = expr.ChildGroupIds[1];
        var leftGroup = context.Memo.GetGroup(leftId);
        var rightGroup = context.Memo.GetGroup(rightId);
        var group = context.Group;
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        if (parallel && join.Predicates.Any(p => p.Operator == ComparisonOperator.Equal))
        {
            yield break;
        }

        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };

        var buildContext = LoopJoinChildContext.Rebind(
            context.RequiredProperties.Context, !leftGroup.Properties.OuterRefs.IsEmpty);
        var probeContext = LoopJoinChildContext.Rebind(
            context.RequiredProperties.Context, !rightGroup.Properties.OuterRefs.IsEmpty);
        var buildReq = new RequiredProperties(EquatableList<ColRefSortKey>.Empty, parallel, Context: buildContext);
        var probeRowGoal = EngineAccessHelper.ResolveHashJoinProbeRowGoal(join.Kind, rightGroup.EstimatedRows, group.EstimatedRows, context.RequiredProperties.RowGoal);
        var probeReq = new RequiredProperties(EquatableList<ColRefSortKey>.Empty, parallel, probeRowGoal, Context: probeContext);
        var buildPlan = context.OptimizeChild(leftId, buildReq);
        var probePlan = context.OptimizeChild(rightId, probeReq);
        if (buildPlan is null || probePlan is null)
        {
            yield break;
        }

        var batchMode = ctx.BatchModeEnabled
            && BatchModeRowstoreJoinHeuristic.IsPromising(leftGroup, rightGroup, join, context.Memo.ColRefs)
            && Costing.EngineOperatorCostVerifier.SupportsBatchModeTypes(
                context.Group.Properties.OutputCols,
                context.Memo.ColRefs,
                allowMaxStringOrBinaryLob: context.CeOptions.EffectiveCompatibilityLevel >= 170);
        var hashOpts = HashJoinOptionsFactory.Create(join, leftGroup, rightGroup, context, batchMode);

        var cost = OperatorCostModel.CostHashJoin(
            new JoinChildInput(buildPlan.Node.Cost, leftGroup.EstimatedRows, leftGroup.AverageRowBytes),
            new JoinChildInput(probePlan.Node.Cost, rightGroup.EstimatedRows, rightGroup.AverageRowBytes),
            group.EstimatedRows,
            ctx,
            hashOpts);

        var joinPreds = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, context.Memo.ColRefs);
        var node = new PhysicalPlanNode(
            PhysicalOperatorKind.HashJoin,
            $"Hash Match ({join.Kind})",
            group.EstimatedRows,
            group.AverageRowBytes,
            cost,
            [buildPlan.Node, probePlan.Node],
            new PhysicalPlanMetadata(JoinKind: join.Kind) { JoinPredicates = joinPreds })
        {
            IsParallel = parallel,
            IsBatchMode = batchMode,
        };

        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(node, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, parallel, batchMode));
    }
}
