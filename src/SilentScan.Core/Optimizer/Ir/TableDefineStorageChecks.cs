namespace SilentScan.Core.Optimizer.Ir;

public sealed record DatabaseReference(string Name, uint DatabaseId);

public interface IDataDeletionHost
{
    bool IsSystemDatabase(DatabaseReference database);
}

public interface IIndexRowsetEntry
{
    int IndexId { get; }

    uint DataSpaceId { get; }

    uint? LobDataSpaceId { get; }

    bool SkippedBySlot58 { get; }

    bool SkippedBySlot78 { get; }

    bool SkippedBySlot80 { get; }
}

public interface IDestinationDataSpace
{
    bool FilegroupReadOnly { get; }

    IPartitionDestinations? PartitionScheme { get; }
}

public interface IPartitionDestinations
{
    int DestinationCount { get; }

    IDestinationDataSpace Destination(int ordinal);
}

public interface IDataSpaceLookup
{
    IDestinationDataSpace? DataSpace(uint dataSpaceId);
}

public enum ReadOnlyFilegroupKind
{
    None = 0,
    Partition = 1,
    Index = 2,
    PartitionedLargeObject = 3,
    LargeObject = 4,
}

public static class TableDefineStorageChecks
{
    private const int SystemDatabaseDataDeletion = 47314;

    private const int TemporalHistoryDataDeletion = 47312;

    private const int UnsupportedTableDataDeletion = 47313;

    private const int SyntaxNear = 102;

    private const int UnknownFilterColumn = 47308;

    private const int WrongFilterColumnType = 47307;

    private const string DataDeletionWord = "DATA_DELETION";

    private static readonly int[] FilterColumnTypes = [40, 42, 43, 58, 61];

    public static void CheckDataDeletionValidity(
        TableDefineState state,
        DdlStatementBinder binder,
        IDataDeletionHost host,
        DatabaseReference database,
        IDefinedRelation relation,
        string filterColumn,
        ref bool changesFilter)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(relation);
        if (host.IsSystemDatabase(database))
        {
            throw binder.Raise(SystemDatabaseDataDeletion, 2);
        }

        if (relation.IsTemporalHistory)
        {
            throw binder.Raise(TemporalHistoryDataDeletion, 1);
        }

        if (state.DataDeletionBlocked || relation.IsLedger || relation.LedgerCurrentTableId != 0)
        {
            throw binder.Raise(UnsupportedTableDataDeletion, 1);
        }

        if (!changesFilter)
        {
            throw binder.Raise(SyntaxNear, 10, DataDeletionWord);
        }

        var previous = relation.RetentionFilterColumnId;
        var column = relation.ColumnIdFromName(filterColumn);
        if (column == -1)
        {
            throw binder.Raise(UnknownFilterColumn, 2, filterColumn);
        }

        if (column == previous)
        {
            changesFilter = false;
            return;
        }

        if (!FilterColumnTypes.Contains(relation.ColumnSystemType(column)))
        {
            throw binder.Raise(WrongFilterColumnType, 1, filterColumn);
        }

        if (previous != -1)
        {
            relation.RemoveRetentionFilterColumnId();
            relation.SetRetentionFilterColumn(previous, false);
        }
    }

    public static ReadOnlyFilegroupKind CheckReadOnlyFilegroup(
        IEnumerable<IIndexRowsetEntry> indexes,
        IDataSpaceLookup lookup,
        int partitionNumber,
        out IDestinationDataSpace? reported)
    {
        ArgumentNullException.ThrowIfNull(indexes);
        ArgumentNullException.ThrowIfNull(lookup);
        reported = null;
        foreach (var index in indexes)
        {
            if (index.SkippedBySlot58 || index.SkippedBySlot78 || index.SkippedBySlot80)
            {
                continue;
            }

            var space = lookup.DataSpace(index.DataSpaceId)
                ?? throw DdlStatementBinder.NotPorted("MissingIndexDataSpace");
            if (space.PartitionScheme is not { } scheme)
            {
                reported = space;
                return Classify(lookup, index, space, partitioned: false);
            }

            if (partitionNumber != 0)
            {
                var chosen = scheme.Destination(partitionNumber);
                reported = chosen;
                return Classify(lookup, index, chosen, partitioned: true);
            }

            for (var ordinal = 1; (uint)ordinal <= (uint)scheme.DestinationCount; ordinal++)
            {
                var destination = scheme.Destination(ordinal);
                var kind = Classify(lookup, index, destination, partitioned: true);
                if (kind != ReadOnlyFilegroupKind.None)
                {
                    reported = destination;
                    return kind;
                }
            }
        }

        return ReadOnlyFilegroupKind.None;
    }

    private static ReadOnlyFilegroupKind Classify(
        IDataSpaceLookup lookup,
        IIndexRowsetEntry index,
        IDestinationDataSpace space,
        bool partitioned)
    {
        if (space.FilegroupReadOnly)
        {
            return partitioned ? ReadOnlyFilegroupKind.Partition : ReadOnlyFilegroupKind.Index;
        }

        if ((uint)index.IndexId > 1 || index.LobDataSpaceId is not { } lobId || lookup.DataSpace(lobId) is not { } lob)
        {
            return ReadOnlyFilegroupKind.None;
        }

        if (!(partitioned ? space : lob).FilegroupReadOnly)
        {
            return ReadOnlyFilegroupKind.None;
        }

        return lob.PartitionScheme is not null
            ? ReadOnlyFilegroupKind.PartitionedLargeObject
            : ReadOnlyFilegroupKind.LargeObject;
    }
}
