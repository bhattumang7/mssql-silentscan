using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir.Operators;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Optimizer.Ir;

public sealed class BoundTableMetadataBinder(string qualifiedName, BindSession session, BindColumnSession lookup) : TableMetadataBinder
{
    private const int TableExpressionQueryClass = 0xfd;

    private const int ViewDefinitionQueryClass = 0xfe;

    private const byte EncryptedColumnSecurityBit = 8;

    private const byte ImageCode = 0x22;

    private const byte TextCode = 0x23;

    private const byte NTextCode = 0x63;

    private const byte XmlCode = 0xf1;

    private const byte JsonCode = 0xf4;

    private ScannedCatalogAccess Access =>
        (ScannedCatalogAccess)(session.Catalog.Access ?? throw new NotSupportedException("binding without catalog access"));

    protected override bool CollationEquals(string left, string right) => lookup.CurrentDatabaseNames.Equals(left, right);

    protected override bool KeywordEquals(string name, string keyword) => StringComparer.OrdinalIgnoreCase.Equals(name, keyword);

    protected override bool PartialBind(TableBinding table, QueryBindState query)
    {
        var access = Access;
        var found = access.FindObject(qualifiedName);
        CatalogObjectAttach.Attach(table, access, found, access.Catalog.CurrentDatabaseName is null, _ => throw new NotSupportedException("ledger column id"));
        return found is not null;
    }

    protected override uint CheckDeprecation(int phase, string name, bool report) => throw new NotSupportedException(nameof(CheckDeprecation));

    protected override bool MarksTableForQuery(QueryBindState query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return query.ClassNo == BoundClassCode.SelectQuery
            ? query.InnerSide
            : throw new NotSupportedException(nameof(MarksTableForQuery));
    }

    protected override bool ForcesKindNine(QueryBindState query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return query.ClassNo == BoundClassCode.SelectQuery ? false : throw new NotSupportedException(nameof(ForcesKindNine));
    }

    protected override void LoadColumns(TableBinding table, QueryBindState query)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(query);
        if (query.ClassNo == TableExpressionQueryClass)
        {
            throw new NotSupportedException("LoadColumns for a table expression query");
        }

        var scanned = session.Catalog.Scanned?.Find(qualifiedName) ?? throw new NotSupportedException("LoadColumns without a scanned table");
        var clusteredColumnstore = scanned.Indexes.Any(index => index is { IsColumnstore: true, IsClustered: true });
        var relation = table.Found?.Relation ?? throw new NotSupportedException("LoadColumns without a relation");
        for (var ordinal = 0; ordinal < scanned.Columns.Count; ordinal++)
        {
            LoadColumn(table, query, scanned.Columns[ordinal], relation.ColumnAt(ordinal), clusteredColumnstore);
        }
    }

    private void LoadColumn(TableBinding table, QueryBindState query, CatalogColumn declared, ICatalogColumn column, bool clusteredColumnstore)
    {
        if (declared.IsComputed)
        {
            throw new NotSupportedException("LoadComputedColumns");
        }

        if (declared.IsSparse)
        {
            throw new NotSupportedException("LoadColumnsHelper: sparse column");
        }

        if (declared.EncryptionType != Catalog.ColumnEncryptionType.None)
        {
            query.SecurityFlags |= EncryptedColumnSecurityBit;
            throw new NotSupportedException("LoadColumnsHelper: encrypted column type");
        }

        var type = column.Type();
        if (clusteredColumnstore && (type.Length == TypeInfo.UnlimitedLength || type.Xvt is ImageCode or TextCode or NTextCode or XmlCode or JsonCode))
        {
            throw new NotSupportedException("LoadColumnsHelper: large column under a clustered columnstore index");
        }

        lookup.BaseColumn(table, column.Ordinal);
    }

    protected override void LoadViewColumns(TableBinding table, QueryBindState query) =>
        throw new NotSupportedException("LoadViewColumns: stored view column descriptors");

    protected override void RegisterTable(QueryBindState query, TableBinding table)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(table);
        if (table.TypeCode == TableObjectKinds.Synonym)
        {
            return;
        }

        if (query.ClassNo is not (TableExpressionQueryClass or ViewDefinitionQueryClass))
        {
            table.FirstRegisteredSameObject ??= query.RegisteredTables.FirstOrDefault(other =>
                (ushort)other.DatabaseId == (ushort)table.DatabaseId && other.ObjectId == table.ObjectId);
        }

        if (table.TypeCode != TableObjectKinds.InternalTable)
        {
            if (table.IsBoundViaSynonym)
            {
                throw new NotSupportedException("RegisterSynonym");
            }

            query.RegisteredTables.Add(table);
        }

        table.QueryOrdinal = query.NextTableOrdinal++;
    }

    protected override bool HasClusteredColumnstoreIndex(TableBinding table) => throw new NotSupportedException(nameof(HasClusteredColumnstoreIndex));

    protected override void BindTriggerDeltaTable(TableBinding table, QueryBindState query) => throw new NotSupportedException(nameof(BindTriggerDeltaTable));

    protected override int BulkInsertSlot(QueryBindState query) => throw new NotSupportedException(nameof(BulkInsertSlot));

    protected override bool IsOptimizedBulkInsert(QueryBindState query) => throw new NotSupportedException(nameof(IsOptimizedBulkInsert));

    protected override void SetBulkInsertTarget(QueryBindState query, TableBinding table) => throw new NotSupportedException(nameof(SetBulkInsertTarget));

    protected override ICatalogObject? FindCurrentTable(ICatalogAccess access, uint databaseId, uint tableId) => throw new NotSupportedException(nameof(FindCurrentTable));

    protected override void LoadInsertExecColumns(TableBinding table, QueryBindState query) => throw new NotSupportedException(nameof(LoadInsertExecColumns));

    protected override void LoadBulkInsertColumns(TableBinding table, QueryBindState query) => throw new NotSupportedException(nameof(LoadBulkInsertColumns));

    protected override void LoadRemoteColumns(TableBinding table, QueryBindState query) => throw new NotSupportedException(nameof(LoadRemoteColumns));

    protected override void VerifyRemoteHints(TableBinding table) => throw new NotSupportedException(nameof(VerifyRemoteHints));

    protected override void LoadVirtualColumns(TableBinding table) => throw new NotSupportedException(nameof(LoadVirtualColumns));
}

public sealed class BoundViewBody(BoundExpression tree, IReadOnlyList<BoundOutputColumn> outputs) : IBoundViewBody
{
    private const byte NotNullFlag = 1;

    public BoundExpression Tree { get; } = tree;

    public IReadOnlyList<BoundOutputColumn> Outputs { get; } = outputs;

    public IReadOnlyList<BoundColumnShape> Columns { get; } =
        [.. outputs.Select(output => new BoundColumnShape(output.Type, (output.Type.Flags & NotNullFlag) != 0, false))];

    public ViewOutput? Output(int index) => throw new NotSupportedException("view body output map");

    public byte SwitchFlags => throw new NotSupportedException("view body switch flags");

    public uint? HintWord => throw new NotSupportedException("view body hints");

    public uint TableOptionWord => throw new NotSupportedException("view body table options");

    public IReadOnlyList<TableBinding> Tables => throw new NotSupportedException("view body tables");

    public object? XmlContext => throw new NotSupportedException("view body XML context");

    public IReadOnlyList<TableBinding> Securables => throw new NotSupportedException("view body securables");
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
    protected override bool MarksTableForQuery(QueryBindState query) => throw new NotSupportedException(nameof(MarksTableForQuery));

    protected override IEnumerable<IDependentOperator?> Dependents(TableBinding table) => throw new NotSupportedException(nameof(Dependents));

    protected override uint LedgerColumnId(TableBinding table) => throw new NotSupportedException(nameof(LedgerColumnId));

    protected override TableBinding CopyToScope(TableBinding parent, object? memoryScope) => throw new NotSupportedException(nameof(CopyToScope));
}

public sealed class BoundViewReferenceBinder(BindSession session, string qualifiedName, SelectBinder binder)
    : ViewReferenceBinder(new BoundViewDependencyScan())
{
    public BoundViewBody? Body { get; private set; }

    protected override void BuildCompileObject(TableBinding view, out uint cachingWord, out uint optionWord) => throw new NotSupportedException(nameof(BuildCompileObject));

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

        var tree = new QueryTreeBuilder(session, binder.Arena).Build(view.SelectStatement);
        Body = new BoundViewBody(tree, binder.Bind(tree));
        return Body;
    }

    protected override IReadOnlyList<StoredColumnShape> StoredColumns(TableBinding view) => throw new NotSupportedException(nameof(StoredColumns));

    protected override IViewNode CopyBody(IBoundViewBody body) => throw new NotSupportedException(nameof(CopyBody));

    protected override IEnumerable<int> ViewColumnIds(TableBinding view) => throw new NotSupportedException(nameof(ViewColumnIds));

    protected override bool IsPartialRemap => throw new NotSupportedException(nameof(IsPartialRemap));

    protected override ViewOutput? Remap(int columnId) => throw new NotSupportedException(nameof(Remap));

    protected override void SetSource(TableBinding view, int columnId, ViewOutput? source) => throw new NotSupportedException(nameof(SetSource));

    protected override bool IsAccessed(TableBinding view, int columnId) => throw new NotSupportedException(nameof(IsAccessed));

    protected override void PropagateFlags(QueryBindState query, IBoundViewBody body) => throw new NotSupportedException(nameof(PropagateFlags));

    protected override void MergeXmlContext(QueryBindState query, IBoundViewBody body, TableBinding view) => throw new NotSupportedException(nameof(MergeXmlContext));

    protected override bool MergeUserFunctionChecks(IBoundViewBody body) => throw new NotSupportedException(nameof(MergeUserFunctionChecks));

    protected override bool MergeBuiltinChecks(IBoundViewBody body) => throw new NotSupportedException(nameof(MergeBuiltinChecks));

    protected override void AddHints(QueryBindState query, uint hintWord) => throw new NotSupportedException(nameof(AddHints));

    protected override ViewTableSet? CreateTableSet(int tableCount, uint optionWord, TableBinding view, QueryBindState query) => throw new NotSupportedException(nameof(CreateTableSet));

    protected override bool ScanBody(IViewNode body, TableBinding view, ViewTableSet tables, IEngineErrorSink errors) => throw new NotSupportedException(nameof(ScanBody));

    protected override bool IsViewIndexable(IBoundViewBody body, TableBinding view, bool strict, int errorId, IEngineErrorSink errors) => throw new NotSupportedException(nameof(IsViewIndexable));

    protected override bool IsViewSnapshotIndexable(IBoundViewBody body, TableBinding view, bool strict, int errorId, IEngineErrorSink errors) => throw new NotSupportedException(nameof(IsViewSnapshotIndexable));

    protected override void FailCompile() => throw new NotSupportedException(nameof(FailCompile));

    protected override void BuildParameterMap(IBoundViewBody body) => throw new NotSupportedException(nameof(BuildParameterMap));

    protected override bool HasUdtParameters() => throw new NotSupportedException(nameof(HasUdtParameters));

    protected override bool UdtSchemaUnchanged() => throw new NotSupportedException(nameof(UdtSchemaUnchanged));

    protected override void RegisterUdtParameters() => throw new NotSupportedException(nameof(RegisterUdtParameters));

    protected override void MarkRemapMiss() => throw new NotSupportedException(nameof(MarkRemapMiss));

    protected override void PropagateAccessed(ViewOutput? source) => throw new NotSupportedException(nameof(PropagateAccessed));

    protected override void MarkRemappedTable(TableBinding table) => throw new NotSupportedException(nameof(MarkRemappedTable));

    protected override bool XmlSchemaChanged(IBoundViewBody body) => throw new NotSupportedException(nameof(XmlSchemaChanged));

    protected override TableBinding CopySecurable(TableBinding securable) => throw new NotSupportedException(nameof(CopySecurable));

    protected override void RemoveCachedPlan(uint databaseId, uint objectId, int reason, int mode) => throw new NotSupportedException(nameof(RemoveCachedPlan));

    protected override void CountScanFailure() => throw new NotSupportedException(nameof(CountScanFailure));

    protected override bool IsSystemTemporal(TableBinding table) => throw new NotSupportedException(nameof(IsSystemTemporal));

    protected override void AddSecurityCheck(QueryBindState query, TableBinding securable) => throw new NotSupportedException(nameof(AddSecurityCheck));
}
