namespace SilentScan.Core.Predicates;

internal sealed record ValueInterval(IFilterValue? Low, bool LowClosed, IFilterValue? High, bool HighClosed)
{
    public bool IsPoint => Low is not null && High is not null && LowClosed && HighClosed && Low.SameAs(High) == true;

    public int LowSide => LowClosed ? -1 : 1;

    public int HighSide => HighClosed ? 1 : -1;
}

internal sealed class ValueSet
{
    private ValueSet(IReadOnlyList<ValueInterval> intervals) => Intervals = intervals;

    public static ValueSet Empty { get; } = new([]);

    public static ValueSet Full { get; } = new([new ValueInterval(null, false, null, false)]);

    public IReadOnlyList<ValueInterval> Intervals { get; }

    public bool IsEmpty => Intervals.Count == 0;

    public bool IsFull => Intervals is [{ Low: null, High: null }];

    public static ValueSet Point(IFilterValue value) => new([new ValueInterval(value, true, value, true)]);

    public static ValueSet Below(IFilterValue value, bool closed) => new([new ValueInterval(null, false, value, closed)]);

    public static ValueSet Above(IFilterValue value, bool closed) => new([new ValueInterval(value, closed, null, false)]);

    public static ValueSet Except(IFilterValue value) =>
        new([new ValueInterval(null, false, value, false), new ValueInterval(value, false, null, false)]);

    public ValueSet? IntersectWith(ValueSet other)
    {
        var result = new List<ValueInterval>();
        foreach (var left in Intervals)
        {
            foreach (var right in other.Intervals)
            {
                var (known, interval) = IntervalAlgebra.Intersect(left, right);
                if (!known)
                {
                    return null;
                }

                if (interval is not null)
                {
                    result.Add(interval);
                }
            }
        }

        return new ValueSet(IntervalAlgebra.Merge(result));
    }

    public ValueSet UnionWith(ValueSet other) => new(IntervalAlgebra.Merge([.. Intervals, .. other.Intervals]));

    public bool? IsSubsetOf(ValueSet other)
    {
        var overall = (bool?)true;
        foreach (var inner in Intervals)
        {
            var covered = IntervalAlgebra.CoveredByAny(other.Intervals, inner);
            if (covered == false)
            {
                return false;
            }

            if (covered is null)
            {
                overall = null;
            }
        }

        return overall;
    }
}

internal static class IntervalAlgebra
{
    public static (bool Known, ValueInterval? Interval) Intersect(ValueInterval left, ValueInterval right)
    {
        if (left.IsPoint && right.IsPoint)
        {
            return left.Low!.SameAs(right.Low!) switch
            {
                true => (true, left),
                false => (true, null),
                null => (false, null),
            };
        }

        var lower = LargerLow(left, right);
        var upper = SmallerHigh(left, right);
        if (lower is null || upper is null)
        {
            return (false, null);
        }

        var (low, lowClosed) = lower.Value;
        var (high, highClosed) = upper.Value;
        if (low is null || high is null)
        {
            return (true, new ValueInterval(low, lowClosed, high, highClosed));
        }

        var order = ComparePositions(low, lowClosed ? -1 : 1, high, highClosed ? 1 : -1);
        if (order is null)
        {
            return (false, null);
        }

        return (true, order < 0 ? new ValueInterval(low, lowClosed, high, highClosed) : null);
    }

    public static bool? CoveredByAny(IReadOnlyList<ValueInterval> outers, ValueInterval inner)
    {
        var overall = (bool?)false;
        foreach (var outer in outers)
        {
            var covered = Contains(outer, inner);
            if (covered == true)
            {
                return true;
            }

            if (covered is null)
            {
                overall = null;
            }
        }

        return overall;
    }

    public static List<ValueInterval> Merge(IReadOnlyList<ValueInterval> intervals)
    {
        var pending = new List<ValueInterval>(intervals);
        var merged = true;
        while (merged)
        {
            merged = TryMergeOnePair(pending);
        }

        return pending;
    }

    private static bool TryMergeOnePair(List<ValueInterval> pending)
    {
        for (var i = 0; i < pending.Count; i++)
        {
            for (var j = i + 1; j < pending.Count; j++)
            {
                if (Touches(pending[i], pending[j]) != true || Combine(pending[i], pending[j]) is not { } combined)
                {
                    continue;
                }

                pending[i] = combined;
                pending.RemoveAt(j);
                return true;
            }
        }

        return false;
    }

    private static ValueInterval? Combine(ValueInterval left, ValueInterval right)
    {
        var low = SmallerLowBound(left, right);
        var high = LargerHighBound(left, right);
        if (low is null || high is null)
        {
            return null;
        }

        return new ValueInterval(low.Value.Value, low.Value.Closed, high.Value.Value, high.Value.Closed);
    }

    private static (IFilterValue? Value, bool Closed)? SmallerLowBound(ValueInterval left, ValueInterval right)
    {
        if (left.Low is null || right.Low is null)
        {
            return (null, false);
        }

        var order = ComparePositions(left.Low, left.LowSide, right.Low, right.LowSide);
        if (order is null)
        {
            return null;
        }

        return order <= 0 ? (left.Low, left.LowClosed) : (right.Low, right.LowClosed);
    }

    private static (IFilterValue? Value, bool Closed)? LargerHighBound(ValueInterval left, ValueInterval right)
    {
        if (left.High is null || right.High is null)
        {
            return (null, false);
        }

        var order = ComparePositions(left.High, left.HighSide, right.High, right.HighSide);
        if (order is null)
        {
            return null;
        }

        return order >= 0 ? (left.High, left.HighClosed) : (right.High, right.HighClosed);
    }

    private static bool? Touches(ValueInterval left, ValueInterval right)
    {
        if (left.IsPoint && right.IsPoint)
        {
            return left.Low!.SameAs(right.Low!);
        }

        var leftFirst = Separated(left, right);
        var rightFirst = Separated(right, left);
        if (leftFirst == true || rightFirst == true)
        {
            return false;
        }

        return leftFirst == false && rightFirst == false ? true : null;
    }

    private static bool? Separated(ValueInterval first, ValueInterval second)
    {
        if (first.High is null || second.Low is null)
        {
            return false;
        }

        var order = ComparePositions(first.High, first.HighSide, second.Low, second.LowSide);
        return order is null ? null : order < 0;
    }

    private static bool? Contains(ValueInterval outer, ValueInterval inner)
    {
        if (outer.IsPoint && inner.IsPoint)
        {
            return outer.Low!.SameAs(inner.Low!);
        }

        if (outer.IsPoint)
        {
            return false;
        }

        return And(LowerCovered(outer, inner), UpperCovered(outer, inner));
    }

    private static bool? LowerCovered(ValueInterval outer, ValueInterval inner)
    {
        if (outer.Low is null)
        {
            return true;
        }

        if (inner.Low is null)
        {
            return false;
        }

        var order = ComparePositions(inner.Low, inner.LowSide, outer.Low, outer.LowSide);
        return order is null ? null : order >= 0;
    }

    private static bool? UpperCovered(ValueInterval outer, ValueInterval inner)
    {
        if (outer.High is null)
        {
            return true;
        }

        if (inner.High is null)
        {
            return false;
        }

        var order = ComparePositions(inner.High, inner.HighSide, outer.High, outer.HighSide);
        return order is null ? null : order <= 0;
    }

    private static bool? And(bool? left, bool? right)
    {
        if (left == false || right == false)
        {
            return false;
        }

        return left == true && right == true ? true : null;
    }

    private static (IFilterValue? Value, bool Closed)? LargerLow(ValueInterval left, ValueInterval right)
    {
        if (left.Low is null)
        {
            return (right.Low, right.LowClosed);
        }

        if (right.Low is null)
        {
            return (left.Low, left.LowClosed);
        }

        var order = ComparePositions(left.Low, left.LowSide, right.Low, right.LowSide);
        if (order is null)
        {
            return null;
        }

        return order >= 0 ? (left.Low, left.LowClosed) : (right.Low, right.LowClosed);
    }

    private static (IFilterValue? Value, bool Closed)? SmallerHigh(ValueInterval left, ValueInterval right)
    {
        if (left.High is null)
        {
            return (right.High, right.HighClosed);
        }

        if (right.High is null)
        {
            return (left.High, left.HighClosed);
        }

        var order = ComparePositions(left.High, left.HighSide, right.High, right.HighSide);
        if (order is null)
        {
            return null;
        }

        return order <= 0 ? (left.High, left.HighClosed) : (right.High, right.HighClosed);
    }

    private static int? ComparePositions(IFilterValue first, int firstSide, IFilterValue second, int secondSide)
    {
        var order = first.Order(second);
        if (order is null)
        {
            return null;
        }

        return order != 0 ? order : firstSide.CompareTo(secondSide);
    }
}
