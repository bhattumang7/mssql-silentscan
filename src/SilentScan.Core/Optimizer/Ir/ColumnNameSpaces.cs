namespace SilentScan.Core.Optimizer.Ir;

public abstract class ColumnNameSpace
{
    private const byte EmptyBit = 4;

    private const int MissingColumnError = 5370;

    private const int ExtendedColumnDatabaseError = 13923;

    private const byte UserTypeByte = 0xf0;

    private const byte XmlTypeByte = 0xf1;

    private const byte RowVersionTypeByte = 0xbd;

    private const byte FirstExtendedMetadataBit = 2;

    private const byte LaterExtendedMetadataBit = 4;

    private const byte ExtendedAlternateBit = 1;

    protected ColumnNameSpace(ColumnLookupSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        Session = session;
    }

    public ColumnLookupSession Session { get; }

    public byte StateFlags { get; set; }

    public static ColumnLookupStatus EmptyStatus(ColumnQualifier qualifier) =>
        qualifier.IsUnqualified ? ColumnLookupStatus.Missing : ColumnLookupStatus.OtherQualifier;

    public ColumnLookupStatus LookupLocal(int attribute, ColumnQualifier qualifier, string name, LookupResult result) =>
        (StateFlags & EmptyBit) != 0 ? EmptyStatus(qualifier) : LookupLocalImplementation(attribute, qualifier, name, result);

    protected internal abstract ColumnLookupStatus LookupLocalImplementation(int attribute, ColumnQualifier qualifier, string name, LookupResult result);

    public static ColumnLookupStatus LookupSystemColumn(ColumnHash? hash, ColumnLookupSession session, string name, LookupResult result)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(result);
        var entry = hash?.Find(name, session.SystemColumnNames);
        if (entry is null)
        {
            return ColumnLookupStatus.Missing;
        }

        result.CopyFrom(entry);
        return ColumnLookupStatus.Found;
    }

    public virtual bool RejectsMissingColumn => false;

    public abstract int ColumnCount();

    public abstract void StartColumns();

    public abstract ValueReference? NextColumn();

    protected virtual (int Line, string DisplayName) MissingColumnSource() => (0, string.Empty);

    public ColumnLookupStatus LookupColumnByAttribute(int attribute, string name, LookupResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var count = ColumnCount();
        StartColumns();
        var matches = 0;
        var userTyped = false;
        for (var index = 0; index < count; index++)
        {
            var column = NextColumn();
            if (RejectsMissingColumn && column is null)
            {
                var (line, displayName) = MissingColumnSource();
                Session.Errors.Report(new EngineError(MissingColumnError, 16, 2, displayName) { Line = (uint)line });
                Session.Errors.Report(new EngineError(MissingColumnError, 25, 2) { Line = (uint)line });
            }

            if (column is null)
            {
                throw new InvalidOperationException("A name space returned no column during an attribute search.");
            }

            if (!Matches(attribute, name, column))
            {
                continue;
            }

            matches++;
            result.Column = column;
            userTyped |= column.TypeByte is UserTypeByte or XmlTypeByte;
        }

        if (matches > 1)
        {
            result.Flags = (byte)((result.Flags & ~LookupResult.AmbiguousAttributeTypeBit) | (userTyped ? LookupResult.AmbiguousAttributeTypeBit : 0));
            return ColumnLookupStatus.Ambiguous;
        }

        if (matches == 1)
        {
            return ColumnLookupStatus.Found;
        }

        return attribute == ColumnAttributes.FullTextKey ? ColumnLookupStatus.MissingFullTextKey : ColumnLookupStatus.Missing;
    }

    private bool Matches(int attribute, string name, ValueReference column)
    {
        var table = column.BaseColumn()?.OwnerTable;
        var owner = table?.OwningDatabaseId ?? 0;
        switch (attribute)
        {
            case ColumnAttributes.FullTextKey:
                return column.IsFullTextKey;
            case ColumnAttributes.RowGuid:
                return column.BaseColumn() is { IsRowGuid: true };
            case ColumnAttributes.Identity:
                return column.IsIdentity;
            case ColumnAttributes.RowVersion:
                return column.TypeByte == RowVersionTypeByte;
            case ColumnAttributes.FirstExtended:
                return MatchesExtended(table, FirstExtendedMetadataBit, owner, 5, name) && column.HasFirstExtendedTrait;
            case ColumnAttributes.SecondExtended:
                return MatchesExtended(table, LaterExtendedMetadataBit, owner, 6, name) && column.HasFirstExtendedTrait;
            case ColumnAttributes.ThirdExtended:
                return MatchesExtended(table, LaterExtendedMetadataBit, owner, 7, name) && column.HasThirdExtendedTrait;
            case ColumnAttributes.FourthExtended:
                return MatchesExtended(table, LaterExtendedMetadataBit, owner, 8, name) && column.HasFourthExtendedTrait;
            default:
                return false;
        }
    }

    private bool MatchesExtended(TableBinding? table, byte bit, uint owner, int state, string name)
    {
        if (table is null || ((table.AttributeByte28 & bit) == 0 && (table.ExtendedMetadataFlags & ExtendedAlternateBit) == 0))
        {
            return false;
        }

        if (Session.CurrentDatabaseId != owner)
        {
            Session.Errors.Report(new EngineError(ExtendedColumnDatabaseError, 16, state, name) { Line = (uint)table.ErrorLine });
        }

        return true;
    }
}

public sealed class EmptyNameSpace : ColumnNameSpace
{
    public EmptyNameSpace(ColumnLookupSession session)
        : base(session)
    {
    }

    public override int ColumnCount() => 0;

    public override void StartColumns()
    {
    }

    public override ValueReference? NextColumn() => null;

    protected internal override ColumnLookupStatus LookupLocalImplementation(int attribute, ColumnQualifier qualifier, string name, LookupResult result) =>
        EmptyStatus(qualifier);
}

public abstract class SelectQueryOperatorNameSpace : ColumnNameSpace
{
    private int next;

    protected SelectQueryOperatorNameSpace(ColumnLookupSession session)
        : base(session)
    {
    }

    protected abstract ValueReference PresentColumn(int index);

    public override void StartColumns() => next = 0;

    public override ValueReference? NextColumn() => PresentColumn(next++);

    protected internal override ColumnLookupStatus LookupLocalImplementation(int attribute, ColumnQualifier qualifier, string name, LookupResult result) =>
        ColumnLookupStatus.OtherQualifier;
}

public sealed class SingleColumnNameSpace : ColumnNameSpace
{
    private readonly ValueReference? column;

    public SingleColumnNameSpace(ColumnLookupSession session, ValueReference? column)
        : base(session) => this.column = column;

    public override int ColumnCount() => 1;

    public override void StartColumns()
    {
    }

    public override ValueReference? NextColumn() => null;

    protected internal override ColumnLookupStatus LookupLocalImplementation(int attribute, ColumnQualifier qualifier, string name, LookupResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (attribute != ColumnAttributes.None)
        {
            return ColumnLookupStatus.Missing;
        }

        result.Column = column;
        return ColumnLookupStatus.Found;
    }
}

public sealed class UnionNameSpace : ColumnNameSpace
{
    private readonly IReadOnlyList<ValueReference> listed;

    public UnionNameSpace(ColumnLookupSession session, ColumnHash columns, IReadOnlyList<ValueReference> listed)
        : base(session)
    {
        Columns = columns;
        this.listed = listed;
    }

    public ColumnHash Columns { get; }

    private int next;

    public override int ColumnCount() => listed.Count;

    public override void StartColumns() => next = 0;

    public override ValueReference? NextColumn()
    {
        var index = next++;
        return index < listed.Count ? listed[index] : null;
    }

    protected internal override ColumnLookupStatus LookupLocalImplementation(int attribute, ColumnQualifier qualifier, string name, LookupResult result) =>
        attribute != ColumnAttributes.None ? ColumnLookupStatus.Missing : Columns.LookupColumn(name, result, false);
}

public sealed class QuerySpecificationNameSpace : ColumnNameSpace
{
    private readonly IReadOnlyList<ValueReference> listed;

    public QuerySpecificationNameSpace(ColumnLookupSession session, ColumnHash columns, IReadOnlyList<ValueReference> listed)
        : base(session)
    {
        Columns = columns;
        this.listed = listed;
    }

    public ColumnHash Columns { get; }

    private int next;

    public override int ColumnCount() => listed.Count;

    public override void StartColumns() => next = 0;

    public override ValueReference? NextColumn()
    {
        var index = next++;
        return listed[index];
    }

    protected internal override ColumnLookupStatus LookupLocalImplementation(int attribute, ColumnQualifier qualifier, string name, LookupResult result)
    {
        if (!qualifier.IsUnqualified)
        {
            return ColumnLookupStatus.OtherQualifier;
        }

        return attribute != ColumnAttributes.None ? ColumnLookupStatus.Missing : Columns.LookupColumn(name, result, false);
    }
}

public sealed class RecursiveNameSpace : ColumnNameSpace
{
    private readonly IReadOnlyList<ValueReference> listed;

    public RecursiveNameSpace(ColumnLookupSession session, ColumnHash columns, IReadOnlyList<ValueReference> listed)
        : base(session)
    {
        Columns = columns;
        this.listed = listed;
    }

    public ColumnHash Columns { get; }

    private int next;

    public override int ColumnCount() => listed.Count;

    public override void StartColumns() => next = 0;

    public override ValueReference? NextColumn()
    {
        var index = next++;
        return index < listed.Count ? listed[index] : null;
    }

    protected internal override ColumnLookupStatus LookupLocalImplementation(int attribute, ColumnQualifier qualifier, string name, LookupResult result)
    {
        if (attribute == ColumnAttributes.None)
        {
            return Columns.LookupColumn(name, result, false);
        }

        return ColumnAttributes.IsAttributeColumn(attribute) ? LookupColumnByAttribute(attribute, name, result) : ColumnLookupStatus.Missing;
    }
}

public abstract class XmlDataSourceNameSpace : ColumnNameSpace
{
    private int next;

    protected XmlDataSourceNameSpace(ColumnLookupSession session, ColumnHash columns)
        : base(session) => Columns = columns;

    protected abstract ValueReference PresentColumn(int index);

    public override void StartColumns() => next = 0;

    public override ValueReference? NextColumn() => PresentColumn(next++);

    public ColumnHash Columns { get; }

    protected internal override ColumnLookupStatus LookupLocalImplementation(int attribute, ColumnQualifier qualifier, string name, LookupResult result)
    {
        if (!qualifier.IsUnqualified)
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

public sealed class ProjectionNameSpace : ColumnNameSpace
{
    private readonly ColumnNameSpace? inner;

    private readonly IReadOnlyList<ValueReference> listed;

    private int next;

    public ProjectionNameSpace(ColumnLookupSession session, ColumnHash columns, IReadOnlyList<ValueReference> listed, ColumnNameSpace? inner, byte closedFlag)
        : base(session)
    {
        this.listed = listed;
        Columns = columns;
        this.inner = inner;
        ClosedFlag = closedFlag;
    }

    public ColumnHash Columns { get; }

    public byte ClosedFlag { get; }

    private ColumnNameSpace Inner => inner ?? throw new InvalidOperationException("The projection has no inner name space.");

    public override int ColumnCount() => (ClosedFlag == 0 ? Inner.ColumnCount() : 0) + listed.Count;

    public override void StartColumns()
    {
        next = 0;
        if (ClosedFlag == 0)
        {
            Inner.StartColumns();
        }
    }

    public override ValueReference? NextColumn() => next < listed.Count ? listed[next++] : Inner.NextColumn();

    protected internal override ColumnLookupStatus LookupLocalImplementation(int attribute, ColumnQualifier qualifier, string name, LookupResult result)
    {
        var status = ColumnLookupStatus.Missing;
        if (qualifier.IsUnqualified && attribute == ColumnAttributes.None)
        {
            status = Columns.LookupColumn(name, result, false);
            if (status is ColumnLookupStatus.Ambiguous or ColumnLookupStatus.Found)
            {
                return status;
            }
        }

        if (ClosedFlag != 0)
        {
            return status;
        }

        return Inner.LookupLocal(attribute, qualifier, name, result);
    }
}

public sealed class RemappingNameSpace : ColumnNameSpace
{
    private readonly ColumnNameSpace inner;

    private readonly IReadOnlyDictionary<ValueReference, ValueReference> map;

    public RemappingNameSpace(ColumnLookupSession session, ColumnNameSpace inner, IReadOnlyDictionary<ValueReference, ValueReference> map)
        : base(session)
    {
        this.inner = inner;
        this.map = map;
    }

    public override int ColumnCount() => inner.ColumnCount();

    public override void StartColumns() => inner.StartColumns();

    public override ValueReference? NextColumn()
    {
        var column = inner.NextColumn();
        return column is null ? null : map[column];
    }

    protected internal override ColumnLookupStatus LookupLocalImplementation(int attribute, ColumnQualifier qualifier, string name, LookupResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var status = inner.LookupLocal(attribute, qualifier, name, result);
        switch (status)
        {
            case ColumnLookupStatus.OtherQualifier:
            case ColumnLookupStatus.Missing:
            case ColumnLookupStatus.MissingFullTextKey:
                return status;
            case ColumnLookupStatus.Ambiguous:
                return ColumnLookupStatus.Missing;
            case ColumnLookupStatus.Found:
                result.Column = map[result.RequireColumn()];
                return ColumnLookupStatus.Found;
            default:
                throw new ArgumentOutOfRangeException(nameof(result), status, "Invalid switch value");
        }
    }
}

public sealed class RestrictingNameSpace : ColumnNameSpace
{
    private readonly ColumnNameSpace inner;

    private readonly IReadOnlySet<ValueReference> hidden;

    public RestrictingNameSpace(ColumnLookupSession session, ColumnNameSpace inner, IReadOnlySet<ValueReference> hidden)
        : base(session)
    {
        this.inner = inner;
        this.hidden = hidden;
    }

    public override int ColumnCount() => inner.ColumnCount() - hidden.Count;

    public override void StartColumns() => inner.StartColumns();

    public override ValueReference? NextColumn()
    {
        while (true)
        {
            var column = inner.NextColumn();
            if (column is null || !hidden.Contains(column))
            {
                return column;
            }
        }
    }

    protected internal override ColumnLookupStatus LookupLocalImplementation(int attribute, ColumnQualifier qualifier, string name, LookupResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var status = inner.LookupLocal(attribute, qualifier, name, result);
        return status switch
        {
            ColumnLookupStatus.OtherQualifier or ColumnLookupStatus.Missing or ColumnLookupStatus.MissingFullTextKey => status,
            ColumnLookupStatus.Found => hidden.Contains(result.RequireColumn()) ? ColumnLookupStatus.Missing : ColumnLookupStatus.Found,
            _ => throw new InvalidOperationException("Invalid switch value"),
        };
    }
}

public sealed class OutputClauseNameSpace : ColumnNameSpace
{
    private readonly IReadOnlyList<ColumnNameSpace> children;

    private readonly ColumnNameSpace? source;

    public OutputClauseNameSpace(ColumnLookupSession session, IReadOnlyList<ColumnNameSpace> children, ColumnNameSpace? source)
        : base(session)
    {
        this.children = children;
        this.source = source;
    }

    private int next;

    public override int ColumnCount()
    {
        var total = 0;
        foreach (var child in children)
        {
            total += child.ColumnCount();
        }

        return total;
    }

    public override void StartColumns()
    {
        next = 0;
        foreach (var child in children)
        {
            child.StartColumns();
        }
    }

    public override ValueReference? NextColumn()
    {
        var index = next++;
        foreach (var child in children)
        {
            var count = child.ColumnCount();
            if (index < count)
            {
                return child.NextColumn();
            }

            index -= count;
        }

        return null;
    }

    protected internal override ColumnLookupStatus LookupLocalImplementation(int attribute, ColumnQualifier qualifier, string name, LookupResult result)
    {
        if (qualifier.IsUnqualified)
        {
            if (attribute != ColumnAttributes.OutputSourceColumn || source is null)
            {
                return ColumnLookupStatus.Missing;
            }

            return source.LookupLocal(ColumnAttributes.None, qualifier, name, result);
        }

        var best = ColumnLookupStatus.OtherQualifier;
        foreach (var child in children)
        {
            var status = child.LookupLocal(attribute, qualifier, name, result);
            if (status is ColumnLookupStatus.Ambiguous or ColumnLookupStatus.Found)
            {
                return status;
            }

            best = (ColumnLookupStatus)Math.Max((int)best, (int)status);
        }

        return best;
    }
}

public abstract class PseudoTableNameSpace : ColumnNameSpace
{
    private const int DisallowedReadNoticeError = 13908;

    private const byte SourceModeBit = 2;

    protected PseudoTableNameSpace(ColumnLookupSession session, ColumnHash cache)
        : base(session) => Cache = cache;

    public byte AnyQualifier { get; init; }

    public string Keyword { get; init; } = string.Empty;

    public byte ModeFlags { get; init; }

    public ColumnNameSpace? BaseNameSpace { get; init; }

    public ColumnHash? SystemColumns { get; init; }

    public ColumnHash Cache { get; }

    public int DeclaredColumnCount { get; init; }

    public IList<ValueReference> ReferencedColumns { get; } = [];

    protected abstract ValueReference AddColumnReference(LookupResult source);

    private int next;

    public override int ColumnCount() => DeclaredColumnCount;

    public override void StartColumns() => next = 0;

    public override ValueReference? NextColumn()
    {
        var index = next++;
        return index < ReferencedColumns.Count ? ReferencedColumns[index] : null;
    }

    protected internal override ColumnLookupStatus LookupLocalImplementation(int attribute, ColumnQualifier qualifier, string name, LookupResult result)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(result);
        if (AnyQualifier == 0)
        {
            if (qualifier.Kind != 0)
            {
                return ColumnLookupStatus.OtherQualifier;
            }

            var named = qualifier.Name ?? throw new InvalidOperationException("The pseudo table needs a qualifier name.");
            if (!named.IsKeyword(Keyword, Session.Keywords))
            {
                return ColumnLookupStatus.OtherQualifier;
            }
        }

        return attribute == ColumnAttributes.None ? LookupByName(qualifier, name, result) : LookupByOtherAttribute(attribute, name, result);
    }

    private ColumnLookupStatus LookupByName(ColumnQualifier qualifier, string name, LookupResult result)
    {
        var status = Cache.LookupColumn(name, result, false);
        if (status == ColumnLookupStatus.Missing)
        {
            if (BaseNameSpace is { } baseSpace)
            {
                var saved = baseSpace.StateFlags;
                baseSpace.StateFlags = (byte)(saved & ~4);
                baseSpace.LookupLocal(ColumnAttributes.None, qualifier.Unqualified(), name, result);
                baseSpace.StateFlags = (byte)((baseSpace.StateFlags & ~4) | (saved & 4));
            }

            if (result.Column is null)
            {
                return status;
            }

            var reference = AddColumnReference(result);
            Cache.Add(reference);
            status = ColumnLookupStatus.Found;
            result.Column = reference;
        }

        if (status == ColumnLookupStatus.Found)
        {
            RaiseReadNotice(name, result);
            ApplyMode(result);
            return status;
        }

        if (status == ColumnLookupStatus.Ambiguous)
        {
            ApplyMode(result);
        }

        return status;
    }

    private void RaiseReadNotice(string name, LookupResult result)
    {
        var column = result.RequireColumn();
        if (column.RequiresReadNotice && !column.WaivesReadNotice && !Session.SuppressesReadNotice)
        {
            Session.Errors.Report(new EngineError(DisallowedReadNoticeError, 16, 2, name) { Line = 0 });
        }
    }

    private void ApplyMode(LookupResult result) => result.RequireColumn().ApplySourceMode((ModeFlags & SourceModeBit) != 0 ? 1 : 2);

    private ColumnLookupStatus LookupByOtherAttribute(int attribute, string name, LookupResult result)
    {
        ColumnLookupStatus status;
        if (attribute == ColumnAttributes.SystemColumn)
        {
            status = LookupSystemColumn(SystemColumns, Session, name, result);
        }
        else if (ColumnAttributes.IsAttributeColumn(attribute))
        {
            status = LookupColumnByAttribute(attribute, name, result);
        }
        else
        {
            return ColumnLookupStatus.Missing;
        }

        if (status is ColumnLookupStatus.Found or ColumnLookupStatus.Ambiguous)
        {
            ApplyMode(result);
        }

        return status;
    }
}

public sealed class JoinNameSpace : ColumnNameSpace
{
    public const int ExtendsRightType = 6;

    public const int ExtendsLeftType = 7;

    public const int ExtendsBothType = 8;

    private readonly ColumnNameSpace left;

    private readonly ColumnNameSpace right;

    public JoinNameSpace(ColumnLookupSession session, ColumnNameSpace left, ColumnNameSpace right, int joinType)
        : base(session)
    {
        this.left = left;
        this.right = right;
        JoinType = joinType;
    }

    public int JoinType { get; }

    public ColumnNameSpace Left => left;

    public ColumnNameSpace Right => right;

    private int next;

    public override int ColumnCount()
    {
        var rightCount = right.ColumnCount();
        return left.ColumnCount() + rightCount;
    }

    public override void StartColumns()
    {
        left.StartColumns();
        next = 0;
        right.StartColumns();
    }

    public override ValueReference? NextColumn()
    {
        var fromLeft = next < left.ColumnCount();
        var column = fromLeft ? left.NextColumn() : right.NextColumn();
        var extends = fromLeft
            ? JoinType is ExtendsLeftType or ExtendsBothType
            : JoinType is ExtendsRightType or ExtendsBothType;
        if (extends)
        {
            var marked = column ?? throw new InvalidOperationException("A join listed no column to mark.");
            marked.MarkNullExtended();
        }

        next++;
        return column;
    }

    protected internal override ColumnLookupStatus LookupLocalImplementation(int attribute, ColumnQualifier qualifier, string name, LookupResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var first = left.LookupLocal(attribute, qualifier, name, result);
        var flag = false;
        if (first == ColumnLookupStatus.Found)
        {
            flag = IsUserTyped(result.RequireColumn());
        }
        else if (first == ColumnLookupStatus.Ambiguous)
        {
            flag = (result.Flags & LookupResult.AmbiguousAttributeTypeBit) != 0;
        }

        if (JoinType is ExtendsLeftType or ExtendsBothType)
        {
            MarkNullExtended(result);
        }

        var local = new LookupResult();
        var second = right.LookupLocal(attribute, qualifier, name, local);
        if (first is not (ColumnLookupStatus.Ambiguous or ColumnLookupStatus.Found))
        {
            result.CopyFrom(local);
            if (JoinType is ExtendsRightType or ExtendsBothType)
            {
                MarkNullExtended(result);
            }
        }

        var ambiguityFlag = flag;
        if (second == ColumnLookupStatus.Found)
        {
            ambiguityFlag = IsUserTyped(local.RequireColumn()) || flag;
        }
        else if (second == ColumnLookupStatus.Ambiguous)
        {
            ambiguityFlag = flag || (local.Flags & LookupResult.AmbiguousAttributeTypeBit) != 0;
        }

        if (first == ColumnLookupStatus.Ambiguous || second == ColumnLookupStatus.Ambiguous
            || (first == ColumnLookupStatus.Found && second == ColumnLookupStatus.Found))
        {
            result.Flags = (byte)((result.Flags & ~LookupResult.AmbiguousAttributeTypeBit) | (ambiguityFlag ? LookupResult.AmbiguousAttributeTypeBit : 0));
            return ColumnLookupStatus.Ambiguous;
        }

        return (ColumnLookupStatus)Math.Max((int)first, (int)second);
    }

    private static bool IsUserTyped(ValueReference column) => column.TypeByte is 0xf0 or 0xf1;

    private static void MarkNullExtended(LookupResult result)
    {
        result.Flags |= LookupResult.NullExtendedBit;
        result.Column?.MarkNullExtended();
    }
}
