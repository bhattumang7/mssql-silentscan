using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class LocalGlobalAggregateRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "LocalGlobalAggregate";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.Search1 | EngineStages.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 11;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelGroupBy { HasGroupingSets: false, GroupByCols.Count: > 0 } gb
        && gb.DistinctAggCols is not { Count: > 0 }
        && expr.ChildGroupIds.Count == 1
        && context.RequiredProperties.Parallel
        && context.CostContext.EffectiveDop > 1;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var gb = (RelGroupBy)expr.Op;
        var childId = expr.ChildGroupIds[0];
        var childGroup = context.Memo.GetGroup(childId);
        var group = context.Group;
        var ctx = context.CostContext;

        var childPlan = context.OptimizeChild(childId, RequiredProperties.AnyParallel);
        if (childPlan is null)
        {
            yield break;
        }

        var gbColNames = gb.GroupByCols
            .Select(c => context.Memo.ColRefs.Get(c).BaseColumnName ?? context.Memo.ColRefs.Get(c).DebugName)
            .ToList();

        var localEstGroups = Math.Min(childGroup.EstimatedRows, Math.Max(group.EstimatedRows, group.EstimatedRows * ctx.EffectiveDop));
        var hashOpts = new HashAggregateOptions(
            GroupRowBytes: group.AverageRowBytes,
            GroupKeyColumns: gb.GroupByCols.Count,
            HasAggregateExpressions: gb.HasAggregateExpressions);

        var localCost = OperatorCostModel.CostHashAggregate(childPlan.Node.Cost, childGroup.EstimatedRows, localEstGroups, ctx, hashOpts);
        var localNode = new PhysicalPlanNode(
            PhysicalOperatorKind.HashAggregate,
            $"Hash Match (Partial Aggregate {string.Join(", ", gbColNames)})",
            localEstGroups,
            group.AverageRowBytes,
            localCost,
            [childPlan.Node],
            new PhysicalPlanMetadata(HasAggregateExpressions: gb.HasAggregateExpressions) { GroupByColumns = gbColNames })
        {
            IsParallel = true,
        };

        var exchCost = OperatorCostModel.CostExchange(
            localCost,
            localEstGroups,
            group.AverageRowBytes,
            outputColumns: Math.Max(1, gb.OutputCols.Count),
            effectiveDop: ctx.EffectiveDop,
            new ExchangeOptions(IsOrderPreserving: false, HashKeyColumns: gb.GroupByCols.Count));
        var exchNode = new PhysicalPlanNode(
            PhysicalOperatorKind.ParallelExchange,
            gb.GroupByCols.Count == 0 ? "Parallelism (Gather Streams)" : "Parallelism (Repartition Streams)",
            localEstGroups,
            group.AverageRowBytes,
            exchCost,
            [localNode],
            new PhysicalPlanMetadata())
        {
            IsParallel = true,
        };

        var globalCost = OperatorCostModel.CostHashAggregate(exchCost, localEstGroups, group.EstimatedRows, ctx, hashOpts);
        var globalNode = new PhysicalPlanNode(
            PhysicalOperatorKind.HashAggregate,
            $"Hash Match (Aggregate {string.Join(", ", gbColNames)})",
            group.EstimatedRows,
            group.AverageRowBytes,
            globalCost,
            [exchNode],
            new PhysicalPlanMetadata(HasAggregateExpressions: gb.HasAggregateExpressions) { GroupByColumns = gbColNames })
        {
            IsParallel = true,
        };

        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(globalNode, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, IsParallel: true, IsBatchMode: false));
    }
}
