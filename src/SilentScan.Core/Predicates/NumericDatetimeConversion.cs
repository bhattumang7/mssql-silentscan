using System.Globalization;
using System.Numerics;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal enum NumericOperandKind
{
    Integer,
    Decimal,
    Money,
    Float,
}

internal readonly record struct NumericOperand(NumericOperandKind Kind, BigInteger Unscaled, int Scale, double Value)
{
    public NumericOperand Negated() => this with { Unscaled = -Unscaled, Value = -Value };
}

internal static class NumericDatetimeConversion
{
    private const long TicksPerDay = 25_920_000;

    private const long TicksPerMinute = 18_000;

    private const long MinutesPerDay = 1_440;

    private const long HalfMinuteTicks = 9_000;

    private const long LastSmallDatetimeMinute = 0x59fffff;

    private const double LegacyLowestDay = -53690.0;

    private const double LegacyHighestDayExclusive = 2958464.0;

    private const int MaximumExactDoubleDigits = 15;

    private const int MoneyScale = 4;

    private const long LowestDatetimeTick = -53690L * TicksPerDay;

    private const long HighestDatetimeTick = 2958463L * TicksPerDay + TicksPerDay - 1;

    private static readonly BigInteger MoneyLimit = BigInteger.Parse("9223372036854775807", CultureInfo.InvariantCulture);

    private static readonly BigInteger SmallmoneyLimit = int.MaxValue;

    private static readonly BigInteger ExactDoubleLimit = BigInteger.Pow(10, MaximumExactDoubleDigits);

    private static readonly double[] PowersOfTen = [.. Enumerable.Range(0, 39).Select(exponent => double.Parse($"1e{exponent}", CultureInfo.InvariantCulture))];

    public static bool IsFractionalSource(SqlType source) => source.Category switch
    {
        SqlTypeCategory.Float or SqlTypeCategory.Real or SqlTypeCategory.Money or SqlTypeCategory.SmallMoney => true,
        SqlTypeCategory.Decimal => (source.Scale ?? 0) > 0,
        _ => false,
    };

    public static bool Differs(NumericOperand operand, bool smallTarget, out string legacyText, out string currentText)
    {
        legacyText = string.Empty;
        currentText = string.Empty;
        if (operand.Kind == NumericOperandKind.Integer
            || LegacyTicks(LegacyDouble(operand)) is not { } legacy
            || CurrentTicks(operand) is not { } current
            || legacy is < LowestDatetimeTick or > HighestDatetimeTick
            || current is < LowestDatetimeTick or > HighestDatetimeTick)
        {
            return false;
        }

        if (!smallTarget)
        {
            legacyText = TickText(legacy);
            currentText = TickText(current);
            return legacy != current;
        }

        var legacyMinutes = FloorDivide(legacy + HalfMinuteTicks, TicksPerMinute);
        var currentMinutes = CurrentMinutes(operand);
        if (legacyMinutes is < 0 or > LastSmallDatetimeMinute || currentMinutes is < 0 or > LastSmallDatetimeMinute)
        {
            return false;
        }

        legacyText = MinuteText(legacyMinutes);
        currentText = MinuteText(currentMinutes);
        return legacyMinutes != currentMinutes;
    }

    public static NumericOperand? Evaluate(ScalarExpression expression, IReadOnlyDictionary<string, SqlType>? typeAliases) => expression switch
    {
        IntegerLiteral literal when BigInteger.TryParse(literal.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) =>
            new NumericOperand(NumericOperandKind.Integer, value, 0, (double)value),
        NumericLiteral literal => ParseDecimal(literal.Value, NumericOperandKind.Decimal),
        MoneyLiteral literal => ParseMoney(literal.Value),
        RealLiteral literal when double.TryParse(literal.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) =>
            new NumericOperand(NumericOperandKind.Float, 0, 0, value),
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative, Expression: var inner } => Evaluate(inner, typeAliases)?.Negated(),
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Positive, Expression: var inner } => Evaluate(inner, typeAliases),
        ParenthesisExpression { Expression: var inner } => Evaluate(inner, typeAliases),
        CastCall { Parameter: var inner, DataType: var target } => Retype(Evaluate(inner, typeAliases), target, typeAliases),
        ConvertCall { Parameter: var inner, DataType: var target, Style: null } => Retype(Evaluate(inner, typeAliases), target, typeAliases),
        _ => null,
    };

    private static NumericOperand? Retype(NumericOperand? operand, DataTypeReference target, IReadOnlyDictionary<string, SqlType>? typeAliases)
    {
        if (operand is not { } value || SqlTypeReferenceResolver.Resolve(target, null, typeAliases) is not { } type)
        {
            return null;
        }

        return type.Category switch
        {
            SqlTypeCategory.Float => ToFloat(value),
            SqlTypeCategory.Decimal => ToDecimal(value, type.Precision ?? SqlType.DefaultDecimalPrecision, type.Scale ?? 0),
            SqlTypeCategory.Money => ToMoney(value, MoneyLimit),
            SqlTypeCategory.SmallMoney => ToMoney(value, SmallmoneyLimit),
            _ => null,
        };
    }

    private static NumericOperand? ToFloat(NumericOperand value)
    {
        if (value.Kind == NumericOperandKind.Float)
        {
            return value;
        }

        if (BigInteger.Abs(value.Unscaled) >= ExactDoubleLimit || value.Scale >= PowersOfTen.Length)
        {
            return null;
        }

        return new NumericOperand(NumericOperandKind.Float, 0, 0, (double)value.Unscaled / PowersOfTen[value.Scale]);
    }

    private static NumericOperand? ToDecimal(NumericOperand value, int precision, int scale)
    {
        if (value.Kind == NumericOperandKind.Float)
        {
            return null;
        }

        var rescaled = Rescale(value.Unscaled, value.Scale, scale);
        return BigInteger.Abs(rescaled) < BigInteger.Pow(10, precision) ? new NumericOperand(NumericOperandKind.Decimal, rescaled, scale, 0) : null;
    }

    private static NumericOperand? ToMoney(NumericOperand value, BigInteger limit)
    {
        if (value.Kind == NumericOperandKind.Float)
        {
            return null;
        }

        var rescaled = Rescale(value.Unscaled, value.Scale, MoneyScale);
        return BigInteger.Abs(rescaled) <= limit ? new NumericOperand(NumericOperandKind.Money, rescaled, MoneyScale, 0) : null;
    }

    private static BigInteger Rescale(BigInteger unscaled, int fromScale, int toScale)
    {
        if (toScale >= fromScale)
        {
            return unscaled * BigInteger.Pow(10, toScale - fromScale);
        }

        var divisor = BigInteger.Pow(10, fromScale - toScale);
        var rounded = (2 * BigInteger.Abs(unscaled) + divisor) / (2 * divisor);
        return unscaled.Sign < 0 ? -rounded : rounded;
    }

    private static NumericOperand? ParseMoney(string text)
    {
        var parsed = ParseDecimal(text.TrimStart('$'), NumericOperandKind.Money);
        return parsed is { Scale: <= MoneyScale } value
            ? value with { Unscaled = value.Unscaled * BigInteger.Pow(10, MoneyScale - value.Scale), Scale = MoneyScale }
            : null;
    }

    private static NumericOperand? ParseDecimal(string text, NumericOperandKind kind)
    {
        var parts = text.Split('.');
        if (parts.Length > 2
            || !BigInteger.TryParse(string.Concat(parts), NumberStyles.None, CultureInfo.InvariantCulture, out var unscaled))
        {
            return null;
        }

        return new NumericOperand(kind, unscaled, parts.Length == 2 ? parts[1].Length : 0, 0);
    }

    private static double LegacyDouble(NumericOperand operand) => operand.Kind switch
    {
        NumericOperandKind.Float => operand.Value,
        NumericOperandKind.Money => (double)(long)operand.Unscaled / PowersOfTen[MoneyScale],
        _ => LegacyDecimalDouble(operand),
    };

    private static double LegacyDecimalDouble(NumericOperand operand)
    {
        var remaining = BigInteger.Abs(operand.Unscaled);
        var words = new List<uint>();
        while (!remaining.IsZero)
        {
            words.Add((uint)(remaining & uint.MaxValue));
            remaining >>= 32;
        }

        var accumulated = 0.0;
        for (var index = words.Count - 1; index >= 0; index--)
        {
            accumulated = (accumulated * 4294967296.0) + words[index];
        }

        var value = accumulated / PowersOfTen[operand.Scale];
        return operand.Unscaled.Sign < 0 ? -value : value;
    }

    private static long? LegacyTicks(double value)
    {
        if (value < LegacyLowestDay || value >= LegacyHighestDayExclusive)
        {
            return null;
        }

        var day = (int)value;
        var tick = (long)((value - day) * TicksPerDay);
        return (day * TicksPerDay) + tick;
    }

    private static long? CurrentTicks(NumericOperand operand)
    {
        var (numerator, denominator) = Exact(operand);
        var ticks = RoundHalfAwayFromZero(numerator, denominator, TicksPerDay);
        return ticks >= long.MinValue && ticks <= long.MaxValue ? (long)ticks : null;
    }

    private static long CurrentMinutes(NumericOperand operand)
    {
        var (numerator, denominator) = Exact(operand);
        return (long)RoundHalfAwayFromZero(numerator, denominator, MinutesPerDay);
    }

    private static BigInteger RoundHalfAwayFromZero(BigInteger numerator, BigInteger denominator, long factor)
    {
        var rounded = ((2 * BigInteger.Abs(numerator) * factor) + denominator) / (2 * denominator);
        return numerator.Sign < 0 ? -rounded : rounded;
    }

    private static (BigInteger Numerator, BigInteger Denominator) Exact(NumericOperand operand)
    {
        if (operand.Kind != NumericOperandKind.Float)
        {
            return (operand.Unscaled, BigInteger.Pow(10, operand.Scale));
        }

        var bits = BitConverter.DoubleToInt64Bits(operand.Value);
        var exponent = (int)((bits >> 52) & 0x7ff);
        var mantissa = bits & 0xfffffffffffffL;
        if (exponent == 0)
        {
            exponent = 1;
        }
        else
        {
            mantissa |= 1L << 52;
        }

        exponent -= 1075;
        BigInteger numerator = mantissa;
        BigInteger denominator = 1;
        if (exponent > 0)
        {
            numerator <<= exponent;
        }
        else
        {
            denominator <<= -exponent;
        }

        return (bits < 0 ? -numerator : numerator, denominator);
    }

    private static long FloorDivide(long dividend, long divisor)
    {
        var quotient = dividend / divisor;
        return dividend % divisor < 0 ? quotient - 1 : quotient;
    }

    private static string TickText(long ticks)
    {
        var day = FloorDivide(ticks, TicksPerDay);
        var remainder = ticks - (day * TicksPerDay);
        var seconds = remainder / 300;
        var milliseconds = (remainder % 300 * 10 + 1) / 3;
        var moment = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Unspecified).AddDays(day).AddSeconds(seconds).AddMilliseconds(milliseconds);
        return moment.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
    }

    private static string MinuteText(long minutes) =>
        new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Unspecified).AddMinutes(minutes).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
