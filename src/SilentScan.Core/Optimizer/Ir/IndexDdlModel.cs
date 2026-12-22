namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct DdlRaisedError(int Number, int Severity, int State, string? First, string? Second);

public readonly record struct RowsetTransactionStamp(ulong Low, ulong High);

public readonly record struct FilegroupRecord(int State, byte Flags);

public readonly record struct IndexRowsetStatus(byte Flags2, uint State, uint PhysicalWord);

public readonly record struct RowsetSpecificInfo(
    bool StatusFlag,
    byte OwnerBit4,
    byte OwnerBit5,
    uint Tag,
    uint DatabaseId,
    uint ObjectId,
    uint IndexId,
    uint Partition);

public readonly record struct SpatialEscalationSwitches(
    bool FeatureSwitch,
    bool TraceFlag6567,
    bool TraceFlag4199Global,
    bool TraceFlag4199Session,
    byte DatabaseOptionByte62,
    byte DatabaseOptionByte72,
    int CompatibilityLevel);

public readonly record struct IndexDdlState(
    byte OperationFlags,
    byte OptionFlags,
    byte FinishFlags,
    byte RowsetFlags,
    uint PartitionFilter,
    uint ReplacedPartition,
    uint FinishMode,
    RowsetTransactionStamp Stamp,
    RowsetTransactionStamp AlternateStamp)
{
    public static IndexDdlState Fresh(RowsetTransactionStamp stamp) => new(0, 0, 0, 0, 0, 0, 0, stamp, default);
}

public interface IDdlTargetTable
{
    uint ObjectId { get; }

    string Name { get; }

    byte TableFlags { get; }

    int LockEscalation { get; }

    uint TableKind { get; }

    uint ObjectTypeValue { get; }

    uint DefaultDataSpaceId { get; }
}

public interface IDdlIndex
{
    uint IndexId { get; }

    uint PartitionCount { get; }

    uint DataSpaceId { get; }

    uint LobDataSpaceId { get; }

    uint LockResourceMarker { get; }

    uint OwnerObjectId { get; }

    byte OwnerFlags();

    IndexRowsetStatus ReadStatus();

    void NotifyRowsetDropped(uint partition);

    void CompletePending();

    void SetState(uint state, int argument, bool notDisabled, bool force);
}

public abstract class IndexDdlHost
{
    public abstract uint SchemeFilegroup(uint schemeId, uint partition);

    public abstract uint SchemePartitionCount(uint schemeId);

    public abstract uint FilegroupCount { get; }

    public abstract FilegroupRecord Filegroup(uint filegroupId);

    public abstract string DataSpaceName(uint dataSpaceId);

    public abstract uint MetadataDatabaseId { get; }

    public abstract uint PhysicalDatabaseId { get; }

    public abstract void Raise(DdlRaisedError raised);

    public abstract void DropRowsets(
        RowsetTransactionStamp stamp,
        IDdlIndex index,
        uint partition,
        int dropMode,
        IDdlIndex? replacement,
        bool flagged);

    public abstract void AlterRowsets(
        IDdlIndex index,
        uint partition,
        RowsetTransactionStamp stamp,
        uint options,
        RowsetSpecificInfo info,
        uint finishFlags,
        uint? physicalWord);

    public abstract void FlushSystemAccessor(IDdlIndex index);
}
