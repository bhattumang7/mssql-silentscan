namespace SilentScan.Core.Optimizer.Costing;

public sealed record OperatorCost(
    double IoCost,
    double CpuCost,
    double SubtreeCost,
    double MemoryGrantKb = 0.0,
    double SpillIoCost = 0.0)
{
    public static readonly OperatorCost Zero = new(0.0, 0.0, 0.0);

    public double LocalCost => IoCost + CpuCost;
}
