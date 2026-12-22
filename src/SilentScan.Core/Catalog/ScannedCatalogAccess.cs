using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Catalog;

public sealed class ScannedCatalogAccess : ICatalogAccess
{
    public const uint TempDatabaseId = 2;

    public const uint CurrentDatabaseId = 5;

    private const byte DisabledTriggerFlag = 2;

    private const byte NotForReplicationTriggerFlag = 4;

    private readonly ScannedDatabase current;

    private readonly ScannedDatabase temporary;

    public ScannedCatalogAccess(DatabaseCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        Catalog = catalog;
        current = new ScannedDatabase(catalog, CurrentDatabaseId, () => catalog.CurrentDatabaseName);
        temporary = new ScannedDatabase(catalog, TempDatabaseId, () => "tempdb");
    }

    public DatabaseCatalog Catalog { get; }

    public object? Snapshot => Catalog;

    public IMetadataObject? Find(int id) => (uint)id switch
    {
        CurrentDatabaseId => current,
        TempDatabaseId => temporary,
        _ => null,
    };

    public ICatalogDatabase Database(uint databaseId) =>
        Find(unchecked((int)databaseId)) as ICatalogDatabase
        ?? throw new NotSupportedException($"The scanned catalog holds no database with id {databaseId}.");

    public ICatalogObject? FindObject(string qualifiedName)
    {
        ArgumentNullException.ThrowIfNull(qualifiedName);
        var (schema, name) = Split(qualifiedName);
        var database = name.StartsWith('#') || name.StartsWith('@') ? temporary : current;
        if (Catalog.TryGetSynonymTarget(qualifiedName, out _))
        {
            return database.Add(qualifiedName, schema, name, TableObjectKinds.Synonym, null);
        }

        if (Catalog.TryGetTableValuedFunctionKind(qualifiedName, out var kind))
        {
            var typeCode = kind switch
            {
                TableValuedFunctionKind.Inline => TableObjectKinds.InlineFunction,
                TableValuedFunctionKind.MultiStatement => TableObjectKinds.MultiStatementFunction,
                _ => TableObjectKinds.ClrFunction,
            };
            var returned = Catalog.Find(qualifiedName);
            return database.Add(qualifiedName, schema, name, typeCode, returned is null ? null : new ScannedRelation(Catalog, returned));
        }

        if (Catalog.Find(qualifiedName) is { } table)
        {
            var typeCode = CatalogTableTraits.For(Catalog, table).TypeCode;
            return database.Add(qualifiedName, schema, name, typeCode, new ScannedRelation(Catalog, table) { InsteadOfInsertTriggerFlags = InsertTriggerFlags(table.QualifiedName) });
        }

        if (Catalog.TryGetViewStoredColumns(qualifiedName, out var stored))
        {
            return database.Add(qualifiedName, schema, name, TableObjectKinds.View, new ScannedRelation(Catalog, stored) { InsteadOfInsertTriggerFlags = InsertTriggerFlags(qualifiedName) });
        }

        if (Catalog.TryGetViewCompiledColumns(qualifiedName, out var columns))
        {
            return database.Add(qualifiedName, schema, name, TableObjectKinds.View, new ScannedRelation(Catalog, columns) { InsteadOfInsertTriggerFlags = InsertTriggerFlags(qualifiedName) });
        }

        return Catalog.TryGetViewDefinitionText(qualifiedName, out _)
            ? database.Add(qualifiedName, schema, name, TableObjectKinds.View, null)
            : null;
    }

    private byte? InsertTriggerFlags(string qualifiedName)
    {
        var found = Catalog.TriggerEvents.FirstOrDefault(trigger => trigger.IsInsteadOf
            && trigger.EventTypeDescription.Equals("INSERT", StringComparison.OrdinalIgnoreCase)
            && Catalog.IdentifierComparer.Equals(trigger.TableQualifiedName, qualifiedName));
        if (found is null)
        {
            return null;
        }

        var disabled = found.IsDisabled ? DisabledTriggerFlag : 0;
        var notForReplication = found.IsNotForReplication ? NotForReplicationTriggerFlag : 0;
        return (byte)(disabled | notForReplication);
    }

    private static (string? Schema, string Name) Split(string qualifiedName)
    {
        var dot = qualifiedName.LastIndexOf('.');
        if (dot < 0)
        {
            return (null, qualifiedName);
        }

        var schema = qualifiedName[..dot];
        var earlier = schema.LastIndexOf('.');
        return (earlier < 0 ? schema : schema[(earlier + 1)..], qualifiedName[(dot + 1)..]);
    }
}
