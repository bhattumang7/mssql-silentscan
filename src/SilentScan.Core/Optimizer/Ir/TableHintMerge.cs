namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class TableHintState
{
    public const int DuplicateHint = 1017;

    public const int ConflictingLockHints = 1047;

    public const int SeveralIndexHintLists = 1068;

    public const int DuplicateTarget = 8603;

    public const int SeekColumnsWithIndexList = 10747;

    public const int SeveralSeekColumnLists = 10748;

    public const int SeekColumnsOnHeapIndex = 10749;

    public const int DuplicateArchiveOverride = 10772;

    public const ulong ReadUncommittedFlag = 0x100000;

    public const ulong NoLockFlag = 0x40;

    public const ulong HoldLockFlag = 0x80000000;

    public const ulong SerializableFlag = 0x100;

    public const ulong SampleFlag = 0x2000;

    public const ulong CardinalityFlag = 0x80000;

    public const ulong SpatialCellsFlag = 0x20000000;

    public const ulong RedistributePrefixFlag = 0x800000000;

    private const int SyntaxSeverity = 15;

    private const int ErrorSeverity = 16;

    public static TableHintState FromLockFlags(ulong flags)
    {
        var effective = (flags & HoldLockFlag) != 0 ? (flags & ~HoldLockFlag) | SerializableFlag : flags;
        if ((flags & ReadUncommittedFlag) != 0)
        {
            effective |= NoLockFlag;
        }

        return new TableHintState { ParsedFlags = flags, EffectiveFlags = effective };
    }

    public void AddIndexHint(IndexHint index)
    {
        ArgumentNullException.ThrowIfNull(index);
        SetIndexes([.. Indexes, index]);
    }

    public void SetSeekColumns(IReadOnlyList<string> columns, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(errors);
        SeekColumns = columns;
        IndexHintCount = (uint)columns.Count;
        if (Indexes is [{ Name: null, IndexId: 0 }, ..])
        {
            errors.Report(new EngineError(SeekColumnsOnHeapIndex, ErrorSeverity, 1));
        }
    }

    public bool TryAddHint(TableHintState item, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(errors);
        var flags = item.EffectiveFlags;
        if (flags == 0)
        {
            return TryAddIndexItem(item, errors);
        }

        if ((flags & SampleFlag) != 0)
        {
            if ((EffectiveFlags & SampleFlag) != 0)
            {
                return Refuse(errors, DuplicateHint, SyntaxSeverity, 1);
            }

            EffectiveFlags |= SampleFlag;
            SampleSize = item.SampleSize;
        }
        else if ((flags & CardinalityFlag) != 0)
        {
            EffectiveFlags |= CardinalityFlag;
            ForcedCardinality = item.ForcedCardinality;
        }
        else if ((flags & SpatialCellsFlag) != 0)
        {
            if ((EffectiveFlags & SpatialCellsFlag) != 0)
            {
                return Refuse(errors, DuplicateHint, SyntaxSeverity, 2);
            }

            EffectiveFlags |= SpatialCellsFlag;
            SpatialMaxCells = item.SpatialMaxCells;
        }
        else if (item.TargetIndexId != -1)
        {
            if (TargetIndexId != -1)
            {
                return Refuse(errors, DuplicateTarget, ErrorSeverity, 1);
            }

            TargetIndexId = item.TargetIndexId;
        }
        else if (item.TargetPartitionOrdinal != 0)
        {
            if (TargetPartitionOrdinal != 0)
            {
                return Refuse(errors, DuplicateTarget, ErrorSeverity, 2);
            }

            TargetPartitionOrdinal = item.TargetPartitionOrdinal;
        }
        else if ((flags & RedistributePrefixFlag) != 0)
        {
            EffectiveFlags |= RedistributePrefixFlag;
            RedistributePrefix = item.RedistributePrefix;
        }
        else if (!LockHintChecks.TryAddEffective(this, flags))
        {
            return Refuse(errors, ConflictingLockHints, SyntaxSeverity, 1);
        }

        ParsedFlags |= item.ParsedFlags;
        TablePartialBind.CheckMergedHints(this, errors);
        return true;
    }

    public void MergeWith(TableHintState other, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(other);
        ArgumentNullException.ThrowIfNull(errors);
        EffectiveFlags |= other.EffectiveFlags;
        ParsedFlags |= other.ParsedFlags;
        if ((other.EffectiveFlags & SpatialCellsFlag) != 0)
        {
            SpatialMaxCells = other.SpatialMaxCells;
        }

        if ((other.EffectiveFlags & CardinalityFlag) != 0)
        {
            ForcedCardinality = other.ForcedCardinality;
        }

        if (other.TargetIndexId != -1)
        {
            TargetIndexId = other.TargetIndexId;
        }

        if (other.TargetPartitionOrdinal != 0)
        {
            TargetPartitionOrdinal = other.TargetPartitionOrdinal;
        }

        if ((other.EffectiveFlags & RedistributePrefixFlag) != 0)
        {
            RedistributePrefix = other.RedistributePrefix;
        }

        if (SampleSize == 0)
        {
            SampleSize = other.SampleSize;
        }

        if (!TryMergeIndexLists(other, errors))
        {
            return;
        }

        if (IndexHintCount == 0)
        {
            IndexHintCount = other.IndexHintCount;
            SeekColumns = other.SeekColumns;
        }

        if (ArchiveOverride != 0 && other.ArchiveOverride != 0)
        {
            errors.Report(new EngineError(DuplicateArchiveOverride, SyntaxSeverity, 1));
            return;
        }

        if (other.ArchiveOverride != 0)
        {
            ArchiveOverride = other.ArchiveOverride;
        }

        TablePartialBind.CheckMergedHints(this, errors);
    }

    internal void TakeIndexHintsOf(TableHintState source)
    {
        Indexes = source.Indexes;
        IndexHintWord = source.IndexHintWord;
        IndexHintTail = source.IndexHintTail;
        IndexHintCount = source.IndexHintCount;
        SeekColumns = source.SeekColumns;
    }

    internal void BecomeSample(float size)
    {
        EffectiveFlags = SampleFlag;
        ParsedFlags = 0;
        SampleSize = size;
        Indexes = [];
        IndexHintWord = 0;
        IndexHintTail = 0;
        ForcedCardinality = null;
        TargetIndexId = -1;
        TargetPartitionOrdinal = 0;
        RedistributePrefix = 0;
        SpatialMaxCells = 0;
        ArchiveOverride = 0;
    }

    private static bool Refuse(IEngineErrorSink errors, int number, int severity, int state)
    {
        errors.Report(new EngineError(number, severity, state));
        return false;
    }

    private bool TryAddIndexItem(TableHintState item, IEngineErrorSink errors)
    {
        if (item.IndexHintWord != 0)
        {
            if (IndexHintCount > 0)
            {
                var number = item.IndexHintCount == 0 ? SeekColumnsWithIndexList : SeveralSeekColumnLists;
                return Refuse(errors, number, SyntaxSeverity, 1);
            }

            if (IndexHintWord != 0)
            {
                var number = item.IndexHintCount != 0 ? SeekColumnsWithIndexList : SeveralIndexHintLists;
                return Refuse(errors, number, SyntaxSeverity, 1);
            }

            TakeIndexHintsOf(item);
        }
        else if (item.ArchiveOverride != 0)
        {
            if (ArchiveOverride != 0)
            {
                errors.Report(new EngineError(DuplicateArchiveOverride, SyntaxSeverity, 2));
            }
            else
            {
                ArchiveOverride = item.ArchiveOverride;
            }
        }

        TablePartialBind.CheckMergedHints(this, errors);
        return true;
    }

    private bool TryMergeIndexLists(TableHintState other, IEngineErrorSink errors)
    {
        if (IndexHintTail == 0)
        {
            Indexes = other.Indexes;
            IndexHintWord = other.IndexHintWord;
        }
        else
        {
            var number = 0;
            if (IndexHintCount != 0)
            {
                if (other.IndexHintCount > 0)
                {
                    number = SeveralSeekColumnLists;
                }
                else if (other.IndexHintWord != 0)
                {
                    number = SeekColumnsWithIndexList;
                }
            }
            else if (other.IndexHintCount > 0)
            {
                number = SeekColumnsWithIndexList;
            }

            if (number != 0)
            {
                errors.Report(new EngineError(number, SyntaxSeverity, 1));
                return false;
            }

            if (other.Indexes.Count > 0)
            {
                SetIndexes([.. Indexes, .. other.Indexes]);
                return true;
            }
        }

        if (other.IndexHintTail != 0)
        {
            IndexHintTail = other.IndexHintTail;
        }

        return true;
    }

    private void SetIndexes(IReadOnlyList<IndexHint> indexes)
    {
        Indexes = indexes;
        IndexHintWord = indexes.Count > 0 ? 1UL : 0UL;
        IndexHintTail = (ulong)indexes.Count;
    }
}
