namespace SilentScan.Core.Catalog;

public sealed record CatalogSelectiveXmlPath(
    string TableQualifiedName,
    string ColumnName,
    string IndexName,
    string Path,
    string SqlTypeText);
