using SilentScan.Core.Catalog;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class BoundTableMetadataBinder(string qualifiedName, BindSession session, BindColumnSession lookup) : TableMetadataBinder, IPartialBindSource
{
    private const int TableExpressionQueryClass = 0xfd;

    private const int ViewDefinitionQueryClass = 0xfe;

    private ScannedCatalogAccess Access =>
        (ScannedCatalogAccess)(session.Catalog.Access ?? throw new NotSupportedException("binding without catalog access"));

    protected override bool CollationEquals(string left, string right) => lookup.CurrentDatabaseNames.Equals(left, right);

    protected override bool KeywordEquals(string name, string keyword) => StringComparer.OrdinalIgnoreCase.Equals(name, keyword);

    public string BoundName { get; private set; } = qualifiedName;

    ICatalogAccess IPartialBindSource.Access => Access;

    bool IPartialBindSource.SkipsDatabaseLookup => Access.Catalog.CurrentDatabaseName is null;

    bool IPartialBindSource.NativelyCompiled => session.Settings.NativelyCompiledModule;

    bool IPartialBindSource.InCreate => throw new NotSupportedException("whether the statement is in a CREATE");

    ICatalogObject? IPartialBindSource.ModuleObject => throw new NotSupportedException("the module of the execution level");

    ICatalogObject? IPartialBindSource.Find(string name) => Access.FindObject(name);

    SynonymTarget IPartialBindSource.TargetOfSynonym(string name)
    {
        var catalog = Access.Catalog;
        if (!catalog.TryGetSynonymTarget(name, out var target))
        {
            throw new NotSupportedException($"The scanned catalog has no target for synonym {name}.");
        }

        var parts = target.Split('.');
        return parts.Length > 2
            ? throw new NotSupportedException($"synonym {name} names an object in another database")
            : new SynonymTarget(target, parts[^1], parts.Length);
    }

    TableVariableMatch IPartialBindSource.FindTableVariable(string name) =>
        throw new NotSupportedException("table variable lookup");

    ICatalogObject? IPartialBindSource.FindTableVariableObject(uint databaseId, uint objectId) =>
        throw new NotSupportedException("table variable object lookup");

    void IPartialBindSource.RegisterSynonymCopy(QueryBindState query, TableBinding copy) => Register(query, copy);

    protected override bool PartialBind(TableBinding table, QueryBindState query)
    {
        var bound = TablePartialBind.Bind(table, BoundName, query, this, session, out var name);
        BoundName = name;
        return bound;
    }

    protected override uint CheckDeprecation(int phase, string name, bool report) => throw new NotSupportedException(nameof(CheckDeprecation));

    protected override bool MarksTableForQuery(QueryBindState query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return query.ClassNo switch
        {
            BoundClassCode.SelectQuery => query.InnerSide,
            BoundClassCode.DeleteQuery or BoundClassCode.UpdateQuery => false,
            _ => throw new NotSupportedException(nameof(MarksTableForQuery)),
        };
    }

    protected override bool ForcesKindNine(QueryBindState query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return query.ClassNo is BoundClassCode.SelectQuery or BoundClassCode.DeleteQuery or BoundClassCode.UpdateQuery ? false : throw new NotSupportedException(nameof(ForcesKindNine));
    }

    protected override void RegisterTable(QueryBindState query, TableBinding table) => Register(query, table);

    internal static void Register(QueryBindState query, TableBinding table)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(table);
        if (table.TypeCode == TableObjectKinds.Synonym)
        {
            table.QueryOrdinal = query.NextTableOrdinal++;
            return;
        }

        if (query.ClassNo is not (TableExpressionQueryClass or ViewDefinitionQueryClass))
        {
            table.FirstRegisteredSameObject ??= query.RegisteredTables.FirstOrDefault(other =>
                (ushort)other.DatabaseId == (ushort)table.DatabaseId && other.ObjectId == table.ObjectId);
        }

        if (table.TypeCode != TableObjectKinds.InternalTable)
        {
            query.RegisteredTables.Add(table);
            if (table.IsBoundViaSynonym)
            {
                query.RegisteredSynonyms.Add(table.Enclosing!);
            }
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
