using SilentScan.Core.Catalog;

namespace SilentScan.Core.Optimizer.Costing;

public sealed record CostModelContext(
    int EffectiveDop,
    int CostThresholdForParallelism,
    double AvailableMemoryBytes,
    int CompatibilityLevel = 160,
    bool BatchModeEnabled = false,
    double EstimatedPagesCached = 26214.4,
    bool ColumnstoreBatchModeEnabled = true)
{
    private const double MinCachedMemoryBytes = 10_485_760.0;

    public static CostModelContext Serial(int compatibilityLevel = 160) => new(
        EffectiveDop: 1,
        CostThresholdForParallelism: 5,
        AvailableMemoryBytes: 256.0 * 1024.0 * 1024.0,
        CompatibilityLevel: compatibilityLevel,
        BatchModeEnabled: false,
        EstimatedPagesCached: Math.Max(MinCachedMemoryBytes, (4096.0 * 1024.0 * 1024.0) / 20.0) / CostConstants.PageSizeBytes);

    public static CostModelContext From(
        DatabaseCatalog catalog,
        int? statementMaxDop = null,
        int? compatibilityLevelOverride = null,
        bool batchModeDisabledByHint = false)
    {
        ArgumentNullException.ThrowIfNull(catalog);

        var serverConfig = catalog.ServerOptimizerConfig;
        var cpuCount = Math.Max(1, serverConfig?.CpuCount ?? 4);
        var ctp = Math.Max(0, serverConfig?.CostThresholdForParallelism ?? 5);

        int effectiveDop;
        if (statementMaxDop == 0)
        {
            effectiveDop = Math.Min(cpuCount, 64);
        }
        else if (statementMaxDop is > 0)
        {
            effectiveDop = Math.Min(statementMaxDop.Value, cpuCount);
        }
        else if (catalog.ScopedMaxDegreeOfParallelism is > 0)
        {
            effectiveDop = Math.Min(catalog.ScopedMaxDegreeOfParallelism.Value, cpuCount);
        }
        else if (serverConfig?.ServerMaxDegreeOfParallelism is > 0)
        {
            effectiveDop = Math.Min(serverConfig.ServerMaxDegreeOfParallelism, cpuCount);
        }
        else
        {
            effectiveDop = Math.Max(1, Math.Min(cpuCount, 64));
        }

        var serverMemMb = Math.Max(256L, serverConfig?.MaxServerMemoryMb ?? 4096L);
        var serverMemBytes = serverMemMb * 1024.0 * 1024.0;
        var memoryCpuCap = serverMemBytes > 4.0 * 1024.0 * 1024.0 * 1024.0 ? 64 : 16;
        var memoryCpuCount = Math.Min(cpuCount, memoryCpuCap);
        var availableMemBytes = Math.Min(
            serverMemBytes,
            Math.Max(4.0 * 1024.0 * 1024.0, (serverMemBytes * 0.4) / (4.0 * memoryCpuCount)));
        var estimatedPagesCached = Math.Max(MinCachedMemoryBytes, serverMemBytes / 20.0) / CostConstants.PageSizeBytes;
        var compat = compatibilityLevelOverride ?? catalog.CompatibilityLevel ?? 160;
        var batchModeEnabled = compat >= 150
            && !batchModeDisabledByHint
            && !(catalog.EnabledGlobalTraceFlags?.Contains(11080) ?? false)
            && !catalog.IsScopedConfigurationDisabled("BATCH_MODE_ON_ROWSTORE");
        var columnstoreBatchModeEnabled = compat >= 110 && !batchModeDisabledByHint;

        return new CostModelContext(
            EffectiveDop: Math.Max(1, effectiveDop),
            CostThresholdForParallelism: ctp,
            AvailableMemoryBytes: availableMemBytes,
            CompatibilityLevel: compat,
            BatchModeEnabled: batchModeEnabled,
            EstimatedPagesCached: estimatedPagesCached,
            ColumnstoreBatchModeEnabled: columnstoreBatchModeEnabled);
    }
}
