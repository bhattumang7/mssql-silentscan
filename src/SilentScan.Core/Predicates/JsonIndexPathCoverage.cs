using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal static class JsonIndexPathCoverage
{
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
        Func<ScalarExpression, SqlType?> resolveType,
        string? databaseCollation)
    {
        var isContains = call.FunctionName.Value.Equals("JSON_CONTAINS", StringComparison.OrdinalIgnoreCase);
        if (isContains)
        {
            if (comparisonType is not BooleanComparisonType.Equals
                || otherSide is not IntegerLiteral { Value: "1" })
            {
                return false;
            }

            if (call.Parameters.Count >= 2)
            {
                if (call.Parameters[1] is PrimaryExpression { Collation.Value: { } named }
                    && !named.Equals("DATABASE_DEFAULT", StringComparison.OrdinalIgnoreCase)
                    && !named.Equals(databaseCollation, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (call.Parameters[1] is not Literal)
                {
                    var argType = resolveType(call.Parameters[1]);
                    if (ExceedsJsonIndexStringParameterLimit(argType))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        if (comparisonType is BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation)
        {
            return false;
        }

        if (QueriedPath(call) is { } path && path.Contains("[*]", StringComparison.Ordinal))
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
        if ((!returningIsNumericOrBit || !literalIsNumeric)
            && (literalType is null || literalType.Category != returningType.Category))
        {
            return false;
        }

        if (returningType.Category is SqlTypeCategory.VarChar or SqlTypeCategory.NVarChar
            && !returningType.IsMax
            && returningType.Length is { } maxLen
            && literal is StringLiteral strLit)
        {
            var length = returningType.Category == SqlTypeCategory.VarChar && returningType.Collation?.IsUtf8 == true
                ? System.Text.Encoding.UTF8.GetByteCount(strLit.Value)
                : strLit.Value.Length;
            if (length > maxLen)
            {
                return false;
            }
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
        var queried = ParsePath(queriedPath);
        if (queried.Strict || queried.Outcome == PathOutcome.Ineligible)
        {
            return false;
        }

        if (queried.Outcome == PathOutcome.Unknown)
        {
            return true;
        }

        if (index.JsonPaths is not { } paths)
        {
            return true;
        }

        var anyUnderstood = false;
        foreach (var path in paths)
        {
            if (string.Equals(path, queriedPath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var indexed = ParsePath(path);
            if (indexed.Outcome is PathOutcome.Unknown or PathOutcome.Ineligible)
            {
                return true;
            }

            if (indexed.Outcome != PathOutcome.Steps)
            {
                continue;
            }

            anyUnderstood = true;
            if (indexed.Steps.Count <= queried.Steps.Count && indexed.Steps.SequenceEqual(queried.Steps.Take(indexed.Steps.Count)))
            {
                return true;
            }
        }

        return !anyUnderstood && paths.Count > 0;
    }

    private enum PathOutcome
    {
        Steps,
        Unknown,
        Ineligible,
    }

    private readonly record struct PathStep(bool IsProperty, string Name, ulong Index);

    private readonly record struct ParsedPath(PathOutcome Outcome, bool Strict, IReadOnlyList<PathStep> Steps);

    private static readonly ParsedPath UnknownPath = new(PathOutcome.Unknown, false, []);

    private static ParsedPath ParsePath(string raw)
    {
        var position = 0;
        SkipWhitespace(raw, ref position);
        var strict = false;
        if (TakeKeyword(raw, ref position, "strict"))
        {
            strict = true;
        }
        else
        {
            TakeKeyword(raw, ref position, "lax");
        }

        SkipWhitespace(raw, ref position);
        if (position >= raw.Length || raw[position] != '$')
        {
            return UnknownPath;
        }

        position++;
        var steps = new List<PathStep>();
        var ineligible = false;
        while (true)
        {
            SkipWhitespace(raw, ref position);
            if (position >= raw.Length)
            {
                return ineligible ? UnknownPath with { Outcome = PathOutcome.Ineligible } : new ParsedPath(PathOutcome.Steps, strict, steps);
            }

            if (raw[position] == '.')
            {
                position++;
                SkipWhitespace(raw, ref position);
                if (position < raw.Length && raw[position] == '*')
                {
                    ineligible = true;
                    position++;
                    continue;
                }

                if (ReadPropertyName(raw, ref position) is not { } name)
                {
                    return UnknownPath;
                }

                steps.Add(new PathStep(true, name, 0));
                continue;
            }

            if (raw[position] != '[')
            {
                return UnknownPath;
            }

            position++;
            SkipWhitespace(raw, ref position);
            if (position < raw.Length && raw[position] == '*')
            {
                position++;
                SkipWhitespace(raw, ref position);
                if (position >= raw.Length || raw[position] != ']')
                {
                    return UnknownPath;
                }

                position++;
                steps.Add(new PathStep(false, "*", 0));
                continue;
            }

            if (TakeKeyword(raw, ref position, "last"))
            {
                ineligible = true;
                if ((position = raw.IndexOf(']', position)) < 0)
                {
                    return UnknownPath;
                }

                position++;
                continue;
            }

            if (ReadNumber(raw, ref position) is not { } first)
            {
                return UnknownPath;
            }

            SkipWhitespace(raw, ref position);
            if (position < raw.Length && raw[position] == ']')
            {
                position++;
                steps.Add(new PathStep(false, string.Empty, first));
                continue;
            }

            if (position < raw.Length && raw[position] == ',')
            {
                ineligible = true;
                if ((position = raw.IndexOf(']', position)) < 0)
                {
                    return UnknownPath;
                }

                position++;
                continue;
            }

            if (!TakeKeyword(raw, ref position, "to"))
            {
                return UnknownPath;
            }

            SkipWhitespace(raw, ref position);
            if (TakeKeyword(raw, ref position, "last"))
            {
                ineligible = true;
                SkipWhitespace(raw, ref position);
                if (position >= raw.Length || raw[position] != ']')
                {
                    return UnknownPath;
                }

                position++;
                continue;
            }

            if (ReadNumber(raw, ref position) is not { } second)
            {
                return UnknownPath;
            }

            SkipWhitespace(raw, ref position);
            if (position >= raw.Length || raw[position] != ']')
            {
                return UnknownPath;
            }

            position++;
            if (first == second)
            {
                steps.Add(new PathStep(false, string.Empty, first));
            }
            else
            {
                ineligible = true;
            }
        }
    }

    private static void SkipWhitespace(string text, ref int position)
    {
        while (position < text.Length && char.IsWhiteSpace(text[position]))
        {
            position++;
        }
    }

    private static bool TakeKeyword(string text, ref int position, string keyword)
    {
        if (string.CompareOrdinal(text, position, keyword, 0, keyword.Length) != 0)
        {
            return false;
        }

        var after = position + keyword.Length;
        if (after < text.Length && (char.IsAsciiLetterOrDigit(text[after]) || text[after] == '_'))
        {
            return false;
        }

        position = after;
        return true;
    }

    private static ulong? ReadNumber(string text, ref int position)
    {
        var start = position;
        while (position < text.Length && char.IsAsciiDigit(text[position]))
        {
            position++;
        }

        return position > start && position - start <= 18 && ulong.TryParse(text.AsSpan(start, position - start), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static string? ReadPropertyName(string text, ref int position)
    {
        if (position >= text.Length)
        {
            return null;
        }

        if (text[position] == '"')
        {
            var close = text.IndexOf('"', position + 1);
            if (close < 0 || text.IndexOf('\\', position + 1, close - position - 1) >= 0)
            {
                return null;
            }

            var quoted = text.Substring(position + 1, close - position - 1);
            position = close + 1;
            return quoted;
        }

        var start = position;
        while (position < text.Length && (char.IsAsciiLetterOrDigit(text[position]) || text[position] == '_'))
        {
            position++;
        }

        return position > start ? text[start..position] : null;
    }
}
