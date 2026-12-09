namespace SilentScan.Core.Catalog;

public sealed record CatalogPlanGuide(
    string Name,
    string Scope,
    string? ScopeObjectQualifiedName,
    string StatementText,
    string? HintText);
