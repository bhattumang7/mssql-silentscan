using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class TableBinding
{
    internal const uint FirstSharedColumnKind = 6;

    private const uint SecondSharedColumnKind = 10;

    private const uint UnregisteredCopyKind = 10;

    public bool SharesColumnReferences { get; set; }

    public BoundExpression? HostExpression { get; set; }

    public bool CopiesColumnReferences =>
        Kind is not (FirstSharedColumnKind or SecondSharedColumnKind)
        && TypeCode != TableObjectKinds.Synonym
        && !SharesColumnReferences;

    public bool RegistersCopy => Kind != UnregisteredCopyKind;

    public TableBinding Copy(Func<TableBinding, TableBinding?>? mapped = null)
    {
        if (ComputedColumns.Count > 0)
        {
            throw new NotSupportedException("the copy of computed column expressions of table metadata");
        }

        if (Remote is not null)
        {
            throw new NotSupportedException("the copy of remote table metadata");
        }

        if (Special4Column is not null
            || Special400Column is not null
            || Special1000Column is not null
            || Special1000FallbackColumn is not null
            || Special10000Column is not null
            || Special20000Column is not null
            || ColumnstoreIndexColumn is not null
            || Special200000Column is not null
            || Special400000Column is not null
            || ExtendedColumns is not null)
        {
            throw new NotSupportedException("the copy of special column references of table metadata");
        }

        var copy = (TableBinding)MemberwiseClone();
        copy.Enclosing = Enclosing is null ? null : mapped?.Invoke(Enclosing) ?? Enclosing;
        copy.Hints = Hints?.Copy();
        copy.FirstRegisteredSameObject = null;
        copy.QueryOrdinal = 0;
        copy.HostExpression = null;
        if (Kind == FirstSharedColumnKind)
        {
            ReduceToSharedCopy(copy);
        }

        return copy;
    }

    private void ReduceToSharedCopy(TableBinding copy)
    {
        copy.Hints = Hints;
        copy.Enclosing = null;
        copy.IsModificationTarget = false;
        if (TypeCode == TableObjectKinds.Synonym)
        {
            return;
        }

        copy.TypeCode = 0;
        copy.CatalogFlags = 0;
        copy.ObjectId = 0;
        copy.DatabaseId = 0;
        copy.LedgerCurrentTableId = 0;
        copy.Found = null;
    }
}

public sealed class TargetCopyMap(QueryBindState query, BindColumnSession session) : ValueReferenceMap
{
    public const byte PassThroughBit = 1;

    public const byte SharedObjectsBit = 2;

    public const byte UnmappedSeenBit = 4;

    private readonly Dictionary<ValueReference, ValueReference> references = new(ReferenceEqualityComparer.Instance);

    private readonly Dictionary<TableBinding, TableBinding> copies = new(ReferenceEqualityComparer.Instance);

    private readonly Dictionary<TableBinding, TableBinding> sources = new(ReferenceEqualityComparer.Instance);

    public TableBinding CopyTable(TableBinding source)
    {
        ArgumentNullException.ThrowIfNull(source);
        TableBinding? enclosing = null;
        if (source.Kind != TableBinding.FirstSharedColumnKind && source.Enclosing is { } original)
        {
            if (original.TypeCode == TableObjectKinds.Synonym)
            {
                CopyTable(original);
            }

            enclosing = copies.GetValueOrDefault(original) ?? (original.SharesColumnReferences ? CopyTable(original) : original);
        }

        var copy = source.Copy(_ => enclosing);
        if (source.RegistersCopy)
        {
            AddTable(source, copy);
        }

        if (source.CopiesColumnReferences)
        {
            CopyColumns(source, copy);
        }

        return copy;
    }

    public void AddTable(TableBinding source, TableBinding copy)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(copy);
        copies[source] = copy;
        sources[copy] = source;
        BoundTableMetadataBinder.Register(query, copy);
    }

    public TableBinding? RemapTable(TableBinding table) =>
        copies.TryGetValue(table, out var copy) ? copy : (Flags & PassThroughBit) != 0 ? table : null;

    public TableBinding? SourceOf(TableBinding copy) => sources.GetValueOrDefault(copy);

    public void Add(ValueReference source, ValueReference copy)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(copy);
        references[source] = copy;
        copy.Number = NextReferenceNumber();
    }

    public override ValueReference? MapReference(ValueReference? reference)
    {
        if (reference is null)
        {
            return null;
        }

        if (references.TryGetValue(reference, out var copy))
        {
            return copy;
        }

        if ((Flags & PassThroughBit) == 0)
        {
            return null;
        }

        Flags |= UnmappedSeenBit;
        return reference;
    }

    public override uint NextReferenceNumber() => ++query.LastReferenceNumber;

    public override BoundExpression? NestedSource() => null;

    public override ValueReferenceMap CreateNestedMap() =>
        throw new NotSupportedException("a nested value reference map of a data modification target");

    public override TableMetadata MapTable(TableMetadata table) =>
        throw new NotSupportedException("a cursor table in the copy of a data modification target");

    public override void PrepareTableCopy(TableMetadata table, object arena) =>
        throw new NotSupportedException("a view anchor in the copy of a data modification target");

    private void CopyColumns(TableBinding source, TableBinding copy)
    {
        var relation = source.Found?.Relation ?? throw new NotSupportedException("columns of the table");
        if (session.Declared.TryGetValue(source, out var declared))
        {
            session.Declared[copy] = declared;
        }

        for (var index = 0; index < relation.ColumnCount; index++)
        {
            var column = relation.ColumnAt(index);
            if (session.CachedColumn(source, column.Ordinal) is not { } original)
            {
                continue;
            }

            var copied = copy.LoadColumn(session, column)
                ?? throw new InvalidOperationException("The copied column could not be loaded.");
            if (original is TableColumnValueReference flagged && copied is TableColumnValueReference target)
            {
                target.RejectsModification = flagged.RejectsModification;
                target.MarkedUsed = flagged.MarkedUsed;
            }

            Add(original, copied);
        }
    }
}

public sealed class TargetCopyNameSpace : CopyNameSpace
{
    private const byte StoredPrefixBit = 1;

    private const byte SparseColumnSetBit = 8;

    private readonly TargetCopyMap map;

    private TargetCopyNameSpace(ColumnLookupSession session, DatabaseTableNameSpace source, TargetCopyMap map, TableBinding copy, bool dropsCorrelation)
        : base(session, new ColumnHash(session.CurrentDatabaseNames), source)
    {
        this.map = map;
        Table = copy;
        Alias = dropsCorrelation ? null : source.Alias;
        CorrelationFlags = source.CorrelationFlags;
        CopyFlags = StoredPrefixBit;
        SystemColumns = source.SystemColumns;
        Special1000Column = copy.Special1000Column ?? copy.Special1000FallbackColumn;
    }

    public static TargetCopyNameSpace Create(
        ColumnLookupSession session,
        ColumnNameSpace source,
        TargetCopyMap map,
        TableBinding copy,
        bool dropsCorrelation)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(copy);
        var table = source as DatabaseTableNameSpace
            ?? throw new NotSupportedException($"the copy of a {source.GetType().Name} as a data modification target");
        if (table.SystemColumns is not null)
        {
            throw new NotSupportedException("the system columns of a copied data modification target");
        }

        if ((copy.AttributeByte21E & SparseColumnSetBit) != 0)
        {
            throw new NotSupportedException("a copied data modification target with a sparse column set");
        }

        var created = new TargetCopyNameSpace(session, table, map, copy, dropsCorrelation);
        var count = table.ColumnCount();
        table.StartColumns();
        for (var index = 0; index < count; index++)
        {
            var mapped = map.MapReference(table.NextColumn())
                ?? throw new InvalidOperationException("A column of the copied target has no mapping.");
            created.Append(new LookupResult { Column = mapped });
            created.Columns.Add(mapped);
        }

        created.Count = count;
        return created;
    }

    protected override TableBinding TableOf(ValueReference column) =>
        map.RemapTable(((TableColumnValueReference)column).Table)
        ?? throw new InvalidOperationException("The column has no copied table.");
}

public sealed class TargetCopyEnvironment(BindSession session) : ICopyEnvironment
{
    public ulong AvailableStackBytes => session.AvailableStackBytes;

    public void Report(EngineError raised) => session.Report(raised);

    public string ComposeName(IReadOnlyList<string> parts) => throw new NotSupportedException(nameof(ComposeName));

    public void InitializeRemoteReference(RemoteTableValueReference copy) =>
        throw new NotSupportedException(nameof(InitializeRemoteReference));

    public void ApplyRemoteColumnType(RemoteTableValueReference copy, RemoteTableValueReference source) =>
        throw new NotSupportedException(nameof(ApplyRemoteColumnType));

    public void SetDerivedTableName(RemoteTableValueReference copy, string name) =>
        throw new NotSupportedException(nameof(SetDerivedTableName));

    public bool RemoteSourceNeedsExtraStep(RemoteTableValueReference source) =>
        throw new NotSupportedException(nameof(RemoteSourceNeedsExtraStep));

    public void ApplyRemoteExtraStep(RemoteTableValueReference copy) =>
        throw new NotSupportedException(nameof(ApplyRemoteExtraStep));
}
