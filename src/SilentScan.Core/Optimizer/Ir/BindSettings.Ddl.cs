namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class BindSettings
{
    private const int FirstMajorWithLargeIndexKeys = 13;

    private const int SmallIndexKeyTraceFlag = 3859;

    public bool IndexElevationConfigured { get; init; }

    public bool? LedgerDatabase { get; init; }

    public bool LargeIndexKeys => EngineMajorVersion >= FirstMajorWithLargeIndexKeys
        && !GlobalTraceFlags.Contains(SmallIndexKeyTraceFlag);
}
