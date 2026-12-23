using System.Globalization;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed record AggregateKeyType(bool Integral, int Scale, double Low, double High)
{
    private const double MoneyLimit = 922337203685477.5807;
    private const double SmallMoneyLimit = 214748.3647;
    private const int MoneyScale = 4;
    private const int DefaultPrecision = 18;

    public static AggregateKeyType? From(SqlType? type) => type?.Category switch
    {
        SqlTypeCategory.TinyInt => new AggregateKeyType(true, 0, byte.MinValue, byte.MaxValue),
        SqlTypeCategory.SmallInt => new AggregateKeyType(true, 0, short.MinValue, short.MaxValue),
        SqlTypeCategory.Int => new AggregateKeyType(true, 0, int.MinValue, int.MaxValue),
        SqlTypeCategory.BigInt => new AggregateKeyType(true, 0, long.MinValue, long.MaxValue),
        SqlTypeCategory.SmallMoney => new AggregateKeyType(false, MoneyScale, -SmallMoneyLimit, SmallMoneyLimit),
        SqlTypeCategory.Money => new AggregateKeyType(false, MoneyScale, -MoneyLimit, MoneyLimit),
        SqlTypeCategory.Decimal => Numeric(type!.Precision ?? DefaultPrecision, type.Scale ?? 0),
        _ => null,
    };

    private static AggregateKeyType Numeric(int precision, int scale)
    {
        var limit = Math.Pow(10.0, precision - scale);
        return new AggregateKeyType(false, scale, -limit, limit);
    }

    public object? Convert(double value)
    {
        if (double.IsNaN(value))
        {
            return null;
        }

        if (Integral)
        {
            var whole = Math.Truncate(value);
            return whole >= Low && whole <= High && whole < long.MaxValue ? (object)(long)whole : null;
        }

        if (Math.Abs(value) >= (double)decimal.MaxValue || value < Low || value > High)
        {
            return null;
        }

        return decimal.Round((decimal)value, Math.Min(Scale, 28), MidpointRounding.AwayFromZero);
    }

    public object? Convert(object value) => value switch
    {
        byte or short or int or long when Integral => (object)System.Convert.ToInt64(value, CultureInfo.InvariantCulture),
        decimal number when Integral => number == decimal.Truncate(number) && number >= long.MinValue && number <= long.MaxValue
            ? (object)(long)number
            : null,
        byte or short or int or long or decimal => System.Convert.ToDecimal(value, CultureInfo.InvariantCulture),
        _ => null,
    };
}
