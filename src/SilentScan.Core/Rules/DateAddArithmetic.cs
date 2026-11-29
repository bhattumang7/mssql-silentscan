using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Rules;

internal static class DateAddArithmetic
{
    private const long NanosecondsPerSecond = 1_000_000_000;

    public static string PartName(ScalarExpression part) =>
        part.ScriptTokenStream is { } tokens && part.FirstTokenIndex >= 0 ? tokens[part.FirstTokenIndex].Text.ToUpperInvariant() : string.Empty;

    public static string? FractionalLiteral(ScalarExpression number) => number switch
    {
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative } negated =>
            FractionalLiteral(negated.Expression) is { } inner ? "-" + inner : null,
        ParenthesisExpression parenthesized => FractionalLiteral(parenthesized.Expression),
        NumericLiteral numeric => Fraction(numeric),
        RealLiteral real => Fraction(real),
        MoneyLiteral money => Fraction(money),
        _ => null,
    };

    private static string? Fraction(Literal literal) =>
        decimal.TryParse(literal.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value != decimal.Truncate(value)
            ? literal.Value
            : null;

    public static long? IntegerLiteralValue(ScalarExpression number) => number switch
    {
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative } negated => -IntegerLiteralValue(negated.Expression),
        ParenthesisExpression parenthesized => IntegerLiteralValue(parenthesized.Expression),
        IntegerLiteral literal when int.TryParse(literal.Value, CultureInfo.InvariantCulture, out var value) => value,
        _ => null,
    };

    public static bool CanCarryAFraction(SqlType type) => type.Category switch
    {
        SqlTypeCategory.Real or SqlTypeCategory.Float or SqlTypeCategory.Money or SqlTypeCategory.SmallMoney => true,
        SqlTypeCategory.Decimal => type.Scale > 0,
        _ => false,
    };

    public static bool LeavesTheValueUnchanged(string part, long amount, SqlType dateType)
    {
        if (amount == 0 || NanosecondsPer(part) is not { } unit)
        {
            return false;
        }

        var distance = Math.Abs(amount) * unit;
        return dateType.Category switch
        {
            SqlTypeCategory.DateTime => unit == NanosecondsPerSecond / 1000 && Math.Abs(amount) == 1,
            SqlTypeCategory.SmallDateTime => distance <= 29 * NanosecondsPerSecond,
            SqlTypeCategory.Time or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset =>
                dateType.Scale is >= 0 and <= 7 && distance < HalfStep(dateType.Scale.Value),
            _ => false,
        };
    }

    private static long HalfStep(int scale)
    {
        var step = NanosecondsPerSecond;
        for (var digit = 0; digit < scale; digit++)
        {
            step /= 10;
        }

        return step / 2;
    }

    private static long? NanosecondsPer(string part) => part switch
    {
        "NANOSECOND" or "NS" => 1,
        "MICROSECOND" or "MCS" => 1000,
        "MILLISECOND" or "MS" => NanosecondsPerSecond / 1000,
        "SECOND" or "SS" or "S" => NanosecondsPerSecond,
        _ => null,
    };
}
