using SilentScan.Core.Catalog;

namespace SilentScan.Core.Optimizer.Ir;

public static class ScannedValueReferenceKind
{
    public const byte TableColumn = 2;
}

public sealed class TableColumnValueReference(string name, TypeInfo type, TableBinding table, int ordinal, IEqualityComparer<string> names)
    : ValueReference(name, type.CollationWord)
{
    private const byte NotNullFlag = 1;

    public override byte Kind => ScannedValueReferenceKind.TableColumn;

    public bool RejectsModification { get; set; }

    public bool MarkedUsed { get; set; }

    public TypeInfo Type { get; private set; } = type;

    public TableBinding Table { get; } = table;

    public int Ordinal { get; } = ordinal;

    public override IEqualityComparer<string> NameComparer => names;

    public override byte TypeByte => Type.Xvt;

    public override TableBinding? OwnerTable => Table;

    public override bool RequiresReadNotice => false;

    public override bool WaivesReadNotice => false;

    public override void MarkNullExtended() => Type = Type with { Flags = (byte)(Type.Flags & ~NotNullFlag) };
}

public sealed class BindColumnSession : ColumnLookupSession
{
    private readonly Dictionary<(TableBinding Table, int Ordinal), ValueReference> columns = [];

    public static BindColumnSession For(BindSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var scanned = session.Catalog.Scanned ?? throw new NotSupportedException("binding without a scanned catalog");
        return new BindColumnSession
        {
            Errors = session,
            CurrentDatabaseNames = scanned.IdentifierComparer,
            Keywords = StringComparer.OrdinalIgnoreCase,
            SystemColumnNames = StringComparer.OrdinalIgnoreCase,
            ServerName = string.Empty,
            CurrentDatabaseId = (ushort)ScannedCatalogAccess.CurrentDatabaseId,
            CompatibilityLevel = session.Settings.CompatibilityLevel,
            LoadContext = new ColumnLoadContext(0, 0, false),
        };
    }

    public override ICatalogObject? FindQualifierObject(ObjectNameParts name, out uint number) =>
        throw new NotSupportedException(nameof(FindQualifierObject));

    public override IndexHint? FindIndexHint(TableBinding table) => throw new NotSupportedException(nameof(FindIndexHint));

    public override int ResolveIndexHintId(TableBinding table, string name) => throw new NotSupportedException(nameof(ResolveIndexHintId));

    public override int ColumnstoreIndexId(TableBinding table) => throw new NotSupportedException(nameof(ColumnstoreIndexId));

    public override ValueReference ReferenceColumn(TableBinding table, int columnId) => throw new NotSupportedException(nameof(ReferenceColumn));

    public override ValueReference? BaseColumn(TableBinding table, int ordinal)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (columns.TryGetValue((table, ordinal), out var cached))
        {
            return cached;
        }

        var relation = table.Found?.Relation ?? throw new NotSupportedException($"columns of {table.DisplayName}");
        return table.LoadColumn(this, relation.ColumnAt(ordinal));
    }

    public override ValueReference? CachedColumn(TableBinding table, int ordinal) => columns.GetValueOrDefault((table, ordinal));

    public void Replace(TableBinding table, int ordinal, ValueReference column) => columns[(table, ordinal)] = column;

    public IDictionary<TableBinding, IReadOnlyList<CatalogColumn>> Declared { get; } = new Dictionary<TableBinding, IReadOnlyList<CatalogColumn>>();

    public override ValueReference BuildColumn(TableBinding table, ICatalogColumn column)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(column);
        var built = new TableColumnValueReference(column.Name, column.Type(), table, column.Ordinal, CurrentDatabaseNames);
        columns[(table, column.Ordinal)] = built;
        return built;
    }

    public override void CheckColumnNameCollation(ColumnQualifier qualifier, int attribute, string name, ValueReference column) =>
        throw new NotSupportedException(nameof(CheckColumnNameCollation));
}

public sealed class BoundViewNameSpace : ViewNameSpace
{
    public BoundViewNameSpace(ColumnLookupSession session, TableBinding table)
        : base(session, new ColumnHash(session.CurrentDatabaseNames))
    {
        Table = table;
        SourceTable = table;
    }

    protected override void EnsureColumnsLoaded() =>
        LoadedColumnCount = (int)(SourceTable?.Found?.Relation?.ColumnCount ?? throw new NotSupportedException("columns of the view"));

    protected override IEnumerable<int> ColumnOrdinals() => Enumerable.Range(0, LoadedColumnCount);
}

public sealed class BoundTableNameSpace : DatabaseTableNameSpace
{
    public BoundTableNameSpace(ColumnLookupSession session, TableBinding table)
        : base(session, new ColumnHash(session.CurrentDatabaseNames))
    {
        Table = table;
        SourceTable = table;
    }

    protected override void EnsureColumnsLoaded() =>
        LoadedColumnCount = (int)(SourceTable?.Found?.Relation?.ColumnCount ?? throw new NotSupportedException("columns of the table"));

    protected override IEnumerable<int> ColumnOrdinals() => Enumerable.Range(0, LoadedColumnCount);
}
