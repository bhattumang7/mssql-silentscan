namespace SilentScan.Core.Catalog;

public sealed record CatalogIndex(
    string? Name,
    CatalogIndexKind Kind,
    bool IsUnique,
    IReadOnlyList<string> KeyColumns,
    IReadOnlyList<string> IncludedColumns,
    bool IsFiltered = false,
    bool IsColumnstore = false,
    bool IsDisabled = false,
    bool IsClustered = false,
    string? FilterDefinition = null,
    IReadOnlyList<bool>? KeyColumnIsDescendingRaw = null,
    bool OptimizeForSequentialKey = false,
    string? PartitionSchemeName = null,
    string? PartitioningColumnName = null,
    bool IgnoreDupKey = false,
    bool IsXmlIndex = false,
    bool IsSpatialIndex = false,
    bool IsJsonIndex = false,
    bool IsVectorIndex = false,
    bool AllowRowLocks = true,
    bool AllowPageLocks = true,
    bool IsHash = false,
    int? IndexId = null,
    IReadOnlyList<string>? JsonPaths = null,
    long? PageCount = null)
{
    public IReadOnlyList<bool> KeyColumnIsDescending => KeyColumnIsDescendingRaw ?? [];
}
