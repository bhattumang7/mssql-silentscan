namespace SilentScan.Core.Optimizer.Ir;

public abstract class RelationNameSpace : ColumnNameSpace
{
    private const byte CorrelationBit = 1;

    private const uint FirstExemptKind40 = 3;

    private const uint DatabaseIndependentKind = 3;

    protected RelationNameSpace(ColumnLookupSession session)
        : base(session)
    {
    }

    public TableBinding? Table { get; init; }

    public ObjectNameParts? Alias { get; init; }

    public byte CorrelationFlags { get; init; }

    protected override (int Line, string DisplayName) MissingColumnSource() =>
        (Table?.ErrorLine ?? 0, Table?.DisplayName ?? string.Empty);

    public virtual bool MatchesPrefix(ColumnQualifier qualifier) => MatchesName(qualifier);

    public bool MatchesName(ColumnQualifier qualifier)
    {
        if (qualifier.Kind != 0)
        {
            return qualifier.Kind == ColumnQualifier.CorrelationKind && (CorrelationFlags & CorrelationBit) != 0;
        }

        var name = Alias;
        if (name is null && Table is { } table)
        {
            name = table.GetExposedName();
        }

        var wanted = qualifier.Name;
        if (wanted is null)
        {
            return true;
        }

        if (wanted.Count == 1 && name is not null && name.Count >= 1)
        {
            return Session.CurrentDatabaseNames.Equals(wanted.ObjectName ?? string.Empty, name.ObjectName ?? string.Empty);
        }

        return ObjectNameParts.AreEqual(wanted, name, Session.CurrentDatabaseNames);
    }

    public bool MatchesStoredTablePrefix(ColumnQualifier qualifier)
    {
        var table = Table ?? throw new InvalidOperationException("The relation has no table metadata.");
        switch (qualifier.Kind)
        {
            case 0:
                return (qualifier.Name is null && table.IsTransient) || MatchesName(qualifier);
            case ColumnQualifier.ObjectIdKind:
                return table.ExposedName is null
                    && table.IsSameObject((ushort)qualifier.Word8, qualifier.WordC, (ushort)qualifier.Word10);
            default:
                return MatchesName(qualifier);
        }
    }

    protected internal sealed override ColumnLookupStatus LookupLocalImplementation(int attribute, ColumnQualifier qualifier, string name, LookupResult result)
    {
        var status = LookupRelationColumn(attribute, qualifier, name, result);
        if (status != ColumnLookupStatus.Found || !Session.NeedsCollationCheck)
        {
            return status;
        }

        if (Alias is null)
        {
            var table = Table ?? throw new InvalidOperationException("The relation has no table metadata.");
            if (Session.CurrentDatabaseId != table.DatabaseId)
            {
                return status;
            }
        }

        Session.CheckColumnNameCollation(qualifier, attribute, name, result.RequireColumn());
        return status;
    }

    public abstract ColumnLookupStatus LookupRelationColumn(int attribute, ColumnQualifier qualifier, string name, LookupResult result);

    protected ColumnLookupStatus LookupTableColumn(int attribute, string name, LookupResult result, ColumnHash columns, ref int counter, TableBinding table)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(result);
        ColumnLookupStatus status;
        if (attribute == ColumnAttributes.None)
        {
            status = columns.LookupColumn(name, result, false);
            if (status != ColumnLookupStatus.Found)
            {
                var relation = table.Found?.Relation;
                if (relation is null)
                {
                    return status;
                }

                var index = relation.IndexOfName(name);
                if (index == -1)
                {
                    return status;
                }

                if (!Attach(table.LoadColumn(Session, relation.ColumnAt(index)), result, columns, ref counter))
                {
                    return status;
                }

                status = ColumnLookupStatus.Found;
            }
        }
        else
        {
            status = LookupColumnByAttribute(attribute, name, result);
            if (status != ColumnLookupStatus.Found)
            {
                if (table.Found?.Relation is not { } relation
                    || !Attach(LoadByAttribute(attribute, table, relation), result, columns, ref counter))
                {
                    return status;
                }

                status = ColumnLookupStatus.Found;
            }
        }

        CheckLoadedColumnCollation(attribute, name, result, table);
        return status;
    }

    private static bool Attach(ValueReference? column, LookupResult result, ColumnHash columns, ref int counter)
    {
        if (column is null)
        {
            return false;
        }

        columns.Add(column);
        counter++;
        result.Column = column;
        return true;
    }

    private ValueReference? LoadByAttribute(int attribute, TableBinding table, ICatalogRelation relation)
    {
        if (attribute == ColumnAttributes.Identity)
        {
            return relation.IdentityColumn is { } descriptor ? table.LoadColumn(Session, descriptor) : null;
        }

        var id = attribute switch
        {
            ColumnAttributes.RowVersion => relation.RowVersionColumnId,
            ColumnAttributes.RowGuid => relation.RowGuidColumnId,
            ColumnAttributes.FullTextKey => relation.FullTextKeyColumnId,
            _ => -1,
        };

        return id == -1 ? null : table.LoadColumnById(Session, id);
    }

    private void CheckLoadedColumnCollation(int attribute, string name, LookupResult result, TableBinding table)
    {
        if (!Session.NeedsCollationCheck || attribute != ColumnAttributes.None)
        {
            return;
        }

        var objectType = table.TypeCode;
        var viewOrFunction = objectType == TableObjectKinds.View || objectType == TableObjectKinds.InlineFunction || table.IsTableFunction;
        if (viewOrFunction && unchecked(table.ViewSubKind - FirstExemptKind40) <= 1)
        {
            return;
        }

        if (table.Kind != DatabaseIndependentKind && table.DatabaseId != Session.CurrentDatabaseId)
        {
            return;
        }

        Session.CheckColumnNameCollation(default, attribute, name, result.RequireColumn());
    }

    public ColumnLookupStatus LookupSpecialColumn(int attribute, string name, LookupResult result, TableBinding table)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(result);
        var owner = table.OwningDatabaseId;
        switch (attribute)
        {
            case ColumnAttributes.Special4:
                return Store(table.Special4Column, result);
            case ColumnAttributes.Special400:
                return Store(table.Special400Column, result);
            case ColumnAttributes.Special1000:
                return Store(table.Special1000Column ?? table.Special1000FallbackColumn, result);
            case ColumnAttributes.Special10000:
                return Store(table.Special10000Column, result);
            case ColumnAttributes.Special20000:
                return Store(table.Special20000Column, result);
            case ColumnAttributes.ColumnstoreIndexColumn:
                return LookupColumnstoreColumn(table, result);
            case ColumnAttributes.Special200000:
                return Store(table.Special200000Column, result);
            case ColumnAttributes.Special400000:
                return Store(table.Special400000Column, result);
            case ColumnAttributes.FirstExtended:
                return StoreExtended(table, 2, table.ExtendedColumns?.First, owner, 1, name, result);
            case ColumnAttributes.SecondExtended:
                return StoreExtended(table, 4, table.ExtendedColumns?.First, owner, 2, name, result);
            case ColumnAttributes.ThirdExtended:
                return StoreExtended(table, 4, table.ExtendedColumns?.Third, owner, 3, name, result);
            case ColumnAttributes.FourthExtended:
                return StoreExtended(table, 4, table.ExtendedColumns?.Fourth, owner, 4, name, result);
            default:
                return ColumnLookupStatus.Missing;
        }
    }

    private static ColumnLookupStatus Store(ValueReference? column, LookupResult result)
    {
        if (column is null)
        {
            return ColumnLookupStatus.Missing;
        }

        result.Column = column;
        return ColumnLookupStatus.Found;
    }

    private ColumnLookupStatus LookupColumnstoreColumn(TableBinding table, LookupResult result)
    {
        var hint = Session.FindIndexHint(table);
        if (table.ColumnstoreIndexColumn is null || hint is null)
        {
            return ColumnLookupStatus.Missing;
        }

        var id = hint.Name is { } indexName ? Session.ResolveIndexHintId(table, indexName) : hint.IndexId;
        return id != Session.ColumnstoreIndexId(table) ? ColumnLookupStatus.Missing : Store(table.ColumnstoreIndexColumn, result);
    }

    private ColumnLookupStatus StoreExtended(TableBinding table, byte bit, ValueReference? column, uint owner, int state, string name, LookupResult result)
    {
        if ((table.AttributeByte28 & bit) == 0 && (table.ExtendedMetadataFlags & 1) == 0)
        {
            return ColumnLookupStatus.Missing;
        }

        result.Column = column;
        if (Session.CurrentDatabaseId != owner)
        {
            Session.Errors.Report(new EngineError(13923, 16, state, name) { Line = (uint)table.ErrorLine });
        }

        return ColumnLookupStatus.Found;
    }
}

public abstract class BaseTableNameSpace : RelationNameSpace
{
    protected BaseTableNameSpace(ColumnLookupSession session)
        : base(session)
    {
    }

    public TableBinding? SourceTable { get; init; }

    private int loadedColumnCount;

    public int LoadedColumnCount { get => loadedColumnCount; set => loadedColumnCount = value; }

    protected ref int LoadedCounter => ref loadedColumnCount;

    protected override (int Line, string DisplayName) MissingColumnSource() =>
        (SourceTable?.ErrorLine ?? 0, SourceTable?.DisplayName ?? string.Empty);

    public bool SkipsOrdinal { get; init; }

    public int SkippedOrdinal { get; init; }

    private IEnumerator<int>? ordinals;

    protected abstract void EnsureColumnsLoaded();

    protected abstract IEnumerable<int> ColumnOrdinals();

    public override ColumnLookupStatus LookupRelationColumn(int attribute, ColumnQualifier qualifier, string name, LookupResult result) =>
        ColumnLookupStatus.Missing;

    public override int ColumnCount()
    {
        EnsureColumnsLoaded();
        return LoadedColumnCount;
    }

    public override void StartColumns() => ordinals = ColumnOrdinals().GetEnumerator();

    protected bool TryNextOrdinal(out int ordinal)
    {
        var iterator = ordinals ?? throw new InvalidOperationException("Column iteration was not started.");
        if (iterator.MoveNext())
        {
            ordinal = iterator.Current;
            return true;
        }

        ordinal = 0;
        return false;
    }

    protected TableBinding RequireSource() =>
        SourceTable ?? throw new InvalidOperationException("The relation has no column source.");

    public override ValueReference? NextColumn()
    {
        while (TryNextOrdinal(out var ordinal))
        {
            if (SkipsOrdinal && ordinal == SkippedOrdinal)
            {
                continue;
            }

            var column = Session.BaseColumn(RequireSource(), ordinal);
            if (column is not null)
            {
                return column;
            }
        }

        return null;
    }
}

public abstract class StoredTableNameSpace : BaseTableNameSpace
{
    private const int DisallowedReadNoticeError = 13908;

    protected StoredTableNameSpace(ColumnLookupSession session, ColumnHash columns)
        : base(session) => Columns = columns;

    public ColumnHash Columns { get; }

    public ColumnHash? SystemColumns { get; init; }

    public override bool MatchesPrefix(ColumnQualifier qualifier) => MatchesStoredTablePrefix(qualifier);

    public override ColumnLookupStatus LookupRelationColumn(int attribute, ColumnQualifier qualifier, string name, LookupResult result)
    {
        if (!MatchesPrefix(qualifier))
        {
            return ColumnLookupStatus.OtherQualifier;
        }

        if (attribute != ColumnAttributes.None && !ColumnAttributes.IsAttributeColumn(attribute))
        {
            return attribute == ColumnAttributes.SystemColumn
                ? LookupSystemColumn(SystemColumns, Session, name, result)
                : LookupSpecialColumn(attribute, name, result, RequireSource());
        }

        var status = LookupTableColumn(attribute, name, result, Columns, ref LoadedCounter, RequireSource());
        if (status == ColumnLookupStatus.Found)
        {
            RaiseReadNotice(qualifier, name, result);
        }

        return status;
    }

    private void RaiseReadNotice(ColumnQualifier qualifier, string name, LookupResult result)
    {
        if (qualifier.SkipsReadGuard)
        {
            return;
        }

        var column = result.RequireColumn();
        if (column.RequiresReadNotice && !column.WaivesReadNotice && !Session.SuppressesReadNotice)
        {
            Session.Errors.Report(new EngineError(DisallowedReadNoticeError, 16, 1, name) { Line = (uint)RequireSource().ErrorLine });
        }
    }
}

public abstract class DatabaseTableNameSpace : StoredTableNameSpace
{
    protected DatabaseTableNameSpace(ColumnLookupSession session, ColumnHash columns)
        : base(session, columns)
    {
    }
}

public abstract class ViewNameSpace : StoredTableNameSpace
{
    protected ViewNameSpace(ColumnLookupSession session, ColumnHash columns)
        : base(session, columns)
    {
    }

    public override bool RejectsMissingColumn => true;
}

public abstract class ComputedTableNameSpace : StoredTableNameSpace
{
    private const byte HiddenElementBit = 8;

    private int nextElement;

    protected ComputedTableNameSpace(ColumnLookupSession session, ColumnHash columns)
        : base(session, columns)
    {
    }

    protected abstract int ElementCount { get; }

    protected abstract ValueReference ElementColumn(int index);

    public override int ColumnCount()
    {
        var hidden = (RequireSource().ElementStateFlags & HiddenElementBit) != 0 ? 1 : 0;
        return base.ColumnCount() + (ElementCount - hidden);
    }

    public override void StartColumns()
    {
        base.StartColumns();
        nextElement = 0;
    }

    public override ValueReference? NextColumn()
    {
        if (!TryNextOrdinal(out var ordinal))
        {
            throw new InvalidOperationException("The computed table has no further column ordinal.");
        }

        var column = Session.ReferenceColumn(RequireSource(), ordinal);
        if (column.HasFirstSubstitutionTrait || column.HasSecondSubstitutionTrait)
        {
            return ElementColumn(nextElement++);
        }

        return column;
    }
}

public abstract class CopyNameSpace : RelationNameSpace
{
    private const byte StoredPrefixBit = 1;

    private readonly List<LookupResult> appended = [];

    private int next;

    protected CopyNameSpace(ColumnLookupSession session, ColumnHash columns, ColumnNameSpace source)
        : base(session)
    {
        Columns = columns;
        Source = source;
    }

    public ColumnHash Columns { get; }

    public ColumnNameSpace Source { get; }

    public byte CopyFlags { get; init; }

    public ValueReference? Special1000Column { get; init; }

    public ColumnHash? SystemColumns { get; init; }

    public int Count { get; set; }

    public void Append(LookupResult entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        appended.Add(entry);
    }

    protected abstract TableBinding TableOf(ValueReference column);

    public override int ColumnCount() => Count;

    public override void StartColumns() => next = 0;

    public override ValueReference? NextColumn()
    {
        var index = next++;
        return appended[index].Column;
    }

    public override ColumnLookupStatus LookupRelationColumn(int attribute, ColumnQualifier qualifier, string name, LookupResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var matched = (CopyFlags & StoredPrefixBit) != 0 ? MatchesStoredTablePrefix(qualifier) : MatchesName(qualifier);
        if (!matched)
        {
            return ColumnLookupStatus.OtherQualifier;
        }

        if (attribute != ColumnAttributes.None)
        {
            return LookupOtherAttribute(attribute, name, result);
        }

        if (Columns.LookupColumn(name, result, false) == ColumnLookupStatus.Found)
        {
            return ColumnLookupStatus.Found;
        }

        var status = Source.LookupLocal(ColumnAttributes.None, qualifier.Unqualified(), name, result);
        if (status != ColumnLookupStatus.Found)
        {
            return status;
        }

        var column = result.RequireColumn();
        var table = TableOf(column);
        var loaded = table.LoadColumnById(Session, column.ColumnId())
            ?? throw new InvalidOperationException("The copied column could not be loaded.");
        result.Column = loaded;
        Columns.Add(loaded);
        Append(result);
        Count++;
        return ColumnLookupStatus.Found;
    }

    private ColumnLookupStatus LookupOtherAttribute(int attribute, string name, LookupResult result)
    {
        if (ColumnAttributes.IsAttributeColumn(attribute))
        {
            return LookupColumnByAttribute(attribute, name, result);
        }

        if (attribute == ColumnAttributes.SystemColumn)
        {
            return (CopyFlags & StoredPrefixBit) == 0
                ? ColumnLookupStatus.Missing
                : LookupSystemColumn(SystemColumns, Session, name, result);
        }

        if (attribute == ColumnAttributes.Special1000 && Special1000Column is not null)
        {
            result.Column = Special1000Column;
            return ColumnLookupStatus.Found;
        }

        return ColumnLookupStatus.Missing;
    }
}

public abstract class DerivedTableNameSpace : RelationNameSpace
{
    protected DerivedTableNameSpace(ColumnLookupSession session, ColumnNameSpace child)
        : base(session) => Child = child;

    public ColumnNameSpace Child { get; }

    public byte OwnColumnsFlag { get; init; }

    public ColumnHash? Columns { get; init; }

    public int Count { get; init; }

    public override int ColumnCount() => Count;

    public override void StartColumns() => Child.StartColumns();

    public override ValueReference? NextColumn() => Child.NextColumn();

    public override ColumnLookupStatus LookupRelationColumn(int attribute, ColumnQualifier qualifier, string name, LookupResult result)
    {
        if (!MatchesPrefix(qualifier))
        {
            return ColumnLookupStatus.OtherQualifier;
        }

        if (OwnColumnsFlag == 0)
        {
            return Child.LookupLocal(attribute, qualifier.Unqualified(), name, result);
        }

        if (attribute == ColumnAttributes.None)
        {
            var columns = Columns ?? throw new InvalidOperationException("The derived table has no column hash.");
            return columns.LookupColumn(name, result, false);
        }

        return ColumnAttributes.IsAttributeColumn(attribute) ? LookupColumnByAttribute(attribute, name, result) : ColumnLookupStatus.Missing;
    }
}

public abstract class EmptyTableNameSpace : RelationNameSpace
{
    protected EmptyTableNameSpace(ColumnLookupSession session)
        : base(session)
    {
    }

    public override int ColumnCount() => -1;

    public override void StartColumns()
    {
    }

    public override ValueReference? NextColumn() => null;

    public override ColumnLookupStatus LookupRelationColumn(int attribute, ColumnQualifier qualifier, string name, LookupResult result) =>
        EmptyStatus(qualifier);
}

public sealed class TableFunctionNameSpace : RelationNameSpace
{
    private readonly IReadOnlyList<ValueReference> listed;

    private int next;

    public TableFunctionNameSpace(ColumnLookupSession session, ColumnHash columns, IReadOnlyList<ValueReference> listed, ColumnNameSpace? inner)
        : base(session)
    {
        Columns = columns;
        this.listed = listed;
        Inner = inner;
    }

    public ColumnHash Columns { get; }

    public ColumnNameSpace? Inner { get; }

    public override int ColumnCount() => listed.Count;

    public override void StartColumns() => next = 0;

    public override ValueReference? NextColumn()
    {
        var index = next++;
        return index < listed.Count ? listed[index] : null;
    }

    public override ColumnLookupStatus LookupRelationColumn(int attribute, ColumnQualifier qualifier, string name, LookupResult result)
    {
        if (!MatchesPrefix(qualifier))
        {
            return Inner?.LookupLocal(attribute, qualifier, name, result) ?? ColumnLookupStatus.OtherQualifier;
        }

        ColumnLookupStatus status;
        if (attribute == ColumnAttributes.None)
        {
            status = Columns.LookupColumn(name, result, false);
        }
        else
        {
            status = ColumnAttributes.IsAttributeColumn(attribute)
                ? LookupColumnByAttribute(attribute, name, result)
                : ColumnLookupStatus.Missing;
        }

        if (Inner is null)
        {
            return status;
        }

        var secondary = Inner.LookupLocal(attribute, qualifier, name, result);
        if (secondary != ColumnLookupStatus.Found)
        {
            return status;
        }

        return status switch
        {
            ColumnLookupStatus.Found => ColumnLookupStatus.Ambiguous,
            ColumnLookupStatus.Missing => ColumnLookupStatus.Found,
            _ => status,
        };
    }
}

public sealed class PivotNameSpace : RelationNameSpace
{
    private readonly IReadOnlyList<ValueReference> listed;

    private int next;

    public PivotNameSpace(ColumnLookupSession session, ColumnHash columns, IReadOnlyList<ValueReference> listed)
        : base(session)
    {
        Columns = columns;
        this.listed = listed;
    }

    public ColumnHash Columns { get; }

    public override int ColumnCount() => listed.Count;

    public override void StartColumns() => next = 0;

    public override ValueReference? NextColumn() => listed[next++];

    public override ColumnLookupStatus LookupRelationColumn(int attribute, ColumnQualifier qualifier, string name, LookupResult result)
    {
        if (!MatchesName(qualifier))
        {
            return ColumnLookupStatus.OtherQualifier;
        }

        if (attribute == ColumnAttributes.None)
        {
            return Columns.LookupColumn(name, result, false);
        }

        return ColumnAttributes.IsAttributeColumn(attribute) ? LookupColumnByAttribute(attribute, name, result) : ColumnLookupStatus.Missing;
    }
}

public sealed class AliasNameSpace : RelationNameSpace
{
    public AliasNameSpace(ColumnLookupSession session, ColumnNameSpace target)
        : base(session) => Target = target;

    public ColumnNameSpace Target { get; }

    public override int ColumnCount() => Target.ColumnCount();

    public override void StartColumns() => Target.StartColumns();

    public override ValueReference? NextColumn() => Target.NextColumn();

    public override ColumnLookupStatus LookupRelationColumn(int attribute, ColumnQualifier qualifier, string name, LookupResult result) =>
        MatchesName(qualifier)
            ? Target.LookupLocal(attribute, qualifier.Unqualified(), name, result)
            : ColumnLookupStatus.OtherQualifier;
}

public abstract class TriggerDeltaNameSpace : RelationNameSpace
{
    private const byte KeepsOwnColumnBit = 8;

    private int cachedCount;

    protected TriggerDeltaNameSpace(ColumnLookupSession session, ColumnHash columns, ColumnNameSpace inner)
        : base(session)
    {
        Columns = columns;
        Inner = inner;
    }

    public ColumnHash Columns { get; }

    public ColumnNameSpace Inner { get; }

    public TableBinding? SourceTable { get; init; }

    public int CachedCount { get => cachedCount; set => cachedCount = value; }

    private IEnumerator<int>? ordinals;

    protected abstract int SourceColumnCount { get; }

    protected abstract IEnumerable<int> ColumnOrdinals();

    protected abstract void ReloadColumns();

    private TableBinding RequireSource() =>
        SourceTable ?? throw new InvalidOperationException("The relation has no column source.");

    public override int ColumnCount()
    {
        if (SourceColumnCount != CachedCount)
        {
            CachedCount = SourceColumnCount;
            ReloadColumns();
        }

        return CachedCount;
    }

    public override void StartColumns()
    {
        ordinals = ColumnOrdinals().GetEnumerator();
        Inner.StartColumns();
    }

    public override ValueReference? NextColumn()
    {
        var iterator = ordinals ?? throw new InvalidOperationException("Column iteration was not started.");
        if (!iterator.MoveNext())
        {
            throw new InvalidOperationException("The trigger table has no further column ordinal.");
        }

        var ordinal = iterator.Current;
        var column = Session.ReferenceColumn(RequireSource(), ordinal);
        if (column.IsDeltaOwnColumn && (RequireSource().ElementStateFlags & KeepsOwnColumnBit) != 0)
        {
            return column;
        }

        return Inner.NextColumn();
    }

    public override ColumnLookupStatus LookupRelationColumn(int attribute, ColumnQualifier qualifier, string name, LookupResult result)
    {
        if (!MatchesPrefix(qualifier))
        {
            return ColumnLookupStatus.OtherQualifier;
        }

        if (attribute == ColumnAttributes.SystemColumn)
        {
            return ColumnLookupStatus.Missing;
        }

        return LookupTableColumn(attribute, name, result, Columns, ref cachedCount, RequireSource());
    }
}

public abstract class ExpressionTableNameSpace : BaseTableNameSpace
{
    protected ExpressionTableNameSpace(ColumnLookupSession session, ColumnHash columns)
        : base(session) => Columns = columns;

    public ColumnHash Columns { get; }

    public override ColumnLookupStatus LookupRelationColumn(int attribute, ColumnQualifier qualifier, string name, LookupResult result)
    {
        if (!MatchesPrefix(qualifier))
        {
            return ColumnLookupStatus.OtherQualifier;
        }

        if (attribute != ColumnAttributes.None && !ColumnAttributes.IsAttributeColumn(attribute))
        {
            return attribute == ColumnAttributes.SystemColumn
                ? ColumnLookupStatus.Missing
                : LookupSpecialColumn(attribute, name, result, RequireSource());
        }

        return LookupTableColumn(attribute, name, result, Columns, ref LoadedCounter, RequireSource());
    }
}
