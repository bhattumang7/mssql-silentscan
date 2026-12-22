namespace SilentScan.Core.Optimizer.Ir;

public static class MissingIndexStatsGate
{
    public static bool CollectsQueryLevelStats(bool featureSwitch, bool traceFlag11022) =>
        featureSwitch || traceFlag11022;
}
