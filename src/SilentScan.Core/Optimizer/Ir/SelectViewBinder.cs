using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir.Operators;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Optimizer.Ir;

public sealed class BoundViewBody(
    BoundExpression tree, IReadOnlyList<BoundOutputColumn> outputs, IReadOnlyList<(bool Identity, bool Filestream)> flags, QueryBindState state)
    : IBoundViewBody
{
    public BoundExpression Tree { get; } = tree;

    public IReadOnlyList<BoundOutputColumn> Outputs { get; } = outputs;

    public IReadOnlyList<BoundColumnShape> Columns { get; } =
        [.. outputs.Select((output, index) => new BoundColumnShape(output.Type, flags[index].Identity, flags[index].Filestream))];

    public QueryBindState State { get; } = state;

    public ViewOutput? Output(int index) => index < Outputs.Count ? new ViewOutput(index) : null;

    public byte SwitchFlags => State.SwitchFlags;

    public uint? HintWord => null;

    public uint TableOptionWord => 0;

    public IReadOnlyList<TableBinding> Tables => [.. State.RegisteredTables];

    public object? XmlContext => null;

    public IReadOnlyList<TableBinding> Securables => [];
}

public sealed class BoundViewNode(BoundExpression tree) : IViewNode
{
    public BoundExpression Tree { get; } = tree;

    public int ClassNo => Tree.Operator.ClassNo;

    public IReadOnlyList<IViewNode> Children => [.. Tree.Children.OfType<BoundExpression>().Select(child => new BoundViewNode(child))];

    public int SplitCount => 0;
}

public sealed class BoundViewDependencyScan : ViewDependencyScan
{
    protected override bool MarksTableForQuery(QueryBindState query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return query.InnerSide;
    }

    protected override IEnumerable<IDependentOperator?> Dependents(TableBinding table)
    {
        ArgumentNullException.ThrowIfNull(table);
        foreach (var expression in table.ComputedExpressions)
        {
            CheckScanned(expression);
        }

        return [];
    }

    private static void CheckScanned(BoundExpression expression)
    {
        if (expression.Operator is not (IdentifierOperator or BoundConstant))
        {
            throw new NotSupportedException($"view scan of a computed column expression with {expression.Operator.GetType().Name}");
        }

        foreach (var child in expression.Children.OfType<BoundExpression>())
        {
            CheckScanned(child);
        }
    }

    protected override uint LedgerColumnId(TableBinding table) => throw new NotSupportedException(nameof(LedgerColumnId));

    protected override TableBinding CopyToScope(TableBinding parent, object? memoryScope) => throw new NotSupportedException(nameof(CopyToScope));
}

public sealed class BoundViewReferenceBinder : ViewReferenceBinder
{
    private const byte UpdatableBit = 2;

    private const byte PropagatedSecurityBit = 4;

    private const byte PropagatedUsageBits = 3;

    private readonly BindSession session;

    private readonly string qualifiedName;

    private readonly SelectBinder binder;

    private readonly QueryBindState outer;

    private readonly BindColumnSession lookup;

    private readonly ViewDependencyScan dependencies;

    private BoundViewBody? body;

    public BoundViewReferenceBinder(BindSession session, string qualifiedName, SelectBinder binder, QueryBindState outer, BindColumnSession lookup)
        : this(session, qualifiedName, binder, outer, lookup, new BoundViewDependencyScan())
    {
    }

    private BoundViewReferenceBinder(BindSession session, string qualifiedName, SelectBinder binder, QueryBindState outer, BindColumnSession lookup, ViewDependencyScan dependencies)
        : base(dependencies)
    {
        this.session = session;
        this.qualifiedName = qualifiedName;
        this.binder = binder;
        this.outer = outer;
        this.lookup = lookup;
        this.dependencies = dependencies;
    }

    protected override void BuildCompileObject(TableBinding view, out uint cachingWord, out uint optionWord)
    {
        cachingWord = 0;
        optionWord = 0;
    }

    protected override IBoundViewBody? BindDefinition(ViewCompileOptions options)
    {
        var catalog = session.Catalog.Scanned ?? throw new NotSupportedException("view definition without a scanned catalog");
        if (!catalog.TryGetViewDefinitionText(qualifiedName, out var text))
        {
            throw new NotSupportedException($"definition of view {qualifiedName}");
        }

        var parsed = SqlScriptParser.ParseText(qualifiedName, text);
        var view = parsed.Errors.Count == 0
            ? (parsed.Fragment as TSqlScript)?.Batches.SelectMany(batch => batch.Statements).OfType<ViewStatementBody>().SingleOrDefault()
            : null;
        if (view is null)
        {
            throw new NotSupportedException($"definition of view {qualifiedName}");
        }

        var tree = new QueryTreeBuilder(session, binder.Arena) { InViewOrFunctionDefinition = true }.Build(view.SelectStatement);
        try
        {
            var outputs = binder.Bind(tree);
            var flags = binder.OutputColumnFlags(((RelationalOperator)tree.Operator).NameSpace!);
            body = new BoundViewBody(tree, outputs, flags, binder.QueryState);
        }
        catch (EngineErrorException)
        {
            return null;
        }

        return body;
    }

    protected override IReadOnlyList<StoredColumnShape> StoredColumns(TableBinding view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var relation = view.Found?.Relation ?? throw new NotSupportedException("stored columns without a relation");
        var declared = lookup.Declared[view];
        return [.. Enumerable.Range(0, (int)view.ColumnCount)
            .Select(index => new StoredColumnShape(relation.ColumnAt(index).Type(), declared[index].IsIdentity ? 1 : 0, declared[index].IsFilestream ? 1 : 0))];
    }

    protected override IViewNode CopyBody(IBoundViewBody body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return new BoundViewNode(((BoundViewBody)body).Tree.Children[0]!);
    }

    protected override IEnumerable<int> ViewColumnIds(TableBinding view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return Enumerable.Range(0, (int)view.ColumnCount);
    }

    protected override bool IsPartialRemap => false;

    protected override ViewOutput? Remap(int columnId) => new(columnId);

    protected override void SetSource(TableBinding view, int columnId, ViewOutput? source)
    {
        ArgumentNullException.ThrowIfNull(view);
    }

    protected override bool IsAccessed(TableBinding view, int columnId) => false;

    protected override void PropagateFlags(QueryBindState query, IBoundViewBody body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var inner = ((BoundViewBody)body).State;
        ArgumentNullException.ThrowIfNull(query);
        if ((inner.ReferenceFlags | inner.SelectFlags) != 0)
        {
            throw new NotSupportedException("reference and select flags of a view query");
        }

        query.SecurityFlags |= (byte)(inner.SecurityFlags & PropagatedSecurityBit);
        query.UsageFlags |= (byte)(inner.UsageFlags & PropagatedUsageBits);
    }

    protected override void MergeXmlContext(QueryBindState query, IBoundViewBody body, TableBinding view)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (body.XmlContext is not null)
        {
            throw new NotSupportedException(nameof(MergeXmlContext));
        }
    }

    protected override bool MergeUserFunctionChecks(IBoundViewBody body) => false;

    protected override bool MergeBuiltinChecks(IBoundViewBody body) => false;

    protected override void AddHints(QueryBindState query, uint hintWord)
    {
        if (hintWord != 0)
        {
            throw new NotSupportedException(nameof(AddHints));
        }
    }

    protected override ViewTableSet? CreateTableSet(int tableCount, uint optionWord, TableBinding view, QueryBindState query) => new();

    protected override bool ScanBody(IViewNode body, TableBinding view, ViewTableSet tables, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(tables);
        var access = session.Catalog.Access ?? throw new NotSupportedException("binding without catalog access");
        return Scan(((BoundViewNode)body).Tree);

        bool Scan(BoundExpression node)
        {
            switch (node.Operator)
            {
                case GetOperator get:
                    var table = get.Table ?? throw new NotSupportedException("view scan of an unbound table");
                    if (table.RemappedIntoCaller)
                    {
                        tables.Tables.Add(table);
                    }

                    return dependencies.ScanInView(table, view, outer, access, tables, errors) && Children(node);
                case ViewAnchorOperator anchor:
                    return Children(node) && dependencies.ScanInView(anchor.Table, view, outer, access, tables, errors) && Nested(anchor);
                case JoinOperator join:
                    return Side(node, 0, join.JoinType is BoundJoinType.RightOuter or BoundJoinType.FullOuter)
                        && Side(node, 1, join.JoinType is BoundJoinType.LeftOuter or BoundJoinType.FullOuter)
                        && (node.Children.Length <= 2 || Scan(node.Children[2]!));
                default:
                    return Children(node);
            }
        }

        bool Children(BoundExpression node) => node.Children.OfType<BoundExpression>().All(Scan);

        bool Side(BoundExpression node, int index, bool inner)
        {
            var saved = outer.InnerSide;
            outer.InnerSide = saved || inner;
            var scanned = Scan(node.Children[index]!);
            outer.InnerSide = saved;
            return scanned;
        }

        bool Nested(ViewAnchorOperator anchor)
        {
            ViewTableSet? nested = null;
            if (anchor.Table.RemappedIntoCaller)
            {
                var again = anchor.Resolve();
                if (!again.Succeeded)
                {
                    return false;
                }

                nested = again.Tables;
            }

            if ((anchor.Anchor.Flags & 4) != 0 || (nested?.Flags & UpdatableBit) != 0)
            {
                tables.Flags |= UpdatableBit;
            }

            if (anchor.Table.RemappedIntoCaller && nested is not null)
            {
                foreach (var table in nested.Tables)
                {
                    tables.Tables.Add(table);
                }
            }

            return true;
        }
    }

    protected override void MarkRemappedTable(TableBinding table)
    {
        ArgumentNullException.ThrowIfNull(table);
        table.RemappedIntoCaller = true;
    }

    protected override bool IsViewIndexable(IBoundViewBody body, TableBinding view, bool strict, int errorId, IEngineErrorSink errors) => throw new NotSupportedException(nameof(IsViewIndexable));

    protected override bool IsViewSnapshotIndexable(IBoundViewBody body, TableBinding view, bool strict, int errorId, IEngineErrorSink errors) => throw new NotSupportedException(nameof(IsViewSnapshotIndexable));

    protected override void FailCompile() => throw new NotSupportedException(nameof(FailCompile));

    protected override void BuildParameterMap(IBoundViewBody body) => throw new NotSupportedException(nameof(BuildParameterMap));

    protected override bool HasUdtParameters() => throw new NotSupportedException(nameof(HasUdtParameters));

    protected override bool UdtSchemaUnchanged() => throw new NotSupportedException(nameof(UdtSchemaUnchanged));

    protected override void RegisterUdtParameters() => throw new NotSupportedException(nameof(RegisterUdtParameters));

    protected override void MarkRemapMiss() => throw new NotSupportedException(nameof(MarkRemapMiss));

    protected override void PropagateAccessed(ViewOutput? source) => throw new NotSupportedException(nameof(PropagateAccessed));

    protected override bool XmlSchemaChanged(IBoundViewBody body) => throw new NotSupportedException(nameof(XmlSchemaChanged));

    protected override TableBinding CopySecurable(TableBinding securable) => throw new NotSupportedException(nameof(CopySecurable));

    protected override void RemoveCachedPlan(uint databaseId, uint objectId, int reason, int mode) => throw new NotSupportedException(nameof(RemoveCachedPlan));

    protected override void CountScanFailure() => throw new NotSupportedException(nameof(CountScanFailure));

    protected override bool IsSystemTemporal(TableBinding table) => throw new NotSupportedException(nameof(IsSystemTemporal));

    protected override void AddSecurityCheck(QueryBindState query, TableBinding securable) => throw new NotSupportedException(nameof(AddSecurityCheck));
}
