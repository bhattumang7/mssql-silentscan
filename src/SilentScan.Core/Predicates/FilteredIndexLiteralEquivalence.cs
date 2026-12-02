using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal static partial class FilteredIndexLiteralEquivalence
{
    [GeneratedRegex(@"^N?'((?:[^']|'')*)'$", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex FilterStringLiteral();

    public static bool Matches(string filterLiteralText, Literal restated, SqlType? columnType)
    {
        if (string.Equals(LiteralTextRenderer.Render(restated), filterLiteralText, StringComparison.Ordinal))
        {
            return true;
        }

        if (columnType is null || restated.Collation is not null)
        {
            return false;
        }

        return restated switch
        {
            IntegerLiteral or NumericLiteral => NumbersMatch(filterLiteralText, LiteralTextRenderer.Render(restated), columnType),
            StringLiteral text => StringsMatch(filterLiteralText, text, columnType),
            _ => false,
        };
    }

    private static bool NumbersMatch(string filterLiteralText, string? restatedText, SqlType columnType) =>
        columnType.Category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt
            or SqlTypeCategory.Decimal or SqlTypeCategory.Float
        && decimal.TryParse(filterLiteralText, NumberStyles.Number, CultureInfo.InvariantCulture, out var filterValue)
        && decimal.TryParse(restatedText, NumberStyles.Number, CultureInfo.InvariantCulture, out var restatedValue)
        && filterValue == restatedValue;

    private static bool StringsMatch(string filterLiteralText, StringLiteral restated, SqlType columnType)
    {
        if (!columnType.IsStringFamily || restated.IsNational && !columnType.IsUnicodeString)
        {
            return false;
        }

        var filter = FilterStringLiteral().Match(filterLiteralText);
        if (!filter.Success)
        {
            return false;
        }

        var filterValue = filter.Groups[1].Value.Replace("''", "'", StringComparison.Ordinal).TrimEnd(' ');
        var restatedValue = restated.Value.TrimEnd(' ');
        if (string.Equals(filterValue, restatedValue, StringComparison.Ordinal))
        {
            return true;
        }

        return columnType.Collation is not { IsCaseSensitive: true }
            && string.Equals(filterValue, restatedValue, StringComparison.OrdinalIgnoreCase)
            && !(DistinguishesDottedAndDotlessI(columnType.Collation) && ContainsLetterI(filterValue));
    }

    private static bool ContainsLetterI(string value) => value.Contains('i', StringComparison.OrdinalIgnoreCase);

    private static bool DistinguishesDottedAndDotlessI(Collation? collation) =>
        collation is not null
        && (collation.Name.Contains("Turkish", StringComparison.OrdinalIgnoreCase)
            || collation.Name.Contains("Azeri", StringComparison.OrdinalIgnoreCase)
            || collation.Name.Contains("CP1254", StringComparison.OrdinalIgnoreCase));
}
