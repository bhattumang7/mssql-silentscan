using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;
using JoinHint = Microsoft.SqlServer.TransactSql.ScriptDom.JoinHint;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class JoinToHashJoinRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "JoinToHashJoin";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) =>
        JoinImplementationPromise.ForHash((RelJoin)expr.Op, expr, context);

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelJoin join || expr.ChildGroupIds.Count != 2 || join.IsApply || !join.Allows(JoinHint.Hash))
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

        var batchMode = ctx.BatchModeEnabled
            && BatchModeRowstoreJoinHeuristic.IsPromising(leftGroup, rightGroup, join, context.Memo.ColRefs)
            && Costing.EngineOperatorCostVerifier.SupportsBatchModeTypes(
                context.Group.Properties.OutputCols,
                context.Memo.ColRefs,
                allowMaxStringOrBinaryLob: context.CeOptions.EffectiveCompatibilityLevel >= 170);
        var buildContext = LoopJoinChildContext.Rebind(
            context.RequiredProperties.Context, !leftGroup.Properties.OuterRefs.IsEmpty);
        var probeContext = LoopJoinChildContext.Rebind(
            context.RequiredProperties.Context, !rightGroup.Properties.OuterRefs.IsEmpty);
        var buildReq = new RequiredProperties(EquatableList<ColRefSortKey>.Empty, parallel, Context: buildContext);
        var probeReq = new RequiredProperties(EquatableList<ColRefSortKey>.Empty, parallel, Context: probeContext);
        var buildRequired = context.JoinBitmaps(buildReq, join.Kind, 0, leftId, rightId) with { PreferBatchMode = batchMode };
        var probeRequired = context.JoinBitmaps(probeReq, join.Kind, 1, rightId, leftId) with { PreferBatchMode = batchMode };
        if (batchMode)
        {
            probeRequired = context.ProbeBitmaps(probeRequired, join, leftId, rightId);
        }

        var eqPreds = join.Predicates.Where(static p => p.Operator == ComparisonOperator.Equal).ToList();
        var hasResidual = eqPreds.Count > 0 && EngineAccessHelper.HasResidual(join, eqPreds);
        var withoutResidual = hasResidual
            ? EngineAccessHelper.EstimateWithoutResidual(join, eqPreds, leftGroup, rightGroup, context)
            : (JoinWithoutResidualEstimate?)null;
        var bitmaps = context.RequiredProperties.Bitmaps;
        var bitmapExponent = bitmaps.Total == 0 ? (int?)null : bitmaps.Total;
        var outputRows = bitmaps.Reduce(group.EstimatedRows);
        var probeRowGoal = EngineAccessHelper.ResolveHashJoinProbeRowGoal(
            join.Kind,
            probeRequired.Bitmaps.Reduce(rightGroup.EstimatedRows),
            outputRows,
            context.RequiredProperties.RowGoal,
            withoutResidual,
            bitmapExponent);
        probeRequired = probeRequired with { RowGoal = probeRowGoal };
        var rowGoalCost = context.RequiredProperties.RowGoal > 0.0
            ? EngineAccessHelper.ResolveHashJoinRowGoal(
                join.Kind,
                probeRequired.Bitmaps.Reduce(rightGroup.EstimatedRows),
                outputRows,
                context.RequiredProperties.RowGoal,
                withoutResidual,
                bitmapExponent) with
            {
                BuildUnbound = !leftGroup.Properties.OuterRefs.IsEmpty,
                ProbeUnbound = !rightGroup.Properties.OuterRefs.IsEmpty,
            }
            : null;

        buildRequired = context.ForHashBuildInput(buildRequired, leftGroup);
        probeRequired = context.ForJoinInput(probeRequired, rightGroup);
        var buildPlan = context.OptimizeChild(leftId, buildRequired);
        var probePlan = context.OptimizeChild(rightId, probeRequired);
        if (buildPlan is null || probePlan is null)
        {
            yield break;
        }

        var hashOpts = HashJoinOptionsFactory.Create(join, leftGroup, rightGroup, context, batchMode) with
        {
            RowGoal = rowGoalCost,
            WithoutResidual = withoutResidual,
            BitmapExponent = bitmapExponent,
        };

        var cost = OperatorCostModel.CostHashJoin(
            new JoinChildInput(buildPlan.Node.Cost, buildRequired.Bitmaps.Reduce(leftGroup.EstimatedRows), leftGroup.AverageRowBytes),
            new JoinChildInput(probePlan.Node.Cost, probeRequired.Bitmaps.Reduce(rightGroup.EstimatedRows), rightGroup.AverageRowBytes),
            outputRows,
            ctx,
            hashOpts);

        var joinPreds = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, context.Memo.ColRefs);
        var node = new PhysicalPlanNode(
            PhysicalOperatorKind.HashJoin,
            $"Hash Match ({join.Kind})",
            outputRows,
            group.AverageRowBytes,
            cost,
            [buildPlan.Node, probePlan.Node],
            new PhysicalPlanMetadata(JoinKind: join.Kind)
            {
                JoinPredicates = joinPreds,
                IsCorrelatedJoin = !group.Properties.OuterRefs.IsEmpty,
                HasResidual = hasResidual,
                JoinWithoutResidual = withoutResidual,
                OutputBitmapExponent = bitmapExponent,
                JoinPredicateUnits = hashOpts.PredicateUnits,
            })
        {
            IsParallel = parallel,
            IsBatchMode = batchMode,
            ActiveRowGoal = cost.Lines is null ? 0.0 : context.RequiredProperties.RowGoal,
        };

        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(node, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, parallel, batchMode));
    }
}
