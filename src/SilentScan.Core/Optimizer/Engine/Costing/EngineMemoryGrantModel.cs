using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;

namespace SilentScan.Core.Optimizer.Engine.Costing;

public sealed record EngineGrantSpec(
    double RequiredMemoryKb,
    double DesiredMemoryKb,
    double MaxGrantKb,
    double EstimatedSpillIoCost,
    bool WillSpill);

public static class EngineMemoryGrantModel
{
    private const double BytesPerKb = 1024.0;
    private const double DefaultGrantCapFraction = 0.25;

    public static EngineGrantSpec ComputeGrantForNode(
        PhysicalPlanNode node,
        CostModelContext ctx,
        double? availableGrantOverrideKb = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(ctx);

        var maxServerGrantKb = Math.Max(1024.0, (ctx.AvailableMemoryBytes / BytesPerKb) * DefaultGrantCapFraction);
        var dop = node.IsParallel ? Math.Max(1, ctx.EffectiveDop) : 1;

        switch (node.Kind)
        {
            case PhysicalOperatorKind.Sort:
            {
                var effRows = node.Details.IsTopNSort && node.Details.TopN is > 0 and <= 100
                    ? Math.Min(node.EstimatedRows, node.Details.TopN.Value)
                    : node.EstimatedRows;
                var grant = MemoryGrantCalculator.EstimateSortGrant(
                    effRows, node.AverageRowBytes, node.Details.IsTopNSort, node.Details.TopN, node.IsBatchMode, dop);
                var cappedDesired = Math.Min(maxServerGrantKb, grant.DesiredKb);
                var effAvail = availableGrantOverrideKb ?? maxServerGrantKb;
                var spill = MemoryGrantCalculator.EstimateSortSpillIo(effRows, node.AverageRowBytes, effAvail, dop) / dop;
                if (node.IsBatchMode)
                {
                    spill /= 3.0;
                }

                return new EngineGrantSpec(grant.RequiredKb, cappedDesired, maxServerGrantKb, spill, spill > 0.0);
            }

            case PhysicalOperatorKind.HashAggregate:
            {
                var grant = MemoryGrantCalculator.EstimateHashGrant(
                    node.EstimatedRows, node.AverageRowBytes, isBatchMode: node.IsBatchMode, isHashJoin: false, dop: dop);
                var cappedDesired = Math.Min(maxServerGrantKb, grant.DesiredKb);
                var effAvail = availableGrantOverrideKb ?? maxServerGrantKb;
                var childRows = node.Children.Count > 0 ? node.Children[0].EstimatedRows : node.EstimatedRows;
                var spill = MemoryGrantCalculator.EstimateHashSpillIo(
                    node.EstimatedRows, node.AverageRowBytes, childRows, node.AverageRowBytes, effAvail, dop) / dop;
                if (node.IsBatchMode)
                {
                    spill /= 3.0;
                }

                return new EngineGrantSpec(grant.RequiredKb, cappedDesired, maxServerGrantKb, spill, spill > 0.0);
            }

            case PhysicalOperatorKind.HashJoin when node.Children.Count >= 2:
            {
                var build = node.Children[0];
                var probe = node.Children[1];
                var grant = MemoryGrantCalculator.EstimateHashGrant(
                    build.EstimatedRows, build.AverageRowBytes, probe.EstimatedRows, probe.AverageRowBytes,
                    node.IsBatchMode, isHashJoin: true, dop: dop);
                var cappedDesired = Math.Min(maxServerGrantKb, grant.DesiredKb);
                var effAvail = availableGrantOverrideKb ?? maxServerGrantKb;
                var spill = MemoryGrantCalculator.EstimateHashSpillIo(
                    build.EstimatedRows, build.AverageRowBytes, probe.EstimatedRows, probe.AverageRowBytes, effAvail, dop) / dop;
                if (node.IsBatchMode)
                {
                    spill /= 3.0;
                }

                return new EngineGrantSpec(grant.RequiredKb, cappedDesired, maxServerGrantKb, spill, spill > 0.0);
            }

            default:
                return new EngineGrantSpec(0.0, 0.0, maxServerGrantKb, 0.0, false);
        }
    }

    public static EngineGrantSpec ComputeTreeGrant(PhysicalPlanNode root, CostModelContext ctx)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(ctx);

        var maxServerGrantKb = Math.Max(1024.0, (ctx.AvailableMemoryBytes / BytesPerKb) * DefaultGrantCapFraction);
        var (req, des, spill) = AccumulateGrant(root, ctx);
        var cappedReq = Math.Min(maxServerGrantKb, req);
        var cappedDes = Math.Min(maxServerGrantKb, des);
        return new EngineGrantSpec(cappedReq, cappedDes, maxServerGrantKb, spill, spill > 0.0);
    }

    private static (double RequiredKb, double DesiredKb, double SpillIo) AccumulateGrant(PhysicalPlanNode node, CostModelContext ctx)
    {
        var local = ComputeGrantForNode(node, ctx);
        if (node.Children.Count == 0)
        {
            return (local.RequiredMemoryKb, local.DesiredMemoryKb, local.EstimatedSpillIoCost);
        }

        double childReq = 0.0;
        double childDes = 0.0;
        double childSpill = 0.0;

        foreach (var child in node.Children)
        {
            var (cr, cd, cs) = AccumulateGrant(child, ctx);
            childReq = Math.Max(childReq, cr);
            childDes = Math.Max(childDes, cd);
            childSpill += cs;
        }

        return (local.RequiredMemoryKb + childReq, local.DesiredMemoryKb + childDes, local.EstimatedSpillIoCost + childSpill);
    }
}
