using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Catalog;

public sealed class ScannedObject : ICatalogObject, IViewDefinitionExpression
{
    private const uint SystemShippedStatus = 1;

    private readonly ScannedDatabase database;

    private readonly ScannedRelation? relation;

    private readonly ushort typeCode;

    internal ScannedObject(ScannedDatabase database, uint objectId, uint schemaId, string name, ushort typeCode, ScannedRelation? relation)
    {
        this.database = database;
        this.typeCode = typeCode;
        this.relation = relation;
        ObjectId = objectId;
        SchemaId = schemaId;
        Name = name;
    }

    public long VersionStamp => 0;

    public long OnlineVersion => 0;

    public uint DatabaseId => database.DatabaseId;

    public uint ObjectId { get; }

    public uint SchemaId { get; }

    public string? Name { get; }

    public ICatalogObject? Parent => null;

    public int PrincipalId => -1;

    public ObjectAttributeBlock Header => CatalogObjectAttributes.FromCatalogRow(
        new CatalogObjectRow(typeCode, 0, IsSystemShipped ? SystemShippedStatus : 0, 0),
        unchecked((ushort)DatabaseId),
        0);

    private bool IsSystemShipped => database.IsSystemShipped(database.SchemaName(SchemaId) + "." + Name);

    public ICatalogRelation? Relation =>
        relation is null && typeCode != TableObjectKinds.Synonym
            ? throw new NotSupportedException($"The scanned catalog has no columns for {Name}.")
            : relation;

    public IViewDefinitionExpression ViewExpression => this;

    public byte PropertyByte0 => throw new NotSupportedException($"The scanned catalog has no view expression properties for {Name}.");

    public IMetadataObject? FindChild(int id) => null;

    public uint SchemaOwnerId(uint schemaId) =>
        throw new NotSupportedException($"The scanned catalog has no owner for schema {database.SchemaName(schemaId)}.");
}
