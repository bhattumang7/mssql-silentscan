using SilentScan.Core.Catalog;

namespace SilentScan.Core.Optimizer.Costing;

public sealed record CostModelContext(
    int EffectiveDop,
    int CostThresholdForParallelism,
    double AvailableMemoryBytes,
    int CompatibilityLevel = 160,
    bool BatchModeEnabled = false)
{
    public static CostModelContext Serial(int compatibilityLevel = 160) => new(
        EffectiveDop: 1,
        CostThresholdForParallelism: 5,
        AvailableMemoryBytes: 256.0 * 1024.0 * 1024.0,
        CompatibilityLevel: compatibilityLevel,
        BatchModeEnabled: false);

    public static CostModelContext From(DatabaseCatalog catalog, int? statementMaxDop = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);

        var serverConfig = catalog.ServerOptimizerConfig;
        var cpuCount = Math.Max(1, serverConfig?.CpuCount ?? 4);
        var ctp = Math.Max(0, serverConfig?.CostThresholdForParallelism ?? 5);

        int effectiveDop;
        if (statementMaxDop is > 0)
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
            effectiveDop = Math.Max(1, Math.Min(cpuCount, 8));
        }

        var serverMemMb = Math.Max(256L, serverConfig?.MaxServerMemoryMb ?? 4096L);
        var availableMemBytes = Math.Max(16.0 * 1024.0 * 1024.0, serverMemMb * 0.25 * 1024.0 * 1024.0);
        var compat = catalog.CompatibilityLevel ?? 160;

        return new CostModelContext(
            EffectiveDop: Math.Max(1, effectiveDop),
            CostThresholdForParallelism: ctp,
            AvailableMemoryBytes: availableMemBytes,
            CompatibilityLevel: compat,
            BatchModeEnabled: compat >= 150);
    }
}
