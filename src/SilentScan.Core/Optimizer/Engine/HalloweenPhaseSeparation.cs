namespace SilentScan.Core.Optimizer.Engine;

public static class HalloweenPhaseSeparation
{
    public static bool IsNotNeeded(bool memoryOptimized) => memoryOptimized || UsesNestIdBasedProtection();

    public static bool UsesNestIdBasedProtection() => false;
}
