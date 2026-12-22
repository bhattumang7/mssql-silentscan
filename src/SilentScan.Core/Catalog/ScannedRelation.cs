using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Catalog;

public sealed class ScannedRelation : ICatalogRelation
{
    private const byte IndexedViewColumnShapeBit = 0x20;

    private static readonly string[] GraphColumnNames = ["$node_id", "$edge_id"];

    private readonly DatabaseCatalog catalog;

    private readonly CatalogTable? table;

    public CatalogTable? Table => table;

    private readonly IReadOnlyList<string> columnNames;

    private readonly IReadOnlyList<CatalogColumn>? viewColumns;

    internal ScannedRelation(DatabaseCatalog catalog, CatalogTable table)
    {
        this.catalog = catalog;
        this.table = table;
        columnNames = [.. table.Columns.Select(column => column.Name)];
    }

    internal ScannedRelation(DatabaseCatalog catalog, IReadOnlyList<string> viewColumnNames)
    {
        this.catalog = catalog;
        columnNames = viewColumnNames;
    }

    internal ScannedRelation(DatabaseCatalog catalog, IReadOnlyList<CatalogColumn> storedViewColumns)
        : this(catalog, [.. storedViewColumns.Select(column => column.Name)]) => viewColumns = storedViewColumns;

    public RelationAttributes Attributes
    {
        get
        {
            if (table is null)
            {
                return default;
            }

            if (table.IsLedger)
            {
                throw new NotSupportedException($"The scanned catalog has no ledger kind for {table.QualifiedName}.");
            }

            if (columnNames.Any(name => GraphColumnNames.Contains(name, StringComparer.OrdinalIgnoreCase)))
            {
                throw new NotSupportedException($"The scanned catalog has no graph table bits for {table.QualifiedName}.");
            }

            var memory = table.IsMemoryOptimized ? TableBinding.MemoryOptimizedBit : (byte)0;
            var indexedView = table.Kind == CatalogTableKind.IndexedView ? IndexedViewColumnShapeBit : (byte)0;
            return new RelationAttributes(memory, indexedView);
        }
    }

    public uint ColumnCount => (uint)columnNames.Count;

    public bool IsMassivelyParallel => false;

    public uint HistoryTableId => throw new NotSupportedException("The scanned catalog has no history table object id.");

    public uint LedgerCurrentTableId => 0;

    public uint GeneratedEndColumnId => GeneratedColumnId("generated end column id");

    public uint GeneratedStartColumnId => GeneratedColumnId("generated start column id");

    public uint InternalTableKind => 0;

    public byte? InsteadOfInsertTriggerFlags { get; init; }

    public bool IsTemporalCurrentTable =>
        table is not null && catalog.TemporalTablePairs.Any(pair => catalog.IdentifierComparer.Equals(pair.CurrentTableQualifiedName, table.QualifiedName));

    public ICatalogColumn? IdentityColumn
    {
        get
        {
            var index = FindIndex(column => column.IsIdentity);
            return index < 0 ? null : ColumnAt(index);
        }
    }

    public int RowVersionColumnId
    {
        get
        {
            var index = FindIndex(column => column.Type?.Category == SqlTypeCategory.Timestamp);
            return index < 0 ? -1 : index + 1;
        }
    }

    public int RowGuidColumnId => throw new NotSupportedException("The scanned catalog does not record ROWGUIDCOL.");

    public int FullTextKeyColumnId
    {
        get
        {
            var index = table?.FullTextKeyColumnName is { } key ? IndexOfName(key) : -1;
            return index < 0 ? -1 : index + 1;
        }
    }

    public ICatalogIndex? NextIndex(ICatalogIndex? previous)
    {
        if (table is null)
        {
            return null;
        }

        var indexes = table.Indexes.Select(index => new ScannedIndex(index)).OrderBy(index => index.IndexId).ToList();
        return previous is null
            ? indexes.FirstOrDefault()
            : indexes.FirstOrDefault(index => index.IndexId > previous.IndexId);
    }

    public int IndexOfName(string name)
    {
        for (var index = 0; index < columnNames.Count; index++)
        {
            if (catalog.IdentifierComparer.Equals(columnNames[index], name))
            {
                return index;
            }
        }

        return -1;
    }

    public ICatalogColumn ColumnAt(int index) =>
        (table?.Columns ?? viewColumns) is { } columns
            ? new ScannedColumn(catalog, columns[index], index)
            : throw new NotSupportedException($"The scanned catalog has no column types for view column {columnNames[index]}.");

    public ICatalogColumn? FindColumn(int columnId) =>
        columnId > 0 && columnId <= columnNames.Count ? ColumnAt(columnId - 1) : null;

    private int FindIndex(Func<CatalogColumn, bool> match)
    {
        var columns = table?.Columns ?? throw new NotSupportedException("The scanned catalog has no column properties for a view.");
        for (var index = 0; index < columns.Count; index++)
        {
            if (match(columns[index]))
            {
                return index;
            }
        }

        return -1;
    }

    private uint GeneratedColumnId(string value) =>
        table is not null && (table.IsLedger || table.Columns.Any(column => column.IsGeneratedAlwaysPeriod))
            ? throw new NotSupportedException($"The scanned catalog has no {value} for {table.QualifiedName}.")
            : 0u;
}
