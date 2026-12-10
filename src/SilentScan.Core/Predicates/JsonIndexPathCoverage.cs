using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;

namespace SilentScan.Core.Predicates;

internal static class JsonIndexPathCoverage
{
    private const string Root = "$";

    public static string? QueriedPath(FunctionCall call)
    {
        if (call.FunctionName.Value.Equals("JSON_CONTAINS", StringComparison.OrdinalIgnoreCase)
            && call.Parameters is [_, _, StringLiteral containsPath, ..])
        {
            return containsPath.Value;
        }

        if (call.FunctionName.Value.Equals("JSON_VALUE", StringComparison.OrdinalIgnoreCase)
            && call.ReturnType is { Count: > 0 }
            && call.Parameters is [_, StringLiteral valuePath, ..])
        {
            return valuePath.Value;
        }

        return null;
    }

    public static CatalogIndex? FindJsonIndex(DatabaseCatalog catalog, string tableQualifiedName, string columnName) =>
        catalog.Find(tableQualifiedName)?.Indexes.FirstOrDefault(
            i => i.IsJsonIndex && !i.IsDisabled && i.KeyColumns.Any(key => catalog.IdentifierComparer.Equals(key, columnName)));

    public static bool Covers(CatalogIndex index, string queriedPath)
    {
        var normalizedQueried = NormalizePath(queriedPath);
        if (normalizedQueried is null)
        {
            return false;
        }

        if (index.JsonPaths is not { } paths)
        {
            return true;
        }

        foreach (var path in paths)
        {
            var normalizedIndexed = NormalizePath(path);
            if (normalizedIndexed is not null && IsPrefix(normalizedIndexed, normalizedQueried))
            {
                return true;
            }
        }

        return false;
    }

    private static string? NormalizePath(string rawPath)
    {
        var trimmed = rawPath.Trim();
        if (trimmed.StartsWith("strict ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (trimmed.StartsWith("lax ", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[4..].TrimStart();
        }

        return trimmed.StartsWith('$') ? trimmed : null;
    }

    private static bool IsPrefix(string indexed, string queried) =>
        indexed == Root
        || queried.StartsWith(indexed, StringComparison.Ordinal)
        && (queried.Length == indexed.Length || queried[indexed.Length] is '.' or '[');
}
