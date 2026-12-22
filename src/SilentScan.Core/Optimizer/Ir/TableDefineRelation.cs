namespace SilentScan.Core.Optimizer.Ir;

public sealed record DefinedTableColumn(int ColumnId, string Name, int SystemType = 0);

public sealed record DefinedRelationIndex(IReadOnlyList<int> KeyColumnIds)
{
    public int KeyCount => KeyColumnIds.Count;

    public int KeyColumnId(int ordinal) => KeyColumnIds[ordinal - 1];
}

public sealed class DefinedRelation
{
    private readonly HashSet<int> retentionFilterColumns = [];

    public required string FullName { get; init; }

    public StringComparer Names { get; init; } = StringComparer.OrdinalIgnoreCase;

    public bool IsTemporalHistory { get; init; }

    public bool HasTemporalSystemTimePeriod { get; init; }

    public bool IsLedger { get; init; }

    public uint LedgerCurrentTableId { get; init; }

    public bool HasClusteredIndex { get; init; }

    public IReadOnlyList<DefinedRelationIndex> Indexes { get; init; } = [];

    public IReadOnlyList<DefinedTableColumn> Columns { get; init; } = [];

    public IReadOnlyDictionary<int, int> GeneratedAlwaysColumns { get; init; } = new Dictionary<int, int>();

    public int RetentionFilterColumnId { get; private set; } = -1;

    public IReadOnlyCollection<int> RetentionFilterColumns => retentionFilterColumns;

    public int ColumnCount => Columns.Count;

    public DefinedTableColumn NthColumn(int ordinal) => Columns[ordinal - 1];

    public DefinedTableColumn Column(int columnId) => Columns.First(column => column.ColumnId == columnId);

    public int ColumnSystemType(int columnId) => Column(columnId).SystemType;

    public int ColumnIdFromName(string name) => Columns.FirstOrDefault(column => Names.Equals(column.Name, name))?.ColumnId ?? -1;

    public int GeneratedAlwaysColumnId(int kind) => GeneratedAlwaysColumns.TryGetValue(kind, out var column) ? column : -1;

    public void UseRetentionFilterColumn(int columnId)
    {
        RetentionFilterColumnId = columnId;
        retentionFilterColumns.Add(columnId);
    }

    public void RemoveRetentionFilterColumnId() => RetentionFilterColumnId = -1;

    public void SetRetentionFilterColumn(int columnId, bool value)
    {
        if (value)
        {
            retentionFilterColumns.Add(columnId);
        }
        else
        {
            retentionFilterColumns.Remove(columnId);
        }
    }
}
