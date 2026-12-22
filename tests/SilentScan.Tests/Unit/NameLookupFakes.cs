using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

internal sealed class FakeSink : ILookupErrorSink
{
    public List<LookupError> Errors { get; } = [];

    public IEnumerable<int> Numbers => Errors.Select(e => e.Number);

    public void Raise(LookupError failure) => Errors.Add(failure);
}

internal sealed class FakeSession : ColumnLookupSession
{
    public FakeObject? Object { get; set; }

    public uint Number { get; set; }

    public List<ObjectNameParts> Looked { get; } = [];

    public int CollationChecks { get; private set; }

    public FakeSink Sink => (FakeSink)Errors;

    public override ICatalogObject? FindQualifierObject(ObjectNameParts name, out uint number)
    {
        Looked.Add(name);
        number = Number;
        return Object;
    }

    public override void CheckColumnNameCollation(ColumnQualifier qualifier, int attribute, string name, ValueReference column) => CollationChecks++;

    public override IndexHint? FindIndexHint(TableBinding table) => table.Data().Hint;

    public override int ResolveIndexHintId(TableBinding table, string name) => table.Data().HintId;

    public override int ColumnstoreIndexId(TableBinding table) => table.Data().Columnstore;

    public override ValueReference ReferenceColumn(TableBinding table, int columnId) => table.Data().Referenced[columnId];

    public override ValueReference? BaseColumn(TableBinding table, int ordinal) => table.Data().Bases.GetValueOrDefault(ordinal);

    public override ValueReference? CachedColumn(TableBinding table, int ordinal) => table.Data().Cached.GetValueOrDefault(ordinal);

    public override ValueReference BuildColumn(TableBinding table, ICatalogColumn column) =>
        new FakeColumn($"built{column.Ordinal}") { Id = column.Ordinal };

    public static FakeSession Create(
        int level = 160,
        bool tracks = false,
        bool pending = false,
        bool internalRun = false,
        bool bySetting = false,
        bool byTrace = false,
        ColumnLoadContext? context = null) => new()
        {
            Errors = new FakeSink(),
            CurrentDatabaseNames = StringComparer.OrdinalIgnoreCase,
            Keywords = StringComparer.OrdinalIgnoreCase,
            SystemColumnNames = StringComparer.OrdinalIgnoreCase,
            ServerName = "srv",
            CurrentDatabaseId = 5,
            CompatibilityLevel = level,
            LoadContext = context ?? new ColumnLoadContext(0, 0, false),
            TracksCollationDependencies = tracks,
            HasPendingCollationChange = pending,
            IsInternalExecution = internalRun,
            ReadNoticeDisabledBySetting = bySetting,
            ReadNoticeDisabledByTrace = byTrace,
        };
}

internal sealed class ScriptedNameSpace : ColumnNameSpace
{
    private readonly ColumnLookupStatus status;

    private int next;

    public ScriptedNameSpace(ColumnLookupSession session, ColumnLookupStatus status, ValueReference? column = null, byte flags = 0)
        : base(session)
    {
        this.status = status;
        Column = column;
        Flags = flags;
    }

    public ValueReference? Column { get; }

    public byte Flags { get; }

    public List<(int Attribute, ColumnQualifier Qualifier)> Calls { get; } = [];

    public List<ValueReference?> Listed { get; } = [];

    public int Starts { get; private set; }

    public override int ColumnCount() => Listed.Count;

    public override void StartColumns()
    {
        Starts++;
        next = 0;
    }

    public override ValueReference? NextColumn() => next < Listed.Count ? Listed[next++] : null;

    protected internal override ColumnLookupStatus LookupLocalImplementation(int attribute, ColumnQualifier qualifier, string name, LookupResult result)
    {
        Calls.Add((attribute, qualifier));
        if (status is ColumnLookupStatus.Found or ColumnLookupStatus.Ambiguous)
        {
            result.Column = Column;
            result.Flags = Flags;
        }

        return status;
    }
}

internal sealed class TestCopy(ColumnLookupSession session, ColumnHash columns, ColumnNameSpace source, TableBinding target)
    : CopyNameSpace(session, columns, source)
{
    protected override TableBinding TableOf(ValueReference column) => target;
}

internal sealed class TestStored(ColumnLookupSession session, ColumnHash columns) : DatabaseTableNameSpace(session, columns)
{
    public List<int> Ordinals { get; } = [];

    public int Loads { get; private set; }

    protected override void EnsureColumnsLoaded() => Loads++;

    protected override IEnumerable<int> ColumnOrdinals() => Ordinals;
}

internal sealed class TestView(ColumnLookupSession session, ColumnHash columns) : ViewNameSpace(session, columns)
{
    protected override void EnsureColumnsLoaded()
    {
    }

    protected override IEnumerable<int> ColumnOrdinals() => [0];
}

internal sealed class TestComputed(ColumnLookupSession session, ColumnHash columns, params ValueReference[] elements)
    : ComputedTableNameSpace(session, columns)
{
    public List<int> Ordinals { get; } = [];

    protected override int ElementCount => elements.Length;

    protected override ValueReference ElementColumn(int index) => elements[index];

    protected override void EnsureColumnsLoaded()
    {
    }

    protected override IEnumerable<int> ColumnOrdinals() => Ordinals;
}

internal sealed class TestExpressionTable(ColumnLookupSession session, ColumnHash columns) : ExpressionTableNameSpace(session, columns)
{
    protected override void EnsureColumnsLoaded()
    {
    }

    protected override IEnumerable<int> ColumnOrdinals() => [];
}

internal sealed class TestDelta(ColumnLookupSession session, ColumnHash columns, ColumnNameSpace inner) : TriggerDeltaNameSpace(session, columns, inner)
{
    public int Total { get; set; }

    public int Reloads { get; private set; }

    public List<int> Ordinals { get; } = [];

    protected override int SourceColumnCount => Total;

    protected override IEnumerable<int> ColumnOrdinals() => Ordinals;

    protected override void ReloadColumns() => Reloads++;
}

internal sealed class TestDerived(ColumnLookupSession session, ColumnNameSpace child) : DerivedTableNameSpace(session, child);

internal sealed class TestEmptyTable(ColumnLookupSession session) : EmptyTableNameSpace(session);

internal sealed class TestPseudo(ColumnLookupSession session, ColumnHash cache) : PseudoTableNameSpace(session, cache)
{
    public List<ValueReference> Added { get; } = [];

    protected override ValueReference AddColumnReference(LookupResult source)
    {
        var copy = new FakeColumn(source.RequireColumn().Name);
        Added.Add(copy);
        return copy;
    }
}

internal static class Names
{
    public static ObjectNameParts Table(string name) => new(null, null, null, name, 1);

    public static ColumnQualifier Qualified(string name) => new(0, 0, Table(name), 0, 0, 0, 0);

    public static ColumnQualifier Kind(uint flags) => new(flags, 0, null, 0, 0, 0, 0);

    public static ColumnHash Hash(params ValueReference[] columns)
    {
        var hash = new ColumnHash(StringComparer.OrdinalIgnoreCase);
        foreach (var column in columns)
        {
            hash.Add(column);
        }

        return hash;
    }
}
