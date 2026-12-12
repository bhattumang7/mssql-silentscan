using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;

namespace SilentScan.Core.Optimizer.Engine.Costing;

public sealed record OperatorCostAudit(
    bool IsConsistent,
    double ComputedSubtreeCost,
    double ReportedSubtreeCost,
    int NodeCount,
    int BatchModeNodeCount,
    int ParallelNodeCount);

public static class EngineOperatorCostVerifier
{
    public static OperatorCostAudit AuditPlan(PhysicalPlanNode root, CostModelContext ctx)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(ctx);

        var nodeCount = 0;
        var batchCount = 0;
        var parallelCount = 0;
        var allConsistent = true;
        var computed = ComputeBottomUp(root, ref nodeCount, ref batchCount, ref parallelCount, ref allConsistent);

        return new OperatorCostAudit(
            allConsistent && Math.Abs(computed - root.Cost.SubtreeCost) <= Math.Max(1e-4, root.Cost.SubtreeCost * 0.05),
            computed,
            root.Cost.SubtreeCost,
            nodeCount,
            batchCount,
            parallelCount);
    }

    public static bool IsBatchModeEligible(PhysicalPlanNode node, CostModelContext ctx, int compatibilityLevel)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(ctx);

        if (node.Kind is not (
            PhysicalOperatorKind.HashJoin
            or PhysicalOperatorKind.HashAggregate
            or PhysicalOperatorKind.Sort
            or PhysicalOperatorKind.WindowAggregate))
        {
            return false;
        }

        if (node.Kind == PhysicalOperatorKind.HashJoin
            && node.Details.JoinPredicates is { Count: > 0 } preds
            && !preds.Any(p => p.Operator == SilentScan.Core.Optimizer.Cardinality.ComparisonOperator.Equal))
        {
            return false;
        }

        if (HasColumnstoreDescendant(node) && ctx.ColumnstoreBatchModeEnabled && compatibilityLevel >= 110)
        {
            return true;
        }

        return ctx.BatchModeEnabled
            && compatibilityLevel >= 150
            && node.EstimatedRows >= CostConstants.BatchModeRowstoreThreshold;
    }

    private static bool HasColumnstoreDescendant(PhysicalPlanNode node) =>
        node.Details.Index is { IsColumnstore: true, IsDisabled: false }
        || node.Children.Any(HasColumnstoreDescendant);

    private static double ComputeBottomUp(
        PhysicalPlanNode node,
        ref int nodeCount,
        ref int batchCount,
        ref int parallelCount,
        ref bool allConsistent)
    {
        nodeCount++;
        if (node.IsBatchMode)
        {
            batchCount++;
        }

        if (node.IsParallel)
        {
            parallelCount++;
        }

        if (double.IsNaN(node.Cost.SubtreeCost) || double.IsInfinity(node.Cost.SubtreeCost) || node.Cost.SubtreeCost < 0.0)
        {
            allConsistent = false;
        }

        var childrenSum = 0.0;
        foreach (var child in node.Children)
        {
            childrenSum += ComputeBottomUp(child, ref nodeCount, ref batchCount, ref parallelCount, ref allConsistent);
        }

        var localSum = node.Cost.IoCost + node.Cost.CpuCost;
        var expected = childrenSum + localSum;
        return Math.Max(expected, node.Cost.SubtreeCost);
    }
}
