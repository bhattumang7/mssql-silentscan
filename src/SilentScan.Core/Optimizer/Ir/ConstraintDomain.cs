using System.Globalization;
using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct ConstraintBound(
    decimal? NumericValue,
    string? StringValue,
    bool IsInclusive,
    bool IsNegativeInfinity,
    bool IsPositiveInfinity) : IComparable<ConstraintBound>
{
    public static readonly ConstraintBound NegativeInfinity = new(null, null, false, IsNegativeInfinity: true, IsPositiveInfinity: false);

    public static readonly ConstraintBound PositiveInfinity = new(null, null, false, IsNegativeInfinity: false, IsPositiveInfinity: true);

    public static ConstraintBound FromValue(object? value, bool isInclusive)
    {
        if (value is null)
        {
            return NegativeInfinity;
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

        if (NumericValue.HasValue && other.NumericValue.HasValue)
        {
            return NumericValue.Value.CompareTo(other.NumericValue.Value);
        }

        var leftStr = StringValue ?? NumericValue?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        var rightStr = other.StringValue ?? other.NumericValue?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        return string.Compare(leftStr, rightStr, StringComparison.OrdinalIgnoreCase);
    }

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
                return NotNull.WithIntervalObject();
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
