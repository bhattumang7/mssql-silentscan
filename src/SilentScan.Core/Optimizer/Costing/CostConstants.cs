namespace SilentScan.Core.Optimizer.Costing;

public static class CostConstants
{
    public const double RandomReadIo = 1.0 / 320.0;

    public const double SequentialReadIo = 1.0 / 1350.0;

    public const double SortTempReadIo = 1.0 / 222.0;

    public const double RandomWriteIo = 1.0 / 100.0;

    public const double SequentialWriteIo = 1.0 / 148.0;

    public const double SortIoPerPage = SequentialWriteIo + SortTempReadIo;

    public const double HashSpillIoPerPage = SequentialReadIo + SequentialWriteIo;

    public const double RangeCpuStartup = 157.0 / 1_000_000.0;

    public const double RangeCpuPerRow = 1.1 / 1_000_000.0;

    public const double NestedLoopsCpuPerOuterRow = 4.18 / 1_000_000.0;

    public const double StreamAggCpuPerInputRow = 0.5 / 1_000_000.0;

    public const double StreamAggCpuPerOutputGroup = 0.5 / 1_000_000.0;

    public const double AggregateExprCpuPerRow = 0.1 / 1_000_000.0;

    public const double FilterBaseCpuPerRow = 0.18 / 1_000_000.0;

    public const double PredicateExprCpuPerUnit = 0.1 / 1_000_000.0;

    public const double TopCpuPerRow = 0.1 / 1_000_000.0;

    public const double ComputeScalarCpuPerRow = 0.1 / 1_000_000.0;

    public const double HashStartupCpu = 17750.0 / 1_000_000.0;

    public const double HashBuildBaseCpuPerRow = 9.75 / 1_000_000.0;

    public const double HashExtraKeyColCpu = 1.61 / 1_000_000.0;

    public const double HashExtraWidthCpu = 1.88 / 1_000_000.0;

    public const double HashProbeCpuPerRow = 4.4 / 1_000_000.0;

    public const double HashMatchCpuPerRow = 0.175 / 1_000_000.0;

    public const double HashOutputCpuPerRow = 0.766 / 1_000_000.0;

    public const double ScalarCpuPerUnit = 1.0 / 1_000_000.0;

    public const double HashSlowKeyCpuFactor = 1.428571429;

    public const double HashRowHeaderBytes = 10.0;

    public const double HashFixedRowBytes = 9.0;

    public const double HashBucketRowCapFactor = 4.0;

    public const uint HashBucketDivisor = 3;

    public const double MergeStartupCpu = 5600.0 / 1_000_000.0;

    public const double MergeCpuPerRow = 2.1 / 1_000_000.0;

    public const double MergeOutputCpuPerRow = 2.2 / 1_000_000.0;

    public const double MergeWorktableWriteCpuPerRow = 45.0 / 1_000_000.0;

    public const double MergeWorktableReadCpuPerRow = 0.18 / 1_000_000.0;

    public const double MergeWorktableBaseIoPerGroup = 313.0 / 1_000_000.0;

    public const double SortStartupCpu = 100.0 / 1_000_000.0;

    public const double SortBaseCpuPerUnit = 1.56 / 1_000_000.0;

    public const double SortCacheMissPenaltyPerUnit = 3.03 / 1_000_000.0;

    public const double SortOverheadBytesPerRow = 26.0;

    public const double HardwareCacheSizeBytes = 131072.0;

    public const double SpoolStartupCpu = 100.0 / 1_000_000.0;

    public const double SpoolWriteCpuPerRow = 1.0 / 1_000_000.0;

    public const double SpoolReadCpuPerRowLegacy = 0.18 / 1_000_000.0;

    public const double ExchangeStartupCpu = 28500.0 / 1_000_000.0;

    public const double ExchangeBaseCpuPerRow = 0.6315 / 1_000_000.0;

    public const double ExchangeCpuPerRowByte = 0.069 / 1_000_000.0;

    public const double ExchangeCpuPerOutputCol = 0.483 / 1_000_000.0;

    public const double ExchangeCpuPerHashKeyByte = 0.0495 / 1_000_000.0;

    public const double ExchangeCpuPerHashKeyCol = 0.0525 / 1_000_000.0;

    public const double ExchangeOrderPreservingCpuPerRow = 10.0 / 1_000_000.0;

    public const double MaxCachedPages = 128.0;

    public const double PageSizeBytes = 8192.0;

    public const double BatchModeCpuSpeedup = 10.0;

    public const double BatchModeSerialCpuSpeedup = 2.0;

    public const double BatchModeRowstoreThreshold = 131_072.0;

    public const double BroadcastBuildRowLimit = 100.0;

    public const double BatchToRowCpuPerValue = 1e-9;

    public const double BatchScanUnderBitmapCpuSavingPerRow = 1e-9;
}
