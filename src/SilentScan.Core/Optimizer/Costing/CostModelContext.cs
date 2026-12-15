using SilentScan.Core.Catalog;

namespace SilentScan.Core.Optimizer.Costing;

public sealed record CostModelContext(
    int EffectiveDop,
    int CostThresholdForParallelism,
    double AvailableMemoryBytes,
    int CompatibilityLevel = 160,
    bool BatchModeEnabled = false,
    double EstimatedPagesCached = 26214.4,
    bool ColumnstoreBatchModeEnabled = true,
    bool HighEndMachine = false)
{
    private const double MinCachedMemoryBytes = 10_485_760.0;
    private const double HighEndMachineMemoryBytes = 4294967296.0;
    private const double HighEndMachineMemoryBytesWithTraceFlag2301 = 274877906944.0;
    private const int CompilerSchedulerCapStandard = 16;
    private const int CompilerSchedulerCapHighEnd = 64;
    private const double DefaultMemoryGrantBytes = 4194304.0;

    public static int ResolveMaxDop(int? statementMaxDop, int? scopedMaxDop, int? serverMaxDop)
    {
        if (statementMaxDop is { } hint)
        {
            return hint;
        }

        return scopedMaxDop is > 0 ? scopedMaxDop.Value : Math.Max(0, serverMaxDop ?? 0);
    }

    public static int EffectiveMaxDop(DatabaseCatalog catalog, int? statementMaxDop = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return ResolveMaxDop(statementMaxDop, catalog.ScopedMaxDegreeOfParallelism, catalog.ServerOptimizerConfig?.ServerMaxDegreeOfParallelism);
    }

    public static int EstimatedAvailableDop(int schedulerCount, int maxDop)
    {
        if (schedulerCount <= 1)
        {
            return 1;
        }

        var dop = Math.Max(2, schedulerCount >> 1);
        return maxDop != 0 ? Math.Min(dop, maxDop) : dop;
    }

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
        var cpuCount = Math.Max(1, serverConfig?.SchedulerCount ?? serverConfig?.CpuCount ?? 4);
        var ctp = Math.Max(0, serverConfig?.CostThresholdForParallelism ?? 5);

        var serverMemMb = Math.Max(128L, serverConfig?.MaxServerMemoryMb ?? 4096L);
        var serverMemBytes = serverMemMb * 1024.0 * 1024.0;
        var highEndThreshold = (catalog.EnabledGlobalTraceFlags?.Contains(2301) ?? false)
            ? HighEndMachineMemoryBytesWithTraceFlag2301
            : HighEndMachineMemoryBytes;
        var highEndMachine = serverMemBytes > highEndThreshold;
        var schedulerCount = Math.Min(
            (catalog.EnabledGlobalTraceFlags?.Contains(8687) ?? false) ? 1 : cpuCount,
            highEndMachine ? CompilerSchedulerCapHighEnd : CompilerSchedulerCapStandard);
        var maxDop = EffectiveMaxDop(catalog, statementMaxDop);
        var effectiveDop = EstimatedAvailableDop(schedulerCount, maxDop);

        var minMemoryPerQueryBytes = Math.Max(0, serverConfig?.MinMemoryPerQueryKb ?? 1024) * 1024.0;
        var availableMemBytes = Math.Min(
            serverMemBytes,
            Math.Max(
                Math.Max(DefaultMemoryGrantBytes, minMemoryPerQueryBytes),
                (serverMemBytes * 0.4) / (4.0 * schedulerCount)));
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
            ColumnstoreBatchModeEnabled: columnstoreBatchModeEnabled,
            HighEndMachine: highEndMachine);
    }
}
