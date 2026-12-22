namespace SilentScan.Core.Optimizer.Ir;

public sealed record DefinedTableColumn(int ColumnId, string Name);

public interface IDefinedRelationIndex
{
    int KeyCount { get; }

    int KeyColumnId(int ordinal);
}

public interface IDefinedRelation
{
    string FullName { get; }

    bool IsTemporalHistory { get; }

    bool HasTemporalSystemTimePeriod { get; }

    bool IsLedger { get; }

    uint LedgerCurrentTableId { get; }

    bool HasClusteredIndex { get; }

    IReadOnlyList<IDefinedRelationIndex> Indexes { get; }

    int ColumnCount { get; }

    DefinedTableColumn NthColumn(int ordinal);

    DefinedTableColumn Column(int columnId);

    int ColumnSystemType(int columnId);

    int ColumnIdFromName(string name);

    int GeneratedAlwaysColumnId(int kind);

    int RetentionFilterColumnId { get; }

    void RemoveRetentionFilterColumnId();

    void SetRetentionFilterColumn(int columnId, bool value);
}
