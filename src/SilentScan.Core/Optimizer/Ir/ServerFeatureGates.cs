namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct DistributedFeatureSettings(byte ServerOverrideByte4E2, bool HasSessionTraceFlags, bool SessionHidesFeatures, int ServerFeatureWord);

public readonly record struct ExternalStatisticsSettings(bool BlockingSwitch, byte ServerOverrideByte1F9);

public static class ServerFeatureGates
{
    public const int SessionHideTraceFlag = 10004;

    private const byte DistributedBlock = 0x10;

    private const byte BlockingStatisticsOverride = 0x10;

    public static bool DistributedFeaturesExposed(DistributedFeatureSettings settings) =>
        (settings.ServerOverrideByte4E2 & DistributedBlock) == 0
        && !(settings.HasSessionTraceFlags && settings.SessionHidesFeatures)
        && settings.ServerFeatureWord != 0;

    public static bool BlockingStatisticsForExternalData(ExternalStatisticsSettings settings) =>
        settings.BlockingSwitch || (settings.ServerOverrideByte1F9 & BlockingStatisticsOverride) != 0;
}
