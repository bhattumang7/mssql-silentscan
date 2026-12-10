using System.Globalization;
using System.Text;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;

namespace SilentScan.Core.Optimizer.Engine.Costing;

public sealed record OperatorCostBreakdownNode(
    int NodeId,
    PhysicalOperatorKind Kind,
    string Description,
    double EstimatedRows,
    double LocalIoCost,
    double LocalCpuCost,
    double SubtreeCost,
    double CompiledMemoryGrantKb,
    double SpillIoCost,
    bool IsParallel,
    bool IsBatchMode,
    double ActiveRowGoal,
    double CostSharePercent,
    IReadOnlyList<OperatorCostBreakdownNode> Children);

public sealed record PlanCostBreakdownReport(
    OperatorCostBreakdownNode Root,
    double TotalSubtreeCost,
    double TotalIoCost,
    double TotalCpuCost,
    double MaxNodeMemoryGrantKb,
    int TotalOperators,
    OperatorCostBreakdownNode? MostExpensiveOperator)
{
    public string FormatTree()
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Total Cost: {TotalSubtreeCost:F4} (IO: {TotalIoCost:F4}, CPU: {TotalCpuCost:F4}, Operators: {TotalOperators})");
        FormatNode(Root, 0, sb);
        return sb.ToString();
    }

    private static void FormatNode(OperatorCostBreakdownNode node, int depth, StringBuilder sb)
    {
        var indent = new string(' ', depth * 2);
        var mode = node.IsBatchMode ? "Batch" : "Row";
        var par = node.IsParallel ? ", Parallel" : string.Empty;
        sb.AppendLine(
            CultureInfo.InvariantCulture,
            $"{indent}[{node.NodeId}] {node.Description} | Rows={node.EstimatedRows:F1} | Subtree={node.SubtreeCost:F4} ({node.CostSharePercent:F1}%) | IO={node.LocalIoCost:F4} CPU={node.LocalCpuCost:F4} | {mode}{par}");
        foreach (var child in node.Children)
        {
            FormatNode(child, depth + 1, sb);
        }
    }
}

public static class EngineCostBreakdownBuilder
{
    public static PlanCostBreakdownReport Build(PhysicalPlanNode root, CostModelContext ctx)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(ctx);

        var totalSubtree = Math.Max(1e-9, root.Cost.SubtreeCost);
        var nextId = 0;
        var totalIo = 0.0;
        var totalCpu = 0.0;
        var maxGrant = 0.0;
        var count = 0;
        OperatorCostBreakdownNode? mostExpensive = null;
        var maxLocal = -1.0;

        var builtRoot = BuildNode(
            root,
            ctx,
            totalSubtree,
            ref nextId,
            ref totalIo,
            ref totalCpu,
            ref maxGrant,
            ref count,
            ref mostExpensive,
            ref maxLocal);

        return new PlanCostBreakdownReport(
            builtRoot,
            root.Cost.SubtreeCost,
            totalIo,
            totalCpu,
            maxGrant,
            count,
            mostExpensive);
    }

    private static OperatorCostBreakdownNode BuildNode(
        PhysicalPlanNode node,
        CostModelContext ctx,
        double rootTotalCost,
        ref int nextId,
        ref double totalIo,
        ref double totalCpu,
        ref double maxGrant,
        ref int count,
        ref OperatorCostBreakdownNode? mostExpensive,
        ref double maxLocal)
    {
        var id = nextId++;
        count++;

        var grantSpec = EngineMemoryGrantModel.ComputeGrantForNode(node, ctx);
        if (grantSpec.DesiredMemoryKb > maxGrant)
        {
            maxGrant = grantSpec.DesiredMemoryKb;
        }

        totalIo += node.Cost.IoCost;
        totalCpu += node.Cost.CpuCost;

        var children = new List<OperatorCostBreakdownNode>(node.Children.Count);
        foreach (var child in node.Children)
        {
            children.Add(BuildNode(
                child,
                ctx,
                rootTotalCost,
                ref nextId,
                ref totalIo,
                ref totalCpu,
                ref maxGrant,
                ref count,
                ref mostExpensive,
                ref maxLocal));
        }

        var localCost = node.Cost.IoCost + node.Cost.CpuCost;
        var sharePct = Math.Clamp((localCost / rootTotalCost) * 100.0, 0.0, 100.0);

        var built = new OperatorCostBreakdownNode(
            id,
            node.Kind,
            node.Description,
            node.EstimatedRows,
            node.Cost.IoCost,
            node.Cost.CpuCost,
            node.Cost.SubtreeCost,
            grantSpec.DesiredMemoryKb,
            node.Cost.SpillIoCost,
            node.IsParallel,
            node.IsBatchMode,
            node.ActiveRowGoal,
            sharePct,
            children);

        if (localCost > maxLocal)
        {
            maxLocal = localCost;
            mostExpensive = built;
        }

        return built;
    }
}
