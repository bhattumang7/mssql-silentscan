namespace SilentScan.Core.Catalog;

public sealed record CatalogQueryStoreHint(
    string? ObjectQualifiedName,
    string StatementText,
    string HintText);
