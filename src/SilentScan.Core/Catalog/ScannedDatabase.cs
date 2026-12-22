using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Catalog;

public sealed class ScannedDatabase : ICatalogDatabase
{
    private const uint DboSchemaId = 1;

    private const uint FirstUserSchemaId = 5;

    private static readonly string[] FixedSchemas = [SchemaObjectNameHelper.DefaultSchema, "guest", "INFORMATION_SCHEMA", "sys"];

    private readonly Func<string?> name;

    private readonly List<string> userSchemas = [];

    private readonly Dictionary<string, ScannedObject> byName;

    private readonly List<ScannedObject> byId = [];

    private readonly StringComparer comparer;

    internal ScannedDatabase(DatabaseCatalog catalog, uint databaseId, Func<string?> name)
    {
        DatabaseId = databaseId;
        this.name = name;
        comparer = catalog.IdentifierComparer;
        IsSystemShipped = catalog.IsMsShippedObject;
        byName = new Dictionary<string, ScannedObject>(comparer);
    }

    public uint DatabaseId { get; }

    internal Func<string, bool> IsSystemShipped { get; }

    public long VersionStamp => 0;

    public string? Name => name() ?? throw new NotSupportedException("The scanned catalog has no current database name.");

    public IMetadataObject? FindChild(int id) => id > 0 && id <= byId.Count ? byId[id - 1] : null;

    public string? SchemaName(uint schemaId)
    {
        if (schemaId >= DboSchemaId && schemaId <= FixedSchemas.Length)
        {
            return FixedSchemas[schemaId - DboSchemaId];
        }

        var index = unchecked((int)(schemaId - FirstUserSchemaId));
        return index >= 0 && index < userSchemas.Count ? userSchemas[index] : null;
    }

    internal ScannedObject Add(string qualifiedName, string? schema, string objectName, ushort typeCode, ScannedRelation? relation)
    {
        if (byName.TryGetValue(qualifiedName, out var known))
        {
            return known;
        }

        var added = new ScannedObject(this, (uint)byId.Count + 1, SchemaId(schema), objectName, typeCode, relation);
        byId.Add(added);
        byName.Add(qualifiedName, added);
        return added;
    }

    private uint SchemaId(string? schema)
    {
        if (schema is null)
        {
            return DboSchemaId;
        }

        var fixedIndex = Array.FindIndex(FixedSchemas, candidate => comparer.Equals(candidate, schema));
        if (fixedIndex >= 0)
        {
            return (uint)fixedIndex + DboSchemaId;
        }

        var index = userSchemas.FindIndex(candidate => comparer.Equals(candidate, schema));
        if (index < 0)
        {
            index = userSchemas.Count;
            userSchemas.Add(schema);
        }

        return (uint)index + FirstUserSchemaId;
    }
}
