namespace SilentScan.Core.Catalog;

public sealed record ServerOptimizerConfig(
    int CostThresholdForParallelism,
    int ServerMaxDegreeOfParallelism,
    int CpuCount,
    long MaxServerMemoryMb,
    int MinMemoryPerQueryKb = 1024,
    int? SchedulerCount = null);
