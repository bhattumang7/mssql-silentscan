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
        CostModelContext costContext,
        int outputColumns,
        bool childHasUnboundParameters)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(required);
        ArgumentNullException.ThrowIfNull(equivalences);
        ArgumentNullException.ThrowIfNull(colRefs);
        ArgumentNullException.ThrowIfNull(costContext);

        var current = plan;

        if (!current.IsParallel && required.Parallel && costContext.EffectiveDop > 1)
        {
            current = EnforceExchange(current, requiredParallel: true, sortColumns: 0, required.RowGoal, costContext, outputColumns);
        }

        var supportsBackwardScan = !current.IsParallel && SupportsBackwardScan(current.Node);
        if (required.RequiredOrder.Count > 0
            && !RequiredProperties.OrderSatisfies(
                current.DeliveredOrder,
                required.RequiredOrder,
                current.EqualityBound,
                equivalences,
                allowBackwardScan: supportsBackwardScan))
        {
            current = EnforceSort(current, required, colRefs, costContext, childHasUnboundParameters);
        }

        if (current.IsParallel != required.Parallel && costContext.EffectiveDop > 1)
        {
            current = EnforceExchange(
                current,
                required.Parallel,
                sortColumns: required.Parallel ? 0 : required.RequiredOrder.Count,
                required.RowGoal,
                costContext,
                outputColumns);
        }

        return current;
    }

    private static DeliveredPlan EnforceSort(
        DeliveredPlan current,
        RequiredProperties required,
        ColRefTable colRefs,
        CostModelContext costContext,
        bool childHasUnboundParameters)
    {
        var sortCost = OperatorCostModel.CostSort(
            current.Node.Cost,
            current.Node.EstimatedRows,
            current.Node.AverageRowBytes,
            costContext,
            new SortOptions(BatchMode: current.IsBatchMode, ChildHasUnboundParameters: childHasUnboundParameters));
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
        return current with { Node = sortNode, DeliveredOrder = required.RequiredOrder };
    }

    private static DeliveredPlan EnforceExchange(
        DeliveredPlan current,
        bool requiredParallel,
        int sortColumns,
        double rowGoal,
        CostModelContext costContext,
        int outputColumns)
    {
        var isOrderPreserving = sortColumns > 0;
        var exchCost = OperatorCostModel.CostExchange(
            current.Node.Cost,
            current.Node.EstimatedRows,
            current.Node.AverageRowBytes,
            outputColumns: outputColumns,
            effectiveDop: costContext.EffectiveDop,
            new ExchangeOptions(IsOrderPreserving: isOrderPreserving, CompatibilityLevel: costContext.CompatibilityLevel));
        var desc = requiredParallel ? "Parallelism (Distribute Streams)" : "Parallelism (Gather Streams)";
        var exchNode = new PhysicalPlanNode(
            PhysicalOperatorKind.ParallelExchange,
            desc,
            current.Node.EstimatedRows,
            current.Node.AverageRowBytes,
            exchCost,
            [current.Node],
            new PhysicalPlanMetadata { ExchangeOutputColumns = outputColumns })
        {
            DeliveredOrder = isOrderPreserving ? current.Node.DeliveredOrder : [],
            IsParallel = requiredParallel,
            IsBatchMode = current.IsBatchMode,
            ActiveRowGoal = rowGoal,
        };
        return current with
        {
            Node = exchNode,
            IsParallel = requiredParallel,
            DeliveredOrder = isOrderPreserving ? current.DeliveredOrder : EquatableList<ColRefSortKey>.Empty,
        };
    }

    private static bool SupportsBackwardScan(PhysicalPlanNode node) => node.Kind switch
    {
        PhysicalOperatorKind.IndexScan
            or PhysicalOperatorKind.IndexSeek
            or PhysicalOperatorKind.ClusteredIndexScan
            or PhysicalOperatorKind.ClusteredIndexSeek => true,
        PhysicalOperatorKind.Filter or PhysicalOperatorKind.KeyLookup =>
            node.Children.Count == 1 && SupportsBackwardScan(node.Children[0]),
        PhysicalOperatorKind.NestedLoopsJoin =>
            node.Children.Count == 2
            && node.Children[1].Kind == PhysicalOperatorKind.KeyLookup
            && SupportsBackwardScan(node.Children[0]),
        _ => false,
    };
}
