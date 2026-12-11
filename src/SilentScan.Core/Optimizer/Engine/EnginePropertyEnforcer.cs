using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine;

public sealed record DeliveredPlan(
    PhysicalPlanNode Node,
    EquatableList<ColRefSortKey> DeliveredOrder,
    ColRefSet EqualityBound,
    bool IsParallel,
    bool IsBatchMode);

public static class EnginePropertyEnforcer
{
    public static DeliveredPlan Enforce(
        DeliveredPlan plan,
        RequiredProperties required,
        ColRefEquivalenceClasses equivalences,
        ColRefTable colRefs,
        CostModelContext costContext)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(required);
        ArgumentNullException.ThrowIfNull(equivalences);
        ArgumentNullException.ThrowIfNull(colRefs);
        ArgumentNullException.ThrowIfNull(costContext);

        var current = plan;

        var supportsBackwardScan = current.Node.Kind is PhysicalOperatorKind.IndexScan
            or PhysicalOperatorKind.IndexSeek
            or PhysicalOperatorKind.ClusteredIndexScan
            or PhysicalOperatorKind.ClusteredIndexSeek;
        if (required.RequiredOrder.Count > 0
            && !RequiredProperties.OrderSatisfies(
                current.DeliveredOrder,
                required.RequiredOrder,
                current.EqualityBound,
                equivalences,
                allowBackwardScan: supportsBackwardScan))
        {
            var sortCost = OperatorCostModel.CostSort(
                current.Node.Cost,
                current.Node.EstimatedRows,
                current.Node.AverageRowBytes,
                costContext,
                new SortOptions(BatchMode: current.IsBatchMode));
            var sortKeys = required.RequiredOrder
                .Select(k => new SortKey(colRefs.Get(k.ColRef).BaseColumnName ?? colRefs.Get(k.ColRef).DebugName, k.Descending))
                .ToList();
            var desc = $"Sort({string.Join(", ", sortKeys.Select(k => k.Descending ? $"{k.ColumnName} DESC" : k.ColumnName))})";
            var sortNode = new PhysicalPlanNode(
                PhysicalOperatorKind.Sort,
                desc,
                current.Node.EstimatedRows,
                current.Node.AverageRowBytes,
                sortCost,
                [current.Node],
                new PhysicalPlanMetadata())
            {
                DeliveredOrder = sortKeys,
                IsParallel = current.IsParallel,
                IsBatchMode = current.IsBatchMode,
                ActiveRowGoal = required.RowGoal,
            };
            current = current with { Node = sortNode, DeliveredOrder = required.RequiredOrder };
        }

        if (current.IsParallel != required.Parallel && costContext.EffectiveDop > 1)
        {
            var exchCost = OperatorCostModel.CostExchange(
                current.Node.Cost,
                current.Node.EstimatedRows,
                current.Node.AverageRowBytes,
                outputColumns: Math.Max(1, current.Node.AverageRowBytes / 8),
                effectiveDop: costContext.EffectiveDop,
                new ExchangeOptions(IsOrderPreserving: required.RequiredOrder.Count > 0));
            var desc = required.Parallel ? "Parallelism (Distribute Streams)" : "Parallelism (Gather Streams)";
            var exchNode = new PhysicalPlanNode(
                PhysicalOperatorKind.ParallelExchange,
                desc,
                current.Node.EstimatedRows,
                current.Node.AverageRowBytes,
                exchCost,
                [current.Node],
                new PhysicalPlanMetadata())
            {
                DeliveredOrder = current.Node.DeliveredOrder,
                IsParallel = required.Parallel,
                IsBatchMode = current.IsBatchMode,
                ActiveRowGoal = required.RowGoal,
            };
            current = current with { Node = exchNode, IsParallel = required.Parallel };
        }

        return current;
    }
}
