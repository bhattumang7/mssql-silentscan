using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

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

    internal static bool SupportsBatchModeTypes(ColRefSet outputCols, ColRefTable colRefs, bool allowMaxStringOrBinaryLob = false)
    {
        foreach (var col in outputCols.ToList())
        {
            if (colRefs.Get(col).Type is { } type && !IsBatchModeEligibleType(type, allowMaxStringOrBinaryLob))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsBatchModeEligibleType(SqlType type, bool allowMaxStringOrBinaryLob = false)
    {
        if (type.IsLegacyLob)
        {
            return false;
        }

        if (type.IsMax)
        {
            return allowMaxStringOrBinaryLob && (type.IsStringFamily || type.IsBinaryFamily);
        }

        return type.Category is SqlTypeCategory.UniqueIdentifier
            or SqlTypeCategory.Date or SqlTypeCategory.Time or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset
            or SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int
            or SqlTypeCategory.SmallDateTime or SqlTypeCategory.Real or SqlTypeCategory.Money
            or SqlTypeCategory.DateTime or SqlTypeCategory.Float or SqlTypeCategory.Bit
            or SqlTypeCategory.Decimal or SqlTypeCategory.SmallMoney or SqlTypeCategory.BigInt
            or SqlTypeCategory.VarBinary or SqlTypeCategory.VarChar or SqlTypeCategory.Binary or SqlTypeCategory.Char
            or SqlTypeCategory.Timestamp or SqlTypeCategory.NVarChar or SqlTypeCategory.NChar;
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
