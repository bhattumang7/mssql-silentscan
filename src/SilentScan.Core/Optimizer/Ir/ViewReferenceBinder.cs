namespace SilentScan.Core.Optimizer.Ir;

public sealed record ViewBindSession
{
    public bool ReplicatedMasterEnabled { get; init; }

    public TableUpdateFacts UpdateFacts { get; init; } = new();

    public bool ViewCachingOffByCompile { get; init; }

    public bool IsWarehouseSession { get; init; }

    public bool ViewCachingDisabled { get; init; }

    public bool FunctionCachingDisabled { get; init; }

    public bool InModuleEncryptionDeduction { get; init; }

    public byte ExecutionOptions { get; init; }

    public byte EnvironmentFlags { get; init; }

    public bool HasOuterEnvironment { get; init; }

    public uint CompileFlags { get; init; }

    public uint CompileFlags50 { get; init; }

    public ulong PlanVersion { get; init; }
}

public sealed record ViewCompileOptions(uint CachingWord, uint OptionWord, object? TemporalClause);

public sealed record BoundColumnShape(TypeInfo Type, bool NullabilityBit, bool SecondBit);

public sealed record StoredColumnShape(TypeInfo Type, int NullabilityValue, int SecondValue);

public interface IViewNode
{
    int ClassNo { get; }

    IReadOnlyList<IViewNode> Children { get; }

    int SplitCount { get; }
}

public sealed record ViewOutput(int ColumnId);

public interface IBoundViewBody
{
    IReadOnlyList<BoundColumnShape> Columns { get; }

    ViewOutput? Output(int index);

    byte SwitchFlags { get; }

    uint? HintWord { get; }

    uint TableOptionWord { get; }

    IReadOnlyList<TableBinding> Tables { get; }

    object? XmlContext { get; }

    IReadOnlyList<TableBinding> Securables { get; }
}

public sealed class ViewAnchorState
{
    public required TableBinding Table { get; init; }

    public object? TemporalClause { get; init; }

    public byte Flags { get; set; }

    public IList<ViewOutput?>? Sources { get; init; }
}

public sealed record ViewResolution(bool Succeeded, ViewTableSet? Tables, IViewNode? Body, IReadOnlyList<TableBindError> Errors);

public abstract class ViewReferenceBinder(ViewDependencyScan scan)
{
    public const int SelfReference = 4429;

    public const int FollowOnFailure = 200;

    public const int DefinitionFailed = 4413;

    public const int HintsNotAllowedOnView = 364;

    public const int IndexHintIgnoredMessage = 4430;

    private const int SnapshotCheckError = 0x3318;

    private const int IndexCheckError = 0x32e4;

    private const int UnionAllClass = 0xda;

    private const int QuerySpecClass = 0xce;

    private const int SplitClass = 0xe2;

    private const int ProjectClass = 0xcc;

    private const int SelectQueryClass = 0xf7;

    protected abstract void BuildCompileObject(TableBinding view, out uint cachingWord, out uint optionWord);

    protected abstract IBoundViewBody? BindDefinition(ViewCompileOptions options);

    protected abstract IReadOnlyList<StoredColumnShape> StoredColumns(TableBinding view);

    protected abstract bool IsViewIndexable(IBoundViewBody body, TableBinding view, bool strict, int errorId, ICollection<TableBindError> errors);

    protected abstract bool IsViewSnapshotIndexable(IBoundViewBody body, TableBinding view, bool strict, int errorId, ICollection<TableBindError> errors);

    protected abstract void FailCompile();

    protected abstract void BuildParameterMap(IBoundViewBody body);

    protected abstract bool HasUdtParameters();

    protected abstract bool UdtSchemaUnchanged();

    protected abstract void RegisterUdtParameters();

    protected abstract IViewNode CopyBody(IBoundViewBody body);

    protected abstract IEnumerable<int> ViewColumnIds(TableBinding view);

    protected abstract bool IsPartialRemap { get; }

    protected abstract ViewOutput? Remap(int columnId);

    protected abstract void MarkRemapMiss();

    protected abstract void SetSource(TableBinding view, int columnId, ViewOutput? source);

    protected abstract bool IsAccessed(TableBinding view, int columnId);

    protected abstract void PropagateAccessed(ViewOutput? source);

    protected abstract void PropagateFlags(QueryBindState query, IBoundViewBody body);

    protected abstract void MarkRemappedTable(TableBinding table);

    protected abstract bool XmlSchemaChanged(IBoundViewBody body);

    protected abstract void MergeXmlContext(QueryBindState query, IBoundViewBody body, TableBinding view);

    protected abstract TableBinding CopySecurable(TableBinding securable);

    protected abstract bool MergeUserFunctionChecks(IBoundViewBody body);

    protected abstract bool MergeBuiltinChecks(IBoundViewBody body);

    protected abstract void RemoveCachedPlan(uint databaseId, uint objectId, int reason, int mode);

    protected abstract void AddHints(QueryBindState query, uint hintWord);

    protected abstract ViewTableSet? CreateTableSet(int tableCount, uint optionWord, TableBinding view, QueryBindState query);

    protected abstract bool ScanBody(IViewNode body, TableBinding view, ViewTableSet tables, ICollection<TableBindError> errors);

    protected abstract void CountScanFailure();

    protected abstract bool IsSystemTemporal(TableBinding table);

    protected abstract void AddSecurityCheck(QueryBindState query, TableBinding securable);

    public static bool ColumnsMatch(int storedCount, IReadOnlyList<BoundColumnShape> bound, IReadOnlyList<StoredColumnShape> stored)
    {
        ArgumentNullException.ThrowIfNull(bound);
        ArgumentNullException.ThrowIfNull(stored);
        if (bound.Count < storedCount)
        {
            return false;
        }

        for (var i = 0; i < storedCount; i++)
        {
            if (!TypeInfoEquality.IsEqual(bound[i].Type, stored[i].Type, true, true, true))
            {
                return false;
            }

            if ((bound[i].NullabilityBit ? 1 : 0) != stored[i].NullabilityValue)
            {
                return false;
            }

            if (bound[i].SecondBit != (stored[i].SecondValue != 0))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsUpdatableUnion(IViewNode top)
    {
        ArgumentNullException.ThrowIfNull(top);
        if (top.ClassNo != UnionAllClass)
        {
            return false;
        }

        foreach (var child in top.Children)
        {
            if (child.ClassNo != QuerySpecClass)
            {
                return false;
            }

            var inner = child.Children[0];
            if (inner.ClassNo == SplitClass && inner.SplitCount != 0)
            {
                inner = inner.Children[0];
            }

            if (inner.ClassNo != ProjectClass)
            {
                return false;
            }
        }

        return true;
    }

    public ViewResolution Resolve(ViewAnchorState anchor, QueryBindState query, ICatalogAccess access, ViewBindSession session)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(session);
        var errors = new List<TableBindError>();
        var view = anchor.Table;
        for (var outer = view.Enclosing; outer is not null; outer = outer.Enclosing)
        {
            if ((ushort)view.DatabaseId == (ushort)outer.DatabaseId && view.ObjectId == outer.ObjectId)
            {
                errors.Add(new TableBindError(SelfReference, 16, 1));
                errors.Add(new TableBindError(FollowOnFailure, 25, 1));
                return Fail(errors);
            }
        }

        var options = CompileOptions(anchor, query, session);
        var body = BindDefinition(options);
        if (body is null)
        {
            errors.Add(new TableBindError(DefinitionFailed, 16, 2));
            return Fail(errors);
        }

        var stale = false;
        if (!(session.PlanVersion == view.ViewVersion && session.PlanVersion != 0)
            && !ColumnsMatch(unchecked((int)view.ColumnCount), body.Columns, StoredColumns(view)))
        {
            return Discard(view, errors);
        }

        CheckIndexable(body, view, query, session, errors);
        if (view.TypeCode == TableObjectKinds.InlineFunction)
        {
            BuildParameterMap(body);
            if (HasUdtParameters())
            {
                if (!UdtSchemaUnchanged())
                {
                    stale = true;
                }
                else
                {
                    RegisterUdtParameters();
                }
            }
        }

        var copy = CopyBody(body);
        MapColumns(anchor, view, body);
        anchor.Flags ^= (byte)(((body.SwitchFlags >> 3) ^ anchor.Flags) & 1);
        anchor.Flags ^= (byte)(((body.SwitchFlags >> 5) ^ anchor.Flags) & 4);
        PropagateFlags(query, body);
        var hintWord = body.HintWord ?? 0;
        foreach (var table in body.Tables)
        {
            MarkRemappedTable(table);
        }

        if (body.XmlContext is not null && XmlSchemaChanged(body))
        {
            stale = true;
        }
        else
        {
            MergeXmlContext(query, body, view);
        }

        var securables = new List<TableBinding>();
        foreach (var securable in body.Securables)
        {
            securables.Add(CopySecurable(securable));
        }

        stale |= MergeUserFunctionChecks(body);
        stale |= MergeBuiltinChecks(body);
        if (stale)
        {
            return Discard(view, errors);
        }

        AddHints(query, hintWord);
        var tables = CreateTableSet(body.Tables.Count, body.TableOptionWord, view, query)
            ?? throw new InvalidOperationException("table set was not created");
        if (!ScanBody(copy, view, tables, errors))
        {
            CountScanFailure();
            RemoveCachedPlan(view.DatabaseId, view.ObjectId, 4, 2);
            return Fail(errors);
        }

        if (anchor.TemporalClause is not null)
        {
            foreach (var table in tables.Tables)
            {
                if (IsSystemTemporal(table))
                {
                    view.TemporalInView = true;
                    break;
                }
            }
        }

        foreach (var securable in securables)
        {
            if (!scan.ScanInView(securable, view, query, access, tables, errors))
            {
                RemoveCachedPlan(view.DatabaseId, view.ObjectId, 4, 3);
                return Fail(errors);
            }

            AddSecurityCheck(query, securable);
        }

        if (view.Hints is { IndexHintWord: not 0 } hints)
        {
            if (hints.IndexHintCount > 0)
            {
                errors.Add(new TableBindError(HintsNotAllowedOnView, 16, 1));
            }

            errors.Add(new TableBindError(IndexHintIgnoredMessage, 10, 1));
        }

        if (IsUpdatableUnion(copy))
        {
            anchor.Flags |= 2;
        }

        if ((anchor.Flags & 2) != 0)
        {
            tables.Flags |= 1;
        }

        if ((tables.Flags & 2) != 0)
        {
            anchor.Flags |= 4;
        }

        anchor.Flags |= 8;
        return new ViewResolution(true, tables, copy, errors);
    }

    public ViewCompileOptions CompileOptions(ViewAnchorState anchor, QueryBindState query, ViewBindSession session)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(session);
        var view = anchor.Table;
        BuildCompileObject(view, out var caching, out var option);
        if (session.ReplicatedMasterEnabled
            && RowsetClassification.IsSystemTable(view, session.UpdateFacts)
            && view.ReplicatedSystemObject)
        {
            option |= 0x20000;
        }

        if (session.ViewCachingOffByCompile)
        {
            caching |= 0x40;
        }
        else if (unchecked(view.SchemaId - 3) > 1 && !session.IsWarehouseSession)
        {
            if ((session.ViewCachingDisabled && view.TypeCode == TableObjectKinds.View)
                || (session.FunctionCachingDisabled && view.TypeCode == TableObjectKinds.InlineFunction))
            {
                caching |= 0x40;
            }
        }

        if (session.InModuleEncryptionDeduction)
        {
            option |= 0x10;
        }

        if (anchor.TemporalClause is not null)
        {
            caching |= 0x40;
        }

        if ((session.ExecutionOptions & 2) != 0)
        {
            option |= 2;
        }

        if ((session.EnvironmentFlags & 8) != 0)
        {
            option |= 0x80;
        }

        if (view.IsLedgerView)
        {
            option |= 0x1000000;
        }

        if (!session.HasOuterEnvironment)
        {
            if (query.ClassNo == 0xfb && (session.CompileFlags50 & 2) == 0)
            {
                option |= 0x40;
            }

            if (query.ClassNo is 0xf8 or 0xfa)
            {
                option |= 0x20;
            }
        }

        return new ViewCompileOptions(caching, option, anchor.TemporalClause);
    }

    private static ViewResolution Fail(List<TableBindError> errors) => new(false, null, null, errors);

    private ViewResolution Discard(TableBinding view, List<TableBindError> errors)
    {
        RemoveCachedPlan(view.DatabaseId, view.ObjectId, 1, 5);
        return Fail(errors);
    }

    private void CheckIndexable(
        IBoundViewBody body,
        TableBinding view,
        QueryBindState query,
        ViewBindSession session,
        List<TableBindError> errors)
    {
        var first = session.CompileFlags & 0x40;
        var second = session.CompileFlags & 0x100;
        var third = session.CompileFlags & 0x80;
        var exempt = query.ClassNo == SelectQueryClass && (query.SwitchFlags & 4) != 0;
        if (first == 0 && second == 0 && third == 0)
        {
            return;
        }

        var errorId = third != 0 ? SnapshotCheckError : IndexCheckError;
        var strict = second == 0;
        var indexable = (session.CompileFlags50 & 0x1000) != 0 || (session.CompileFlags50 & 0x2000) != 0
            ? IsViewSnapshotIndexable(body, view, strict, errorId, errors)
            : IsViewIndexable(body, view, strict, errorId, errors);
        if (!indexable && !exempt)
        {
            FailCompile();
            errors.Add(new TableBindError(FollowOnFailure, 25, 1));
        }
    }

    private void MapColumns(ViewAnchorState anchor, TableBinding view, IBoundViewBody body)
    {
        var index = 0;
        foreach (var columnId in ViewColumnIds(view))
        {
            var source = body.Output(index);
            index++;
            if (source is not null)
            {
                if (IsPartialRemap)
                {
                    var mapped = Remap(source.ColumnId);
                    if (mapped is null)
                    {
                        MarkRemapMiss();
                    }
                    else
                    {
                        source = mapped;
                    }
                }
                else
                {
                    source = Remap(source.ColumnId);
                }
            }

            SetSource(view, columnId, source);
            if (IsAccessed(view, columnId))
            {
                PropagateAccessed(source);
            }

            anchor.Sources?.Add(source);
        }
    }
}
