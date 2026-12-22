using SilentScan.Core.Catalog;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class BoundTableMetadataBinder(string qualifiedName, BindSession session, BindColumnSession lookup) : TableMetadataBinder
{
    private const int TableExpressionQueryClass = 0xfd;

    private const int ViewDefinitionQueryClass = 0xfe;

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
