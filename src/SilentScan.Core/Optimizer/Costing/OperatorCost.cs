namespace SilentScan.Core.Optimizer.Costing;

public sealed record OperatorCost(
    double IoCost,
    double CpuCost,
    double SubtreeCost,
    double MemoryGrantKb = 0.0,
    double SpillIoCost = 0.0,
    double OwnMemoryGrantKb = 0.0,
    double SubtreeIoCost = -1.0,
    OptCostLines? Lines = null)
{
    public static readonly OperatorCost Zero = new(0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0);

    public double LocalCost => IoCost + CpuCost;

    public double EffectiveSubtreeIoCost => SubtreeIoCost >= 0.0 ? SubtreeIoCost : IoCost;

    public double EffectiveSubtreeCpuCost => Math.Max(0.0, SubtreeCost - EffectiveSubtreeIoCost);
}
