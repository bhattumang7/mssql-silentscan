using System.Globalization;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static class IntrinsicEvaluator
{
    private const double DecimalLimit = 7.9e28;

    private static readonly DateTime BaseDate = new(1900, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

    private static readonly DateTime WeekOrigin = new(1899, 12, 31, 0, 0, 0, DateTimeKind.Unspecified);

    public static object? Constant(ScalarOp expression, ColRefTable colRefs) =>
        expression.UsedColRefs().IsEmpty ? Evaluate(expression, null, colRefs) : null;

    public static object? Evaluate(ScalarOp expression, object? columnValue, ColRefTable colRefs)
    {
        try
        {
            return expression switch
            {
                ScaColRef => columnValue,
                ScaConst constant => constant.IsNull ? null : constant.Value,
                ScaArithmetic arithmetic => Arithmetic(arithmetic, columnValue, colRefs),
                ScaIntrinsic intrinsic => Intrinsic(intrinsic, columnValue, colRefs),
                ScaConvert convert => Converted(Evaluate(convert.Child, columnValue, colRefs), convert.TargetType),
                _ => null,
            };
        }
        catch (Exception exception) when (exception is OverflowException or ArgumentOutOfRangeException or DivideByZeroException)
        {
            return null;
        }
    }

    public static decimal? ToNumber(object? value) => value switch
    {
        byte or short or int or long or decimal => Convert.ToDecimal(value, CultureInfo.InvariantCulture),
        double number when Math.Abs(number) < DecimalLimit => (decimal)number,
        float number when Math.Abs(number) < DecimalLimit => (decimal)number,
        _ => null,
    };

    public static bool IsInteger(SqlType type) =>
        type.Category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt;

    private static object? Arithmetic(ScaArithmetic arithmetic, object? columnValue, ColRefTable colRefs)
    {
        if (ToNumber(Evaluate(arithmetic.Left, columnValue, colRefs)) is not { } left
            || ToNumber(Evaluate(arithmetic.Right, columnValue, colRefs)) is not { } right)
        {
            return null;
        }

        var raw = arithmetic.Operator switch
        {
            "Add" => left + right,
            "Subtract" => left - right,
            "Multiply" => left * right,
            "Divide" => left / right,
            _ => (decimal?)null,
        };
        return raw is { } value && ScalarTypeBinder.InferType(arithmetic, colRefs) is { } type ? Fit(value, type) : null;
    }

    private static object? Converted(object? value, SqlType target)
    {
        if (value is string text)
        {
            return ComparisonConstantConversion.ToColumnType(new ScaConst(text, new SqlType(SqlTypeCategory.VarChar), false), target) is ScaConst parsed
                ? parsed.Value
                : null;
        }

        return ToNumber(value) is { } number ? Fit(number, target) : null;
    }

    public static object? Fit(decimal value, SqlType type) => type.Category switch
    {
        SqlTypeCategory.TinyInt => Within(value, byte.MinValue, byte.MaxValue),
        SqlTypeCategory.SmallInt => Within(value, short.MinValue, short.MaxValue),
        SqlTypeCategory.Int => Within(value, int.MinValue, int.MaxValue),
        SqlTypeCategory.BigInt => Within(value, long.MinValue, long.MaxValue),
        SqlTypeCategory.Decimal => Math.Round(value, Math.Min(type.Scale ?? 0, 28), MidpointRounding.AwayFromZero),
        _ => value,
    };

    private static long? Within(decimal value, decimal minimum, decimal maximum)
    {
        var truncated = decimal.Truncate(value);
        return truncated >= minimum && truncated <= maximum ? (long)truncated : null;
    }

    private static object? Intrinsic(ScaIntrinsic function, object? columnValue, ColRefTable colRefs)
    {
        var name = function.FunctionName.ToUpperInvariant();
        var arguments = function.Arguments;
        object? Argument(int index) => Evaluate(arguments[index], columnValue, colRefs);
        var type = ScalarTypeBinder.InferType(function, colRefs);

        switch (name)
        {
            case "UPPER" or "LOWER" or "RTRIM" when arguments.Count == 1:
                return Argument(0);
            case "LEFT" when arguments.Count == 2:
                return Prefix(Argument(0), ToNumber(Argument(1)));
            case "SUBSTRING" when arguments.Count == 3 && ToNumber(Argument(1)) is <= 1m and { } start:
                return ToNumber(Argument(2)) is >= 0m and { } length
                    ? Prefix(Argument(0), Math.Max(0m, length + start - 1m))
                    : null;
            case "YEAR" when arguments.Count == 1:
                return Argument(0) is DateTime date ? (long)date.Year : null;
            case "DATEPART" when arguments.Count == 2 && PartOf(arguments[0]) == 0:
                return Argument(1) is DateTime parted ? (long)parted.Year : null;
            case "DATEADD" when arguments.Count == 3:
                return PartOf(arguments[0]) is { } added ? Added(added, ToNumber(Argument(1)), Argument(2), type) : null;
            case "DATEDIFF" or "DATEDIFF_BIG" when arguments.Count == 3:
                return PartOf(arguments[0]) is { } counted && Moment(Argument(1)) is { } from && Moment(Argument(2)) is { } to
                    ? Difference(counted, from, to, name == "DATEDIFF")
                    : null;
            default:
                return type is null ? null : Numeric(name, arguments, Argument, type);
        }
    }

    private static object? Numeric(string name, EquatableList<ScalarOp> arguments, Func<int, object?> argument, SqlType type)
    {
        if (arguments.Count == 0 || ToNumber(argument(0)) is not { } value)
        {
            return null;
        }

        var approximate = (double)value;
        switch (name)
        {
            case "CEILING" when arguments.Count == 1:
                return Fit(decimal.Ceiling(value), type);
            case "FLOOR" when arguments.Count == 1:
                return Fit(decimal.Floor(value), type);
            case "SIGN" when arguments.Count == 1:
                return Fit(Math.Sign(value), type);
            case "ROUND" when arguments.Count is 2 or 3 && ToNumber(argument(1)) is { } length:
                var truncates = arguments.Count == 3 && ToNumber(argument(2)) is { } mode && mode != 0m;
                return Fit(Rounded(value, (int)Math.Clamp(length, -28m, 28m), truncates), type);
            case "SQRT" when arguments.Count == 1:
                return Floating(Math.Sqrt(approximate), type);
            case "EXP" when arguments.Count == 1:
                return Floating(Math.Exp(approximate), type);
            case "LOG10" when arguments.Count == 1:
                return Floating(Math.Log10(approximate), type);
            case "ASIN" when arguments.Count == 1:
                return Floating(Math.Asin(approximate), type);
            case "ACOS" when arguments.Count == 1:
                return Floating(Math.Acos(approximate), type);
            case "ATAN" when arguments.Count == 1:
                return Floating(Math.Atan(approximate), type);
            case "DEGREES" when arguments.Count == 1:
                return Floating(approximate * (180.0 / Math.PI), type);
            case "RADIANS" when arguments.Count == 1:
                return Floating(approximate * (Math.PI / 180.0), type);
            case "LOG" when arguments.Count == 1:
                return Floating(Math.Log(approximate), type);
            case "LOG" when arguments.Count == 2:
                var baseValue = argument(1) is { } written ? ToNumber(written) : null;
                return Floating(baseValue is { } chosen ? Math.Log(approximate) / Math.Log((double)chosen) : Math.Log(approximate), type);
            case "POWER" when arguments.Count == 2 && ToNumber(argument(1)) is { } exponent:
                return Floating(Math.Pow(approximate, (double)exponent), type);
            default:
                return null;
        }
    }

    private static object? Floating(double value, SqlType type) =>
        double.IsNaN(value) || !(Math.Abs(value) < DecimalLimit) ? null : Fit((decimal)value, type);

    private static decimal Rounded(decimal value, int digits, bool truncates)
    {
        var mode = truncates ? MidpointRounding.ToZero : MidpointRounding.AwayFromZero;
        if (digits >= 0)
        {
            return Math.Round(value, digits, mode);
        }

        var unit = 1m;
        for (var i = digits; i < 0; i++)
        {
            unit *= 10m;
        }

        return Math.Round(value / unit, 0, mode) * unit;
    }

    private static object? Prefix(object? value, decimal? length)
    {
        if (length is not { } wanted || wanted < 0m)
        {
            return null;
        }

        return value switch
        {
            SqlSortString key => new SqlSortString(Cut(key.Text, wanted), key.SortId),
            string text => Cut(text, wanted),
            _ => null,
        };
    }

    private static string Cut(string text, decimal length) =>
        length >= text.Length ? text : text[..(int)length];

    private static int? PartOf(ScalarOp argument) =>
        argument is ScaConst { Value: string keyword } ? DatePartKeywords.ValueOf(keyword) : null;

    private static DateTime? Moment(object? value) => value switch
    {
        DateTime date => date,
        string text => Converted(text, new SqlType(SqlTypeCategory.DateTime2, Scale: 7)) as DateTime?,
        _ => ToNumber(value) is { } days ? BaseDate.AddDays((double)days) : null,
    };

    private static DateTime? Added(int part, decimal? number, object? value, SqlType? type)
    {
        if (number is not { } raw || value is not DateTime date || raw is < int.MinValue or > int.MaxValue)
        {
            return null;
        }

        var amount = (int)decimal.Truncate(raw);
        if (type is { Category: SqlTypeCategory.Date } && part is 6 or 7 or 8 or 9 or 12 or 13)
        {
            return null;
        }

        return part switch
        {
            0 => date.AddYears(amount),
            1 => date.AddMonths(checked(amount * 3)),
            2 => date.AddMonths(amount),
            3 or 4 or 5 => date.AddDays(amount),
            6 => date.AddHours(amount),
            7 => date.AddMinutes(amount),
            8 => date.AddSeconds(amount),
            9 => date.AddMilliseconds(amount),
            10 or 11 => date.AddDays(amount * 7.0),
            12 => date.AddTicks(amount * TimeSpan.TicksPerMillisecond / 1000),
            _ => null,
        };
    }

    private static long? Difference(int part, DateTime from, DateTime to, bool narrow)
    {
        long? difference = part switch
        {
            0 => to.Year - from.Year,
            1 => ((to.Year * 4L) + ((to.Month - 1) / 3)) - ((from.Year * 4L) + ((from.Month - 1) / 3)),
            2 => ((to.Year * 12L) + to.Month) - ((from.Year * 12L) + from.Month),
            3 or 4 or 5 => Units(from, to, TimeSpan.TicksPerDay),
            6 => Units(from, to, TimeSpan.TicksPerHour),
            7 => Units(from, to, TimeSpan.TicksPerMinute),
            8 => Units(from, to, TimeSpan.TicksPerSecond),
            9 => Units(from, to, TimeSpan.TicksPerMillisecond),
            10 => Weeks(to) - Weeks(from),
            12 => Units(from, to, TimeSpan.TicksPerMillisecond / 1000),
            _ => null,
        };
        return narrow && difference is < int.MinValue or > int.MaxValue ? null : difference;
    }

    private static long Units(DateTime from, DateTime to, long ticks) => (to.Ticks / ticks) - (from.Ticks / ticks);

    private static long Weeks(DateTime date) => (long)Math.Floor((date.Date - WeekOrigin).TotalDays / 7.0);
}
