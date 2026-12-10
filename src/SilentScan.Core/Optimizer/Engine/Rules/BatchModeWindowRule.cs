using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class BatchModeWindowRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "BatchModeWindow";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStage Stages => EngineStage.Search1 | EngineStage.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 12;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelSequenceProject seq
        && expr.ChildGroupIds.Count == 1
        && context.CostContext.BatchModeEnabled
        && context.CeOptions.EffectiveCompatibilityLevel >= 150
        && (!seq.HasFramingClause || seq.IsWindowAggregate)
        && (context.Group.EstimatedRows >= CostConstants.BatchModeRowstoreThreshold
            || HasColumnstoreSource(context.Memo.GetGroup(expr.ChildGroupIds[0])));

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var seq = (RelSequenceProject)expr.Op;
        var childId = expr.ChildGroupIds[0];
        var group = context.Group;
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };

        var reqKeys = new List<ColRefSortKey>(seq.PartitionByCols.Count + seq.OrderBy.Count);
        foreach (var p in seq.PartitionByCols)
        {
            reqKeys.Add(new ColRefSortKey(p));
        }

        foreach (var o in seq.OrderBy)
        {
            reqKeys.Add(o);
        }

        var sortOrder = EquatableList.From(reqKeys);
        var childPlan = context.OptimizeChild(childId, new RequiredProperties(sortOrder, parallel, PreferBatchMode: true));
        if (childPlan is null)
        {
            yield break;
        }

        var speedup = ctx.EffectiveDop > 1 ? CostConstants.BatchModeCpuSpeedup : CostConstants.BatchModeSerialCpuSpeedup;
        var baseCost = OperatorCostModel.CostComputeScalar(childPlan.Node.Cost, group.EstimatedRows, ctx);
        var cpu = baseCost.CpuCost / speedup;
        var cost = new OperatorCost(0.0, cpu, childPlan.Node.Cost.SubtreeCost + cpu, childPlan.Node.Cost.MemoryGrantKb, childPlan.Node.Cost.SpillIoCost, 0.0, childPlan.Node.Cost.EffectiveSubtreeIoCost);

        var node = new PhysicalPlanNode(
            PhysicalOperatorKind.Filter,
            "Window Aggregate (Batch)",
            group.EstimatedRows,
            group.AverageRowBytes,
            cost,
            [childPlan.Node],
            new PhysicalPlanMetadata())
        {
            IsParallel = parallel,
            IsBatchMode = true,
        };

        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(node, sortOrder, childPlan.EqualityBound, parallel, IsBatchMode: true));
    }

    private static bool HasColumnstoreSource(EngineGroup childGroup) =>
        childGroup.SingleTable is { Indexes: { } idxs } && idxs.Any(i => i.IsColumnstore && !i.IsDisabled);
}
