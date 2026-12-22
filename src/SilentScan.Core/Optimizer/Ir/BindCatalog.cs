using SilentScan.Core.Catalog;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class BindCatalog
{
    private readonly List<XmlSchemaEntry> _xmlSchemas = [];

    public ICatalogAccess? Access { get; init; }

    public DatabaseCatalog? Scanned { get; init; }

    public static BindCatalog From(DatabaseCatalog? catalog) =>
        new() { Access = catalog is null ? null : new ScannedCatalogAccess(catalog), Scanned = catalog };

    public static bool AreUdtsEquivalent(TypeInfo source, TypeInfo target) => false;

    public static bool CollectionsEqual(TypeInfo first, TypeInfo second) => TypeInfoEquality.IsEqualCollection(first, second);

    public bool ContainsXmlSchema(XmlSchemaEntry entry) => _xmlSchemas.Contains(entry);

    public void AddXmlSchema(XmlSchemaEntry entry) => _xmlSchemas.Add(entry);
}
