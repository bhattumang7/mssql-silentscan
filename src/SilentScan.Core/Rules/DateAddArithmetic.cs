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

    public static bool CanCarryAFraction(SqlType type) => type.Category switch
    {
        SqlTypeCategory.Real or SqlTypeCategory.Float or SqlTypeCategory.Money or SqlTypeCategory.SmallMoney => true,
        SqlTypeCategory.Decimal => type.Scale > 0,
        _ => false,
    };

    private static bool LeavesSmallDateTimeUnchanged(long amount, long unit, long distance) =>
        unit >= NanosecondsPerSecond / 1000
        && SmallDateTimeMinuteUnchanged(amount * (unit / (NanosecondsPerSecond / 1000)));

    private static bool RoundsAway(int scale, long amount, long roundedNs) => scale switch
    {
        7 => roundedNs == 0,
        >= 0 and <= 6 => roundedNs < HalfStep(scale) || (amount < 0 && roundedNs == HalfStep(scale)),
        _ => false,
    };

    public static bool LeavesTheValueUnchanged(string part, long amount, SqlType dateType)
    {
        if (amount == 0)
        {
            return false;
        }

        if (dateType.Category == SqlTypeCategory.Time && TimePartsPerDay(part) is { } partsPerDay && amount % partsPerDay == 0)
        {
            return true;
        }

        if (NanosecondsPer(part) is not { } unit)
        {
            return false;
        }

        var absAmount = amount < 0 ? (ulong)(-(amount + 1)) + 1UL : (ulong)amount;
        if (absAmount > (ulong)(long.MaxValue / unit))
        {
            return false;
        }

        var distance = (long)absAmount * unit;
        var roundedNs = unit == 1 ? ((distance + 50) / 100) * 100 : distance;
        return dateType.Category switch
        {
            SqlTypeCategory.DateTime => unit == NanosecondsPerSecond / 1000 && Math.Abs(amount) == 1,
            SqlTypeCategory.SmallDateTime => LeavesSmallDateTimeUnchanged(amount, unit, distance),
            SqlTypeCategory.Time or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset =>
                RoundsAway(dateType.Scale ?? 7, amount, roundedNs),
            _ => false,
        };
    }

    private static bool SmallDateTimeMinuteUnchanged(long milliseconds)
    {
        if (Math.Abs(milliseconds) > 1_000_000)
        {
            return false;
        }

        var ticks = milliseconds >= 0 ? ((3 * milliseconds) + 5) / 10 : ((3 * milliseconds) - 5) / 10;
        var shifted = ticks + 9000;
        return shifted >= 0 && shifted < 18000;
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

    private static long? TimePartsPerDay(string part) => part switch
    {
        "HOUR" or "HH" => 24L,
        "MINUTE" or "MI" or "N" => 1440L,
        "SECOND" or "SS" or "S" => 86_400L,
        "MILLISECOND" or "MS" => 86_400_000L,
        "MICROSECOND" or "MCS" => 86_400_000_000L,
        "NANOSECOND" or "NS" => 86_400_000_000_000L,
        _ => null,
    };

    private static long? NanosecondsPer(string part) => part switch
    {
        "NANOSECOND" or "NS" => 1,
        "MICROSECOND" or "MCS" => 1000,
        "MILLISECOND" or "MS" => NanosecondsPerSecond / 1000,
        "SECOND" or "SS" or "S" => NanosecondsPerSecond,
        _ => null,
    };
}
