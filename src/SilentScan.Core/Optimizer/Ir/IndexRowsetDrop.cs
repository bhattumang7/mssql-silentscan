namespace SilentScan.Core.Optimizer.Ir;

public sealed class IndexRowsetDrop(
    IndexDdlHost host,
    IDdlTargetTable table,
    IndexDdlState state,
    SpatialEscalationSwitches switches)
{
    private const uint FirstSchemeId = 0x10041;

    private const int OnlineFilegroupState = 7;

    private const byte FilegroupBlockedFlag = 8;

    private const byte SinglePartitionOperation = 0x40;

    private const byte AlternateStampOperation = 0x20;

    private const byte NotDisabledOperation = 1;

    private const byte FinishRequested = 1;

    private const byte OptionBit = 1;

    private const byte RowsetFlagBit = 2;

    private const uint HeapAlternateIndexId = 0xfe;

    private const uint UsableState = 0;

    private const uint AlternateIndexState = 3;

    private const uint BaseFinishFlags = 8;

    private const uint PartitionFinishFlags = 0x108;

    private const uint PartitionAlterOptions = 8;

    private const uint FinishFlag = 0x800;

    private const uint FinishModeFlag = 0x1000;

    private const uint PartitionOwnerOptions = 6;

    private const uint FirstSystemObjectId = 1;

    private const uint SystemObjectSpan = 0x62;

    private const uint SpecificInfoTag = 1;

    private const int ReplacedPartitionOption = 3;

    private const int DefaultDropOption = 2;

    private const uint ExtendedIndexObjectType = 0xcf;

    private const uint ExtendedIndexTableKind = 4;

    private const int DisabledLockEscalation = 2;

    private const int HotfixCompatibilityLevel = 160;

    private const byte LegacyOptionSelector = 8;

    private const byte UsableStatusBit = 0x20;

    public void CheckDataSpace(uint dataSpaceId, bool forIndex, uint partition, uint requiredDataSpaceId)
    {
        if (dataSpaceId == 0)
        {
            return;
        }

        while (dataSpaceId >= FirstSchemeId)
        {
            if (partition == 0)
            {
                for (var i = host.SchemePartitionCount(dataSpaceId); i != 0; i--)
                {
                    CheckDataSpace(host.SchemeFilegroup(dataSpaceId, i), forIndex, 0, requiredDataSpaceId);
                }

                return;
            }

            dataSpaceId = host.SchemeFilegroup(dataSpaceId, partition);
            partition = 0;
            if (dataSpaceId == 0)
            {
                return;
            }
        }

        CheckFilegroup(dataSpaceId, forIndex, requiredDataSpaceId);
    }

    public void DropRowset(IDdlIndex index, uint partition, IDdlIndex? replacement)
    {
        var stamp = StampFor(index);
        var drop = (state.OperationFlags & SinglePartitionOperation) == 0
            || state.PartitionFilter == 0
            || state.PartitionFilter == partition
            || state.ReplacedPartition == partition;
        if (drop)
        {
            var dropMode = state.ReplacedPartition == partition && index.IndexId != HeapAlternateIndexId
                ? ReplacedPartitionOption
                : (state.OptionFlags & OptionBit) * DefaultDropOption;
            host.DropRowsets(stamp, index, partition, dropMode, replacement, (state.RowsetFlags & RowsetFlagBit) != 0);
        }

        index.NotifyRowsetDropped(partition);
        if (!drop || index.IndexId == HeapAlternateIndexId)
        {
            return;
        }

        var databaseId = host.PhysicalDatabaseId;
        var objectId = index.OwnerObjectId;
        var indexId = index.IndexId;
        var status = index.ReadStatus();
        var info = new RowsetSpecificInfo(StatusBit(status), 0, 0, SpecificInfoTag, databaseId, objectId, indexId, 0);
        var count = index.PartitionCount;
        if (count < partition)
        {
            return;
        }

        ArgumentOutOfRangeException.ThrowIfZero(partition);
        for (var p = count; p >= partition; p--)
        {
            host.AlterRowsets(index, p, stamp, PartitionAlterOptions, info with { Partition = p }, 0, null);
        }
    }

    public void DropAllRowsets(IDdlIndex index, IDdlIndex? replacement)
    {
        if (index.PartitionCount == 0)
        {
            return;
        }

        var replacedDataSpace = replacement is null
            ? 0
            : host.SchemeFilegroup(replacement.DataSpaceId, state.PartitionFilter);
        CheckDataSpace(index.DataSpaceId, false, 0, replacedDataSpace);
        if (index.IndexId <= 1)
        {
            CheckDataSpace(index.LobDataSpaceId, false, 0, 0);
            CheckDataSpace(table.DefaultDataSpaceId, false, 0, 0);
        }

        for (var p = index.PartitionCount; p != 0; p--)
        {
            DropRowset(index, p, replacement is not null && state.PartitionFilter != p ? replacement : null);
        }
    }

    public bool IsLockResourceTheTable(IDdlIndex index)
    {
        var escalation = table.LockEscalation;
        if (table.TableKind == ExtendedIndexTableKind
            && !(table.ObjectTypeValue == ExtendedIndexObjectType && PropagatesSpatialEscalation(switches)))
        {
            return true;
        }

        return escalation != DisabledLockEscalation || index.LockResourceMarker == 0;
    }

    public static bool PropagatesSpatialEscalation(SpatialEscalationSwitches switches)
    {
        if (!switches.FeatureSwitch || switches.TraceFlag6567)
        {
            return false;
        }

        if (switches.TraceFlag4199Global || switches.TraceFlag4199Session)
        {
            return true;
        }

        var shift = (switches.DatabaseOptionByte72 & LegacyOptionSelector) == 0 ? 4 : 5;
        return ((switches.DatabaseOptionByte62 >> shift) & 1) != 0
            || switches.CompatibilityLevel >= HotfixCompatibilityLevel;
    }

    public void MakeIndexUsable(IDdlIndex index)
    {
        var status = index.ReadStatus();
        var target = AlternateIndexState;
        var finishFlags = BaseFinishFlags;
        uint options = 0;
        if (index.IndexId == HeapAlternateIndexId)
        {
            if ((state.FinishFlags & FinishRequested) != 0)
            {
                index.CompletePending();
            }
        }
        else
        {
            var singlePartition = (state.OperationFlags & SinglePartitionOperation) != 0;
            finishFlags = singlePartition ? PartitionFinishFlags : BaseFinishFlags;
            options = singlePartition ? PartitionAlterOptions : 0;
            target = UsableState;
            if ((state.FinishFlags & FinishRequested) != 0)
            {
                finishFlags |= FinishFlag;
                if (state.FinishMode is 1 or 2)
                {
                    finishFlags |= FinishModeFlag;
                }

                index.CompletePending();
            }
        }

        if (status.State != target)
        {
            index.SetState(target, 0, (state.OperationFlags & NotDisabledOperation) == 0, false);
        }

        var physicalWord = IsLockResourceTheTable(index) ? status.PhysicalWord : 1u;
        var info = new RowsetSpecificInfo(
            StatusBit(status),
            0,
            0,
            SpecificInfoTag,
            host.MetadataDatabaseId,
            table.ObjectId,
            index.IndexId,
            0);
        if (index.IndexId <= 1 && (state.OperationFlags & SinglePartitionOperation) != 0)
        {
            var ownerFlags = index.OwnerFlags();
            info = info with { OwnerBit5 = (byte)((ownerFlags >> 5) & 1), OwnerBit4 = (byte)((ownerFlags >> 4) & 1) };
            if (!info.StatusFlag)
            {
                options |= PartitionOwnerOptions;
            }
        }

        for (var p = index.PartitionCount; p >= 1; p--)
        {
            if (state.PartitionFilter != 0 && state.PartitionFilter != p)
            {
                continue;
            }

            host.AlterRowsets(index, p, StampFor(index), options, info with { Partition = p }, finishFlags, physicalWord);
        }

        if (unchecked(index.OwnerObjectId - FirstSystemObjectId) <= SystemObjectSpan)
        {
            host.FlushSystemAccessor(index);
        }
    }

    private static bool StatusBit(IndexRowsetStatus status) => (status.Flags2 & UsableStatusBit) != 0;

    private RowsetTransactionStamp StampFor(IDdlIndex index) =>
        index.IndexId == HeapAlternateIndexId && (state.OperationFlags & AlternateStampOperation) != 0
            ? state.AlternateStamp
            : state.Stamp;

    private void CheckFilegroup(uint filegroupId, bool forIndex, uint requiredDataSpaceId)
    {
        if ((state.OperationFlags & SinglePartitionOperation) != 0
            && state.PartitionFilter != 0
            && requiredDataSpaceId != filegroupId)
        {
            return;
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(filegroupId, host.FilegroupCount);

        var record = host.Filegroup(filegroupId);
        if (record.State > OnlineFilegroupState && (record.Flags & FilegroupBlockedFlag) == 0)
        {
            return;
        }

        var filegroupName = host.DataSpaceName(filegroupId);
        if (forIndex)
        {
            var indexName = table.Name;
            if (record.State < OnlineFilegroupState)
            {
                host.Raise(new DdlRaisedError(4710, 16, 1, indexName, filegroupName));
            }

            if (record.State <= OnlineFilegroupState || (record.Flags & FilegroupBlockedFlag) != 0)
            {
                host.Raise(new DdlRaisedError(4707, 16, 1, indexName, filegroupName));
            }

            return;
        }

        if (record.State < OnlineFilegroupState)
        {
            host.Raise(new DdlRaisedError(1931, 16, 3, filegroupName, null));
        }

        if (record.State <= OnlineFilegroupState || (record.Flags & FilegroupBlockedFlag) != 0)
        {
            host.Raise(new DdlRaisedError(1924, 16, 2, filegroupName, null));
        }
    }
}
