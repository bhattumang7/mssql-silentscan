using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class ParallelJoinExchangeRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "ParallelJoinExchange";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.Search1 | EngineStages.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 13;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelJoin join
        && expr.ChildGroupIds.Count == 2
        && !join.IsApply
        && !context.ForceLoop
        && !context.ForceMerge
        && join.Predicates.Any(p => p.Operator == ComparisonOperator.Equal)
        && context.RequiredProperties.Parallel
        && context.CostContext.EffectiveDop > 1;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var join = (RelJoin)expr.Op;
        var leftId = expr.ChildGroupIds[0];
        var rightId = expr.ChildGroupIds[1];
        var leftGroup = context.Memo.GetGroup(leftId);
        var rightGroup = context.Memo.GetGroup(rightId);
        var group = context.Group;
        var ctx = context.CostContext;

        var buildPlan = context.OptimizeChild(leftId, RequiredProperties.AnyParallel);
        var probePlan = context.OptimizeChild(rightId, RequiredProperties.AnyParallel);
        if (buildPlan is null || probePlan is null)
        {
            yield break;
        }

        var eqCount = join.Predicates.Count(p => p.Operator == ComparisonOperator.Equal);
        var joinPreds = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, context.Memo.ColRefs);

        var leftRepartCost = OperatorCostModel.CostExchange(
            buildPlan.Node.Cost, leftGroup.EstimatedRows, leftGroup.AverageRowBytes,
            Math.Max(1, leftGroup.Properties.OutputCols.Count), ctx.EffectiveDop,
            new ExchangeOptions(HashKeyColumns: eqCount, HashKeyBytes: eqCount * 8));
        var rightRepartCost = OperatorCostModel.CostExchange(
            probePlan.Node.Cost, rightGroup.EstimatedRows, rightGroup.AverageRowBytes,
            Math.Max(1, rightGroup.Properties.OutputCols.Count), ctx.EffectiveDop,
            new ExchangeOptions(HashKeyColumns: eqCount, HashKeyBytes: eqCount * 8));

        var leftRepartNode = new PhysicalPlanNode(
            PhysicalOperatorKind.ParallelExchange,
            "Parallelism (Repartition Streams)",
            leftGroup.EstimatedRows,
            leftGroup.AverageRowBytes,
            leftRepartCost,
            [buildPlan.Node],
            new PhysicalPlanMetadata { ExchangeHashKeyColumns = eqCount })
        {
            IsParallel = true,
        };
        var rightRepartNode = new PhysicalPlanNode(
            PhysicalOperatorKind.ParallelExchange,
            "Parallelism (Repartition Streams)",
            rightGroup.EstimatedRows,
            rightGroup.AverageRowBytes,
            rightRepartCost,
            [probePlan.Node],
            new PhysicalPlanMetadata { ExchangeHashKeyColumns = eqCount })
        {
            IsParallel = true,
        };

        var batchMode = ctx.BatchModeEnabled
            && (buildPlan.IsBatchMode
                || probePlan.IsBatchMode
                || Math.Max(leftGroup.EstimatedRows, rightGroup.EstimatedRows) >= CostConstants.BatchModeRowstoreThreshold);

        var hashCost = OperatorCostModel.CostHashJoin(
            new JoinChildInput(leftRepartCost, leftGroup.EstimatedRows, leftGroup.AverageRowBytes),
            new JoinChildInput(rightRepartCost, rightGroup.EstimatedRows, rightGroup.AverageRowBytes),
            group.EstimatedRows,
            ctx,
            new HashJoinOptions(HashKeyColumns: eqCount, IsFullOuter: join.Kind == JoinKind.FullOuter, BatchMode: batchMode));
        var repartHashNode = new PhysicalPlanNode(
            PhysicalOperatorKind.HashJoin,
            $"Hash Match ({join.Kind})",
            group.EstimatedRows,
            group.AverageRowBytes,
            hashCost,
            [leftRepartNode, rightRepartNode],
            new PhysicalPlanMetadata(JoinKind: join.Kind) { JoinPredicates = joinPreds })
        {
            IsParallel = true,
            IsBatchMode = batchMode,
        };

        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(repartHashNode, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, IsParallel: true, IsBatchMode: batchMode));

        if (join.Kind is JoinKind.Inner or JoinKind.RightOuter
            && leftGroup.EstimatedRows * 10.0 < rightGroup.EstimatedRows)
        {
            var broadcastCost = OperatorCostModel.CostExchange(
                buildPlan.Node.Cost, leftGroup.EstimatedRows * ctx.EffectiveDop, leftGroup.AverageRowBytes,
                Math.Max(1, leftGroup.Properties.OutputCols.Count), ctx.EffectiveDop);
            var broadcastNode = new PhysicalPlanNode(
                PhysicalOperatorKind.ParallelExchange,
                "Parallelism (Broadcast Streams)",
                leftGroup.EstimatedRows,
                leftGroup.AverageRowBytes,
                broadcastCost,
                [buildPlan.Node],
                new PhysicalPlanMetadata())
            {
                IsParallel = true,
            };

            var bHashCost = OperatorCostModel.CostHashJoin(
                new JoinChildInput(broadcastCost, leftGroup.EstimatedRows, leftGroup.AverageRowBytes),
                new JoinChildInput(probePlan.Node.Cost, rightGroup.EstimatedRows, rightGroup.AverageRowBytes),
                group.EstimatedRows,
                ctx,
                new HashJoinOptions(HashKeyColumns: eqCount, IsFullOuter: join.Kind == JoinKind.FullOuter, BatchMode: batchMode));
            var bHashNode = new PhysicalPlanNode(
                PhysicalOperatorKind.HashJoin,
                $"Hash Match ({join.Kind})",
                group.EstimatedRows,
                group.AverageRowBytes,
                bHashCost,
                [broadcastNode, probePlan.Node],
                new PhysicalPlanMetadata(JoinKind: join.Kind) { JoinPredicates = joinPreds })
            {
                IsParallel = true,
                IsBatchMode = batchMode,
            };

            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(bHashNode, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, IsParallel: true, IsBatchMode: batchMode));
        }
    }
}
