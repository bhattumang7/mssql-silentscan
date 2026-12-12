using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal static class JsonIndexPathCoverage
{
    private const string Root = "$";

    public static string? QueriedPath(FunctionCall call)
    {
        if (call.FunctionName.Value.Equals("JSON_CONTAINS", StringComparison.OrdinalIgnoreCase))
        {
            if (call.Parameters is [_, _, StringLiteral containsPath, ..])
            {
                return containsPath.Value;
            }

            if (call.Parameters.Count == 2)
            {
                return "$[*]";
            }
        }

        if (call.FunctionName.Value.Equals("JSON_VALUE", StringComparison.OrdinalIgnoreCase)
            && call.Parameters is [_, StringLiteral valuePath, ..])
        {
            return valuePath.Value;
        }

        return null;
    }

    public static bool IsPredicateEligible(
        FunctionCall call,
        ScalarExpression? otherSide,
        SqlType? otherSideType,
        BooleanComparisonType? comparisonType,
        Func<ScalarExpression, SqlType?> resolveType)
    {
        var isContains = call.FunctionName.Value.Equals("JSON_CONTAINS", StringComparison.OrdinalIgnoreCase);
        if (isContains)
        {
            if (comparisonType is not BooleanComparisonType.Equals
                || otherSide is not IntegerLiteral { Value: "1" })
            {
                return false;
            }

            if (call.Parameters.Count >= 2 && call.Parameters[1] is not Literal)
            {
                var argType = resolveType(call.Parameters[1]);
                if (ExceedsJsonIndexStringParameterLimit(argType))
                {
                    return false;
                }
            }

            return true;
        }

        if (comparisonType is BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation)
        {
            return false;
        }

        if (QueriedPath(call) is { } path && path.Contains('[', StringComparison.Ordinal))
        {
            return false;
        }

        var isOtherLiteral = otherSide is Literal;
        if (call.ReturnType is { Count: > 0 })
        {
            if (!isOtherLiteral)
            {
                return false;
            }

            var returningType = resolveType(call);
            if (returningType is not null && !IsReturningTypeValidForLiteral(returningType, otherSide!, otherSideType))
            {
                return false;
            }
        }

        if (!isOtherLiteral && ExceedsJsonIndexStringParameterLimit(otherSideType))
        {
            return false;
        }

        return true;
    }

    private static bool IsReturningTypeValidForLiteral(SqlType returningType, ScalarExpression literal, SqlType? literalType)
    {
        var returningIsNumericOrBit = returningType.IsNumericFamily || returningType.Category == SqlTypeCategory.Bit;
        var literalIsNumeric = literalType?.IsNumericFamily == true;
        if (!returningIsNumericOrBit || !literalIsNumeric)
        {
            if (literalType is null || literalType.Category != returningType.Category)
            {
                return false;
            }
        }

        if (returningType.Category is SqlTypeCategory.VarChar or SqlTypeCategory.NVarChar
            && !returningType.IsMax
            && returningType.Length is { } maxLen
            && literal is StringLiteral strLit
            && strLit.Value.Length > maxLen)
        {
            return false;
        }

        return true;
    }

    private static bool ExceedsJsonIndexStringParameterLimit(SqlType? type) =>
        type is { IsStringFamily: true }
        && (type.IsMax
            || type.Category is SqlTypeCategory.Text or SqlTypeCategory.NText
            || (type.Category == SqlTypeCategory.Char ? type.Length is >= 256 : type.Length is >= 128));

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
