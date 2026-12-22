namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct RelationAttributes(byte Byte23, byte Byte28);

public readonly record struct IndexDescriptor(byte Byte1, byte Byte4, uint DwordC);

public interface ICatalogIndex
{
    int IndexId { get; }

    IndexDescriptor Describe();
}

public interface ICatalogColumn
{
    string Name { get; }

    TypeInfo Type();

    int Ordinal { get; }

    bool IsComputed { get; }

    byte Flags53 { get; }

    byte Flags55 { get; }

    ushort ExpansionCode { get; }
}

public interface IViewDefinitionExpression
{
    byte PropertyByte0 { get; }
}

public interface ICatalogRelation
{
    RelationAttributes Attributes { get; }

    uint ColumnCount { get; }

    bool IsMassivelyParallel { get; }

    uint HistoryTableId { get; }

    uint LedgerCurrentTableId { get; }

    uint GeneratedEndColumnId { get; }

    uint GeneratedStartColumnId { get; }

    uint InternalTableKind { get; }

    bool IsSnapshotView => false;

    bool IsRefreshedSnapshotView => false;

    byte? InsteadOfInsertTriggerFlags { get; }

    ICatalogIndex? NextIndex(ICatalogIndex? previous);

    bool IsTemporalCurrentTable { get; }

    int IndexOfName(string name);

    ICatalogColumn ColumnAt(int index);

    ICatalogColumn? FindColumn(int columnId);

    int RowVersionColumnId { get; }

    ICatalogColumn? IdentityColumn { get; }

    int RowGuidColumnId { get; }

    int FullTextKeyColumnId { get; }
}

public interface ICatalogObject : IMetadataObject
{
    uint DatabaseId { get; }

    uint ObjectId { get; }

    long OnlineVersion { get; }

    ObjectAttributeBlock Header { get; }

    uint SchemaId { get; }

    ICatalogObject? Parent { get; }

    int PrincipalId { get; }

    string? Name { get; }

    ICatalogRelation? Relation { get; }

    IViewDefinitionExpression ViewExpression { get; }

    bool IsNativelyCompiledModule => throw new NotSupportedException("native compilation of the function");

    uint SchemaOwnerId(uint schemaId);
}

public interface ICatalogDatabase : IMetadataObject
{
    string? Name { get; }

    string? SchemaName(uint schemaId);
}

public interface ICatalogAccess : IMetadataAccess
{
    object? Snapshot { get; }

    ICatalogDatabase Database(uint databaseId);
}

public static class CatalogObjectAttach
{
    private const uint XmlIndexKind = 0xca;

    private const uint SelectiveXmlIndexKind = 0xec;

    private const uint JsonIndexKind = 0xeb;

    private const uint ExtendedIndexKind = 0xcf;

    private const uint SystemSchema = 4;

    private const ushort ScalarFunction = 0x4e46;

    public static void Attach(
        TableBinding table,
        ICatalogAccess access,
        ICatalogObject? found,
        bool skipDatabaseLookup,
        Func<TableBinding, uint> ledgerColumnId)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(ledgerColumnId);
        table.Found = found;
        table.Access = access;
        table.Database = null;
        table.AccessSnapshot = null;
        if (found is null)
        {
            Clear(table);
            return;
        }

        table.Version = ReadVersion(access, found);
        table.OnlineVersion = found.OnlineVersion;
        table.DatabaseId = found.DatabaseId;
        table.ObjectId = found.ObjectId;
        var header = found.Header;
        table.TypeCode = unchecked((ushort)header.TypeCode);
        table.CatalogFlags = header.Flags;
        table.SchemaId = found.SchemaId;
        table.OwnerId = unchecked((uint)OwnerId(found));
        table.CatalogDatabaseId = found.DatabaseId;
        if (!skipDatabaseLookup)
        {
            table.AccessSnapshot = access.Snapshot;
            table.Database = access.Database(table.DatabaseId);
            FillFullName(table, access, found);
        }

        var relation = found.Relation;
        if (relation is not null)
        {
            ReadRelation(table, relation, ledgerColumnId);
        }

        table.XmlIndexInternal = relation is not null && relation.InternalTableKind == XmlIndexKind;
        table.SelectiveXmlIndexInternal = relation is not null && relation.InternalTableKind == SelectiveXmlIndexKind;
        table.JsonIndexInternal = relation is not null && relation.InternalTableKind == JsonIndexKind;
        table.ExtendedIndexInternal = relation is not null && relation.InternalTableKind == ExtendedIndexKind;
        if (table.TypeCode == TableObjectKinds.View && (table.CatalogFlags & 1) == 0)
        {
            var view = relation ?? throw new InvalidOperationException("view has no relation");
            table.IndexedViewFlag = HasIndexedViewShape(view, found.ViewExpression);
            table.SecondViewFlag = false;
        }

        if (!table.HasPeriodBlock && ((table.AttributeByte28 & 2) != 0 || (table.AttributeByte28 & 4) != 0))
        {
            table.HasPeriodBlock = true;
        }
    }

    public static ObjectVersionReference ReadVersion(ICatalogAccess access, ICatalogObject found)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(found);
        var database = access.Database(found.DatabaseId);
        return new ObjectVersionReference(found.VersionStamp, unchecked((int)found.DatabaseId), unchecked((int)found.ObjectId), database.VersionStamp);
    }

    public static int OwnerId(ICatalogObject found)
    {
        ArgumentNullException.ThrowIfNull(found);
        var target = found.Parent ?? found;
        if (target.PrincipalId != -1)
        {
            return target.PrincipalId;
        }

        var schema = target.SchemaId;
        if (schema > SystemSchema)
        {
            return unchecked((int)target.SchemaOwnerId(schema));
        }

        return schema != 0 ? (int)schema : -1;
    }

    public static bool HasIndexedViewShape(ICatalogRelation relation, IViewDefinitionExpression expression)
    {
        ArgumentNullException.ThrowIfNull(relation);
        ArgumentNullException.ThrowIfNull(expression);
        var index = relation.NextIndex(null);
        if (index is null)
        {
            return false;
        }

        var expressionByte = expression.PropertyByte0;
        var descriptor = index.Describe();
        if ((expressionByte & 4) == 0 && (relation.Attributes.Byte28 & 0x20) == 0)
        {
            return false;
        }

        if (index.IndexId == 1)
        {
            return descriptor.DwordC == 0 && (descriptor.Byte1 & 0x10) == 0;
        }

        if ((descriptor.Byte4 & 4) != 0)
        {
            return false;
        }

        while (true)
        {
            if ((descriptor.Byte1 & 0x10) == 0)
            {
                return true;
            }

            index = relation.NextIndex(index);
            if (index is null)
            {
                return false;
            }

            descriptor = index.Describe();
        }
    }

    public static void FillFullName(TableBinding table, ICatalogAccess access, ICatalogObject found)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(found);
        var database = table.Database ?? throw new InvalidOperationException("database object missing");
        var databaseName = database.Name;
        if (table.SchemaId == SystemSchema
            && (table.TypeCode == TableObjectKinds.MultiStatementFunction || table.TypeCode == ScalarFunction)
            && table.ModuleDatabaseId != 0)
        {
            databaseName = access.Database(table.ModuleDatabaseId).Name;
        }

        if (string.IsNullOrEmpty(databaseName))
        {
            return;
        }

        var schemaName = database.SchemaName(found.SchemaId);
        if (string.IsNullOrEmpty(schemaName))
        {
            return;
        }

        var objectName = found.Name;
        if (string.IsNullOrEmpty(objectName))
        {
            return;
        }

        table.FullName = $"{databaseName}.{schemaName}.{objectName}";
        table.HasFullNameNode = true;
    }

    private static void Clear(TableBinding table)
    {
        table.DatabaseId = 0;
        table.ObjectId = 0;
        table.OnlineVersion = -1;
        table.Version = new ObjectVersionReference(-1, 0, 0, -1);
        table.TypeCode = 0;
        table.CatalogFlags = 0;
        table.AttributeByte23 = 0;
        table.AttributeByte28 = 0;
        table.ColumnCount = 0;
        table.SchemaId = 0;
        table.OwnerId = 0;
        table.FullName = null;
        table.HasFullNameNode = false;
        table.ObjectDerivedFlag = false;
        table.IndexedViewFlag = false;
        table.SecondViewFlag = false;
        table.XmlIndexInternal = false;
        table.SelectiveXmlIndexInternal = false;
        table.JsonIndexInternal = false;
        table.ExtendedIndexInternal = false;
        table.NoViewExpansion = false;
        table.CatalogDatabaseId = 0;
    }

    private static void ReadRelation(TableBinding table, ICatalogRelation relation, Func<TableBinding, uint> ledgerColumnId)
    {
        var attributes = relation.Attributes;
        table.AttributeByte23 = attributes.Byte23;
        table.AttributeByte28 = attributes.Byte28;
        table.ColumnCount = relation.ColumnCount;
        table.MassivelyParallel = relation.IsMassivelyParallel;
        if ((attributes.Byte28 & 8) != 0)
        {
            table.HistoryTableId = relation.HistoryTableId;
        }
        else if ((attributes.Byte28 & 0x10) == 0)
        {
            table.LedgerCurrentTableId = relation.LedgerCurrentTableId;
            if (table.LedgerCurrentTableId != 0 && table.TypeCode == TableObjectKinds.UserTable)
            {
                table.LedgerColumnId = ledgerColumnId(table);
            }
        }

        table.GeneratedStartColumnId = relation.GeneratedStartColumnId;
        table.GeneratedEndColumnId = relation.GeneratedEndColumnId;
    }
}
