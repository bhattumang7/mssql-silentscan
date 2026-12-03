using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal enum LiteralOutcome
{
    Value,

    ConvertedColumn,

    Unmodelled,
}

internal readonly record struct LiteralResult(LiteralOutcome Outcome, IFilterValue? Value = null)
{
    public static LiteralResult Unmodelled { get; } = new(LiteralOutcome.Unmodelled);

    public static LiteralResult ConvertedColumn { get; } = new(LiteralOutcome.ConvertedColumn);
}

internal static class FilteredIndexLiterals
{
    private const string LatinFamilyPrefix = "Latin1_General_";

    private const string SqlLatinFamilyPrefix = "SQL_Latin1_General_";

    public static LiteralResult Evaluate(ScalarExpression expression, SqlType? columnType)
    {
        var negative = false;
        expression = Unwrap(expression);
        if (expression is UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative or UnaryExpressionType.Positive } unary)
        {
            negative = unary.UnaryExpressionType == UnaryExpressionType.Negative;
            expression = Unwrap(unary.Expression);
        }

        if (expression is not Literal literal)
        {
            return LiteralResult.Unmodelled;
        }

        return literal switch
        {
            IntegerLiteral or NumericLiteral or RealLiteral => Number(LiteralTextRenderer.Render(literal), negative, literal, columnType),
            StringLiteral text when !negative => Text(text, columnType),
            _ => Raw(literal, negative),
        };
    }

    public static ScalarExpression Unwrap(ScalarExpression expression)
    {
        while (expression is ParenthesisExpression wrapped)
        {
            expression = wrapped.Expression;
        }

        return expression;
    }

    private static LiteralResult Number(string? text, bool negative, Literal literal, SqlType? columnType)
    {
        if (columnType is null)
        {
            return Raw(literal, negative);
        }

        if (columnType.IsStringFamily)
        {
            return LiteralResult.ConvertedColumn;
        }

        if (!IsModelledNumericColumn(columnType))
        {
            return Raw(literal, negative);
        }

        if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            return LiteralResult.Unmodelled;
        }

        value = negative ? -value : value;
        return FitsColumn(value, columnType.Category)
            ? new LiteralResult(LiteralOutcome.Value, new NumericFilterValue(value))
            : LiteralResult.Unmodelled;
    }

    private static bool IsModelledNumericColumn(SqlType columnType) =>
        columnType.Category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt
            or SqlTypeCategory.Decimal or SqlTypeCategory.Float or SqlTypeCategory.Real;

    private static bool FitsColumn(decimal value, SqlTypeCategory category)
    {
        var (low, high) = category switch
        {
            SqlTypeCategory.TinyInt => (0m, 255m),
            SqlTypeCategory.SmallInt => (-32768m, 32767m),
            SqlTypeCategory.Int => (-2147483648m, 2147483647m),
            SqlTypeCategory.BigInt => (-9223372036854775808m, 9223372036854775807m),
            _ => (decimal.MinValue, decimal.MaxValue),
        };

        var isWhole = value == decimal.Truncate(value);
        var needsWhole = category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt;
        return value >= low && value <= high && (isWhole || !needsWhole);
    }

    private static LiteralResult Text(StringLiteral literal, SqlType? columnType)
    {
        if (columnType is not { IsStringFamily: true })
        {
            return Raw(literal, negative: false);
        }

        if (literal.Collation is not null || (literal.IsNational && !columnType.IsUnicodeString))
        {
            return LiteralResult.ConvertedColumn;
        }

        return new LiteralResult(LiteralOutcome.Value, TextValue(literal.Value, columnType.Collation));
    }

    private static LiteralResult Raw(Literal literal, bool negative)
    {
        if (LiteralTextRenderer.Render(literal) is not { } text)
        {
            return LiteralResult.Unmodelled;
        }

        return new LiteralResult(LiteralOutcome.Value, new RawFilterValue(negative ? "-" + text : text));
    }

    private static TextFilterValue TextValue(string value, Collation? collation)
    {
        var trimmed = value.TrimEnd(' ');
        var binary = collation?.IsBinary == true;
        var caseSensitive = collation?.IsCaseSensitive == true;
        var dotted = DistinguishesDottedAndDotlessI(collation);
        var key = binary || caseSensitive ? trimmed : Fold(trimmed, dotted);
        var latinFamily = IsLatinFamily(collation);
        var accentSensitive = latinFamily && collation is { IsAccentInsensitive: false };
        var distinguishable = binary || trimmed.All(c => IsDistinctCharacter(c, accentSensitive));
        var orderable = latinFamily && !caseSensitive && !binary && trimmed.All(IsAsciiAlphanumericOrSpace);
        return new TextFilterValue(key, distinguishable, orderable);
    }

    private static string Fold(string value, bool dotted) =>
        dotted
            ? string.Concat(value.Select(c => c is 'i' or 'I' ? c : char.ToUpperInvariant(c)))
            : value.ToUpperInvariant();

    private static bool IsLatinFamily(Collation? collation) =>
        collation is { Name: var name }
        && (name.StartsWith(LatinFamilyPrefix, StringComparison.OrdinalIgnoreCase) || name.StartsWith(SqlLatinFamilyPrefix, StringComparison.OrdinalIgnoreCase));

    private static bool IsAsciiAlphanumericOrSpace(char c) => c == ' ' || char.IsAsciiLetterOrDigit(c);

    private static bool IsDistinctCharacter(char c, bool accentSensitiveLatinFamily)
    {
        if (IsAsciiAlphanumericOrSpace(c))
        {
            return true;
        }

        return accentSensitiveLatinFamily && c is >= 'À' and <= 'ÿ'
            && c is not ('×' or '÷' or 'ß' or 'Æ' or 'æ' or 'Ð' or 'ð' or 'Þ' or 'þ');
    }

    private static bool DistinguishesDottedAndDotlessI(Collation? collation) =>
        collation is not null
        && (collation.Name.Contains("Turkish", StringComparison.OrdinalIgnoreCase)
            || collation.Name.Contains("Azeri", StringComparison.OrdinalIgnoreCase)
            || collation.Name.Contains("CP1254", StringComparison.OrdinalIgnoreCase));
}
