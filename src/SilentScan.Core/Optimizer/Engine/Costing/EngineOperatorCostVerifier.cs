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

        if (!ctx.BatchModeEnabled || compatibilityLevel < 150)
        {
            return false;
        }

        if (node.EstimatedRows < CostConstants.BatchModeRowstoreThreshold)
        {
            return false;
        }

        return node.Kind is PhysicalOperatorKind.HashJoin
            or PhysicalOperatorKind.HashAggregate
            or PhysicalOperatorKind.Sort;
    }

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
