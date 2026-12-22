namespace SilentScan.Core.Optimizer.Ir;

public static class SpatialFeatureSwitch
{
    public static bool IsEnabledInDerivedContext(byte switchValue) => switchValue != 0;
}
