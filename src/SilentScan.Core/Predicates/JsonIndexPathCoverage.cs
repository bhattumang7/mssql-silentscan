using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;

namespace SilentScan.Core.Predicates;

internal static class JsonIndexPathCoverage
{
    private const string Root = "$";

    public static string? QueriedPath(FunctionCall call) =>
        call.FunctionName.Value.Equals("JSON_CONTAINS", StringComparison.OrdinalIgnoreCase)
        && call.Parameters is [_, _, StringLiteral path, ..]
            ? path.Value
            : null;

    public static CatalogIndex? FindJsonIndex(DatabaseCatalog catalog, string tableQualifiedName, string columnName) =>
        catalog.Find(tableQualifiedName)?.Indexes.FirstOrDefault(
            i => i.IsJsonIndex && !i.IsDisabled && i.KeyColumns.Any(key => catalog.IdentifierComparer.Equals(key, columnName)));

    public static bool Covers(CatalogIndex index, string queriedPath) =>
        index.JsonPaths is not { } paths || paths.Any(path => IsPrefix(path, queriedPath));

    private static bool IsPrefix(string indexed, string queried) =>
        indexed == Root
        || queried.StartsWith(indexed, StringComparison.Ordinal)
        && (queried.Length == indexed.Length || queried[indexed.Length] is '.' or '[');
}
