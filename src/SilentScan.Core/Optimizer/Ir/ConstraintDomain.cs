using System.Data.SqlTypes;
using System.Globalization;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Ir;

public sealed record TemporalConstant(string Text, long Ticks)
{
    private const long DateTimeUnitsPerSecond = 300;

    private const long SmallDateTimeRoundUp = TimeSpan.TicksPerMinute - 29_999 * TimeSpan.TicksPerMillisecond;

    private const int MaximumScale = 7;

    private const string CanonicalFormat = "yyyy-MM-ddTHH:mm:ss.fffffff";

    private static readonly string[] UnseparatedFormats =
        ["yyyyMMdd", "yyyyMMdd HH:mm", "yyyyMMdd HH:mm:ss", "yyyyMMdd HH:mm:ss.FFFFFFF"];

    private static readonly long BaseDateTicks = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Unspecified).Ticks;

    public static bool IsTemporal(SqlType type)
    {
        ArgumentNullException.ThrowIfNull(type);

        return type.Category is SqlTypeCategory.Date or SqlTypeCategory.Time or SqlTypeCategory.SmallDateTime
            or SqlTypeCategory.DateTime or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset;
    }

    public static TemporalConstant? TryCreate(SqlType type, object value)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(value);

        if (value is TemporalConstant constant)
        {
            return constant;
        }

        if (type.Category == SqlTypeCategory.DateTimeOffset)
        {
            return TryReadOffset(value) is { } offset
                ? new TemporalConstant(TextOf(value), RoundToScale(offset.UtcTicks, type.Scale))
                : null;
        }

        if (TryReadClock(value) is not { } clock)
        {
            return null;
        }

        var ticks = type.Category switch
        {
            SqlTypeCategory.Date => clock.Date.Ticks,
            SqlTypeCategory.Time => RoundToScale(clock.TimeOfDay.Ticks, type.Scale),
            SqlTypeCategory.DateTime2 => RoundToScale(OnBaseDate(clock), type.Scale),
            SqlTypeCategory.DateTime => RoundToDateTime(OnBaseDate(clock)),
            SqlTypeCategory.SmallDateTime => (OnBaseDate(clock) + SmallDateTimeRoundUp) / TimeSpan.TicksPerMinute * TimeSpan.TicksPerMinute,
            _ => throw new ArgumentException("Not a date or time type.", nameof(type)),
        };
        return new TemporalConstant(TextOf(value), ticks);
    }

    internal object ToClrValue(SqlTypeCategory category) => category switch
    {
        SqlTypeCategory.DateTimeOffset => new DateTimeOffset(Ticks, TimeSpan.Zero),
        SqlTypeCategory.Time => TimeSpan.FromTicks(Ticks % TimeSpan.TicksPerDay),
        SqlTypeCategory.DateTime when new DateTime(Ticks, DateTimeKind.Unspecified) >= SqlDateTime.MinValue.Value =>
            new SqlDateTime(new DateTime(Ticks, DateTimeKind.Unspecified)).Value,
        _ => new DateTime(Ticks, DateTimeKind.Unspecified),
    };

    internal static long? TicksOfText(string text) => TryReadClock(text) is { } clock ? OnBaseDate(clock) : null;

    internal static TemporalConstant? FromClrValue(object value) => value switch
    {
        DateTime moment => new TemporalConstant(TextOf(moment), moment.Ticks),
        DateTimeOffset offset => new TemporalConstant(TextOf(offset), offset.UtcTicks),
        DateOnly date => new TemporalConstant(TextOf(date), date.ToDateTime(TimeOnly.MinValue).Ticks),
        TimeOnly time => new TemporalConstant(TextOf(time), time.Ticks),
        TimeSpan span => new TemporalConstant(TextOf(span), span.Ticks),
        _ => null,
    };

    private static string TextOf(object value) => value switch
    {
        string text => text,
        DateTime moment => moment.ToString(CanonicalFormat, CultureInfo.InvariantCulture),
        DateTimeOffset offset => offset.ToString(CanonicalFormat + "zzz", CultureInfo.InvariantCulture),
        DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    private static DateTime? TryReadClock(object value)
    {
        switch (value)
        {
            case DateTime moment:
                return moment;
            case DateTimeOffset offset:
                return offset.DateTime;
            case DateOnly date:
                return date.ToDateTime(TimeOnly.MinValue);
            case TimeOnly time:
                return new DateTime(time.Ticks, DateTimeKind.Unspecified);
            case TimeSpan span when span >= TimeSpan.Zero && span.Ticks < TimeSpan.TicksPerDay:
                return new DateTime(span.Ticks, DateTimeKind.Unspecified);
            case string text:
            {
                const DateTimeStyles styles =
                    DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.NoCurrentDateDefault | DateTimeStyles.AdjustToUniversal;
                return DateTime.TryParseExact(text, UnseparatedFormats, CultureInfo.InvariantCulture, styles, out var exact)
                    || DateTime.TryParse(text, CultureInfo.InvariantCulture, styles, out exact)
                        ? exact
                        : null;
            }

            default:
                return null;
        }
    }

    private static DateTimeOffset? TryReadOffset(object value)
    {
        if (value is DateTimeOffset offset)
        {
            return offset;
        }

        if (value is not string text)
        {
            return TryReadClock(value) is { } clock ? new DateTimeOffset(OnBaseDate(clock), TimeSpan.Zero) : null;
        }

        const DateTimeStyles styles = DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal;
        return DateTimeOffset.TryParseExact(text, UnseparatedFormats, CultureInfo.InvariantCulture, styles, out var exact)
            || DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, styles, out exact)
                ? exact
                : null;
    }

    private static long OnBaseDate(DateTime clock) =>
        clock.Date == DateTime.MinValue ? BaseDateTicks + clock.Ticks : clock.Ticks;

    private static long RoundToScale(long ticks, int? scale)
    {
        var unit = 1L;
        for (var i = scale ?? MaximumScale; i < MaximumScale; i++)
        {
            unit *= 10;
        }

        return (ticks + unit / 2) / unit * unit;
    }

    private static long RoundToDateTime(long ticks)
    {
        var day = ticks - ticks % TimeSpan.TicksPerDay;
        var units = (ticks % TimeSpan.TicksPerDay * DateTimeUnitsPerSecond + TimeSpan.TicksPerSecond / 2) / TimeSpan.TicksPerSecond;
        return day + units * TimeSpan.TicksPerSecond / DateTimeUnitsPerSecond;
    }
}

public readonly record struct ConstraintBound(
    decimal? NumericValue,
    string? StringValue,
    bool IsInclusive,
    bool IsNegativeInfinity,
    bool IsPositiveInfinity,
    long? TemporalTicks = null) : IComparable<ConstraintBound>
{
    public static readonly ConstraintBound NegativeInfinity = new(null, null, false, IsNegativeInfinity: true, IsPositiveInfinity: false);

    public static readonly ConstraintBound PositiveInfinity = new(null, null, false, IsNegativeInfinity: false, IsPositiveInfinity: true);

    public SqlType? Ordered { get; init; }

    public static ConstraintBound FromValue(object? value, bool isInclusive)
    {
        if (value is null)
        {
            return NegativeInfinity;
        }

        if (value is OrderedConstant ordered)
        {
            return new ConstraintBound(null, ordered.Text, isInclusive, false, false) { Ordered = ordered.Type };
        }

        if ((value as TemporalConstant ?? TemporalConstant.FromClrValue(value)) is { } temporal)
        {
            return new ConstraintBound(null, temporal.Text, isInclusive, false, false, temporal.Ticks);
        }

        if (TryConvertDecimal(value, out var num))
        {
            return new ConstraintBound(num, null, isInclusive, false, false);
        }

        return new ConstraintBound(null, Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty, isInclusive, false, false);
    }

    public int CompareTo(ConstraintBound other)
    {
        if ((IsNegativeInfinity && other.IsNegativeInfinity)
            || (IsPositiveInfinity && other.IsPositiveInfinity))
        {
            return 0;
        }

        if (IsNegativeInfinity || other.IsPositiveInfinity)
        {
            return -1;
        }

        if (IsPositiveInfinity || other.IsNegativeInfinity)
        {
            return 1;
        }

        if ((Ordered ?? other.Ordered) is { } order && StringValue is not null && other.StringValue is not null)
        {
            return ConstraintValueOrder.Compare(order, StringValue, other.StringValue);
        }

        if ((TemporalTicks.HasValue || other.TemporalTicks.HasValue)
            && (TemporalTicks ?? Ticks(StringValue)) is { } leftTicks
            && (other.TemporalTicks ?? Ticks(other.StringValue)) is { } rightTicks)
        {
            return leftTicks.CompareTo(rightTicks);
        }

        if (NumericValue.HasValue && other.NumericValue.HasValue)
        {
            return NumericValue.Value.CompareTo(other.NumericValue.Value);
        }

        var leftStr = StringValue ?? NumericValue?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        var rightStr = other.StringValue ?? other.NumericValue?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        return string.Compare(leftStr, rightStr, StringComparison.OrdinalIgnoreCase);
    }

    private static long? Ticks(string? text) => text is null ? null : TemporalConstant.TicksOfText(text);

    public static bool operator <(ConstraintBound left, ConstraintBound right) => left.CompareTo(right) < 0;

    public static bool operator <=(ConstraintBound left, ConstraintBound right) => left.CompareTo(right) <= 0;

    public static bool operator >(ConstraintBound left, ConstraintBound right) => left.CompareTo(right) > 0;

    public static bool operator >=(ConstraintBound left, ConstraintBound right) => left.CompareTo(right) >= 0;

    private static bool TryConvertDecimal(object value, out decimal result)
    {
        switch (value)
        {
            case decimal d:
                result = d;
                return true;
            case int i:
                result = i;
                return true;
            case long l:
                result = l;
                return true;
            case short s:
                result = s;
                return true;
            case byte b:
                result = b;
                return true;
            case bool flag:
                result = flag ? 1m : 0m;
                return true;
            case double dbl when !double.IsNaN(dbl) && !double.IsInfinity(dbl) && dbl >= (double)decimal.MinValue && dbl <= (double)decimal.MaxValue:
                result = (decimal)dbl;
                return true;
            case float flt when !float.IsNaN(flt) && !float.IsInfinity(flt):
                result = (decimal)flt;
                return true;
            default:
                result = 0m;
                return false;
        }
    }
}

public sealed record ConstraintInterval(ConstraintBound Low, ConstraintBound High)
{
    public static readonly ConstraintInterval All = new(ConstraintBound.NegativeInfinity, ConstraintBound.PositiveInfinity);

    public bool IsEmpty
    {
        get
        {
            var cmp = Low.CompareTo(High);
            if (cmp > 0)
            {
                return true;
            }

            return cmp == 0 && (!Low.IsInclusive || !High.IsInclusive);
        }
    }

    public ConstraintInterval? Intersect(ConstraintInterval other)
    {
        var lowCmp = Low.CompareTo(other.Low);
        var tiedLow = lowCmp < 0 ? other.Low : Low with { IsInclusive = Low.IsInclusive && other.Low.IsInclusive };
        var maxLow = lowCmp > 0 ? Low : tiedLow;

        var highCmp = High.CompareTo(other.High);
        var tiedHigh = highCmp > 0 ? other.High : High with { IsInclusive = High.IsInclusive && other.High.IsInclusive };
        var minHigh = highCmp < 0 ? High : tiedHigh;

        var candidate = new ConstraintInterval(maxLow, minHigh);
        return candidate.IsEmpty ? null : candidate;
    }

    public bool Contains(ConstraintInterval other)
    {
        var lowCmp = Low.CompareTo(other.Low);
        if (lowCmp > 0 || (lowCmp == 0 && !Low.IsInclusive && other.Low.IsInclusive))
        {
            return false;
        }

        var highCmp = High.CompareTo(other.High);
        if (highCmp < 0 || (highCmp == 0 && !High.IsInclusive && other.High.IsInclusive))
        {
            return false;
        }

        return true;
    }

    public bool CanMergeWith(ConstraintInterval next)
    {
        var cmp = High.CompareTo(next.Low);
        if (cmp > 0)
        {
            return true;
        }

        return cmp == 0 && (High.IsInclusive || next.Low.IsInclusive);
    }
}

public sealed class ConstraintDomain
{
    public static readonly ConstraintDomain Unconstrained = new([ConstraintInterval.All], allowsNull: true, hasIntervalObject: false);

    public static readonly ConstraintDomain Contradiction = new([], allowsNull: false, hasIntervalObject: false);

    public static readonly ConstraintDomain NullOnly = new([], allowsNull: true, hasIntervalObject: false);

    public static readonly ConstraintDomain NotNull = new([ConstraintInterval.All], allowsNull: false, hasIntervalObject: false);

    private readonly List<ConstraintInterval> _intervals;

    private ConstraintDomain(List<ConstraintInterval> intervals, bool allowsNull, bool hasIntervalObject)
    {
        _intervals = NormalizeIntervals(intervals);
        AllowsNull = allowsNull;
        HasIntervalObject = hasIntervalObject;
    }

    public IReadOnlyList<ConstraintInterval> Intervals => _intervals;

    public bool AllowsNull { get; }

    public bool HasIntervalObject { get; }

    internal bool IsUninformative => IsUnconstrained && !HasIntervalObject;

    public ConstraintDomain WithIntervalObject() => new([.. _intervals], AllowsNull, hasIntervalObject: true);

    public bool IsContradiction => _intervals.Count == 0 && !AllowsNull;

    public bool IsUnconstrained =>
        AllowsNull && _intervals.Count == 1 && _intervals[0].Low.IsNegativeInfinity && _intervals[0].High.IsPositiveInfinity;

    public static ConstraintDomain FromEquals(object? value)
    {
        if (value is null)
        {
            return Contradiction;
        }

        var low = ConstraintBound.FromValue(value, isInclusive: true);
        var high = ConstraintBound.FromValue(value, isInclusive: true);
        return new ConstraintDomain([new ConstraintInterval(low, high)], allowsNull: false, hasIntervalObject: true);
    }

    public static ConstraintDomain FromComparison(ComparisonOperator op, object? value, bool isNullSafe = false)
    {
        if (value is null)
        {
            if (isNullSafe && op == ComparisonOperator.NotEqual)
            {
                return NotNull;
            }

            return isNullSafe && op == ComparisonOperator.Equal ? NullOnly : Contradiction;
        }

        return op switch
        {
            ComparisonOperator.Equal => FromEquals(value),
            ComparisonOperator.NotEqual when isNullSafe => FromEquals(value).ComplementWithoutNull().Union(NullOnly),
            ComparisonOperator.NotEqual => FromEquals(value).ComplementWithoutNull(),
            ComparisonOperator.GreaterThan => new ConstraintDomain(
                [new ConstraintInterval(ConstraintBound.FromValue(value, false), ConstraintBound.PositiveInfinity)], allowsNull: false, hasIntervalObject: true),
            ComparisonOperator.GreaterThanOrEqual => new ConstraintDomain(
                [new ConstraintInterval(ConstraintBound.FromValue(value, true), ConstraintBound.PositiveInfinity)], allowsNull: false, hasIntervalObject: true),
            ComparisonOperator.LessThan => new ConstraintDomain(
                [new ConstraintInterval(ConstraintBound.NegativeInfinity, ConstraintBound.FromValue(value, false))], allowsNull: false, hasIntervalObject: true),
            ComparisonOperator.LessThanOrEqual => new ConstraintDomain(
                [new ConstraintInterval(ConstraintBound.NegativeInfinity, ConstraintBound.FromValue(value, true))], allowsNull: false, hasIntervalObject: true),
            _ => NotNull,
        };
    }

    public static ConstraintDomain FromBetween(object? low, object? high, bool isNot)
    {
        if (low is null && high is null)
        {
            return Contradiction;
        }

        if (low is null || high is null)
        {
            if (!isNot)
            {
                return Contradiction;
            }

            return low is null
                ? FromComparison(ComparisonOperator.GreaterThan, high, isNullSafe: false)
                : FromComparison(ComparisonOperator.LessThan, low, isNullSafe: false);
        }

        var interval = new ConstraintInterval(ConstraintBound.FromValue(low, true), ConstraintBound.FromValue(high, true));
        if (interval.IsEmpty)
        {
            return isNot ? NotNull.WithIntervalObject() : Contradiction;
        }

        var domain = new ConstraintDomain([interval], allowsNull: false, hasIntervalObject: true);
        return isNot ? domain.ComplementWithoutNull() : domain;
    }

    public static ConstraintDomain FromInList(IEnumerable<object?> values, bool isNot)
    {
        var intervals = new List<ConstraintInterval>();
        foreach (var v in values)
        {
            if (v is null)
            {
                if (isNot)
                {
                    return Contradiction;
                }

                continue;
            }

            var b = ConstraintBound.FromValue(v, true);
            intervals.Add(new ConstraintInterval(b, b));
        }

        var domain = intervals.Count == 0 ? Contradiction : new ConstraintDomain(intervals, allowsNull: false, hasIntervalObject: true);
        return isNot ? domain.ComplementWithoutNull() : domain;
    }

    public ConstraintDomain Intersect(ConstraintDomain other)
    {
        ArgumentNullException.ThrowIfNull(other);

        var result = new List<ConstraintInterval>();
        foreach (var a in _intervals)
        {
            foreach (var b in other._intervals)
            {
                var inter = a.Intersect(b);
                if (inter is not null)
                {
                    result.Add(inter);
                }
            }
        }

        return new ConstraintDomain(result, AllowsNull && other.AllowsNull, HasIntervalObject || other.HasIntervalObject);
    }

    public ConstraintDomain Union(ConstraintDomain other)
    {
        ArgumentNullException.ThrowIfNull(other);

        var combined = new List<ConstraintInterval>(_intervals.Count + other._intervals.Count);
        combined.AddRange(_intervals);
        combined.AddRange(other._intervals);
        var bothDescribed = (HasIntervalObject || _intervals.Count == 0) && (other.HasIntervalObject || other._intervals.Count == 0);
        return new ConstraintDomain(combined, AllowsNull || other.AllowsNull, bothDescribed && (HasIntervalObject || other.HasIntervalObject));
    }

    public ConstraintDomain ComplementWithoutNull() =>
        new(ComplementIntervals(), allowsNull: false, HasIntervalObject);

    public ConstraintDomain ComplementTwoValued() =>
        new(ComplementIntervals(), allowsNull: !AllowsNull, HasIntervalObject);

    private List<ConstraintInterval> ComplementIntervals()
    {
        if (_intervals.Count == 0)
        {
            return [ConstraintInterval.All];
        }

        var result = new List<ConstraintInterval>();
        var cursor = ConstraintBound.NegativeInfinity;

        foreach (var iv in _intervals)
        {
            if (!iv.Low.IsNegativeInfinity)
            {
                var upper = iv.Low with { IsInclusive = !iv.Low.IsInclusive };
                var gap = new ConstraintInterval(cursor, upper);
                if (!gap.IsEmpty)
                {
                    result.Add(gap);
                }
            }

            if (iv.High.IsPositiveInfinity)
            {
                return result;
            }

            cursor = iv.High with { IsInclusive = !iv.High.IsInclusive };
        }

        var tail = new ConstraintInterval(cursor, ConstraintBound.PositiveInfinity);
        if (!tail.IsEmpty)
        {
            result.Add(tail);
        }

        return result;
    }

    public bool Implies(ConstraintDomain target)
    {
        ArgumentNullException.ThrowIfNull(target);

        if (IsContradiction)
        {
            return true;
        }

        if (AllowsNull && !target.AllowsNull)
        {
            return false;
        }

        foreach (var iv in _intervals)
        {
            if (!target._intervals.Any(targetIv => targetIv.Contains(iv)))
            {
                return false;
            }
        }

        return true;
    }

    private static List<ConstraintInterval> NormalizeIntervals(List<ConstraintInterval> raw)
    {
        var nonEmpty = raw.Where(iv => !iv.IsEmpty).ToList();
        if (nonEmpty.Count == 0)
        {
            return [];
        }

        nonEmpty.Sort((a, b) =>
        {
            var cmp = a.Low.CompareTo(b.Low);
            if (cmp != 0)
            {
                return cmp;
            }

            return b.Low.IsInclusive.CompareTo(a.Low.IsInclusive);
        });

        var merged = new List<ConstraintInterval> { nonEmpty[0] };
        for (var i = 1; i < nonEmpty.Count; i++)
        {
            var prev = merged[^1];
            var cur = nonEmpty[i];
            if (prev.CanMergeWith(cur))
            {
                var highCmp = prev.High.CompareTo(cur.High);
                var tiedOrLower = highCmp < 0 ? cur.High : prev.High with { IsInclusive = prev.High.IsInclusive || cur.High.IsInclusive };
                var maxHigh = highCmp > 0 ? prev.High : tiedOrLower;
                merged[^1] = new ConstraintInterval(prev.Low, maxHigh);
            }
            else
            {
                merged.Add(cur);
            }
        }

        return merged;
    }
}
