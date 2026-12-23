using System.Globalization;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed record HistogramKeyFunction(
    Func<WalkKey, WalkKey?> Apply,
    bool Increasing,
    bool Injective,
    bool Discrete,
    SqlType ColumnType);

internal sealed class FunctionIntervalTranslation
{
    private const uint Less = 1;
    private const uint Same = 2;
    private const uint Greater = 4;

    private enum Status
    {
        Continue,
        Stop,
        Failed,
    }

    private readonly record struct Position(int Index, double Fraction);

    private readonly WalkHistogram _hist;
    private readonly HistogramKeyFunction _function;
    private readonly int _compatibilityLevel;
    private readonly EngineHistogramIntervalFilter.IntervalBuilder _builder = new();
    private int _startIndex;

    private FunctionIntervalTranslation(WalkHistogram hist, HistogramKeyFunction function, int compatibilityLevel)
    {
        _hist = hist;
        _function = function;
        _compatibilityLevel = compatibilityLevel;
    }

    private bool Compat170 => _compatibilityLevel >= 170;

    public static bool TryTranslate(
        WalkHistogram hist,
        HistogramKeyFunction function,
        IReadOnlyList<IntervalElement> elements,
        int compatibilityLevel,
        out List<EngineHistogramIntervalFilter.Boundary>? boundaries) =>
        new FunctionIntervalTranslation(hist, function, compatibilityLevel).Translate(elements, out boundaries);

    private bool Translate(IReadOnlyList<IntervalElement> elements, out List<EngineHistogramIntervalFilter.Boundary>? boundaries)
    {
        boundaries = null;
        if (elements.Count == 0)
        {
            boundaries = [];
            return true;
        }

        if (_function.Apply(_hist.MinKey) is not { } atMinimum || _function.Apply(_hist.LastKey) is not { } atLast)
        {
            return false;
        }

        var minIncluded = _hist.MinDensity > 0.0 && _hist.MinDistinct > 0.0;
        if (IsEmptyOutsideTheKeys(elements, atMinimum, atLast, minIncluded))
        {
            return true;
        }

        var seenAbove = false;
        var open = true;
        var count = _hist.Steps.Length;
        var direction = _function.Increasing ? 1 : -1;
        for (var i = _function.Increasing ? 0 : elements.Count - 1; i >= 0 && i < elements.Count; i += direction)
        {
            if (Compat170 ? _startIndex > count : _startIndex >= count)
            {
                break;
            }

            var code = elements[i].Code;
            if (code == 0)
            {
                open = false;
                continue;
            }

            if (code == 7)
            {
                continue;
            }

            if (!_function.Increasing)
            {
                code = Reversed(code);
            }

            var value = new WalkKey(elements[i].Value, 0);
            var openAfter = ((code >> 2) & 1) == 1;
            var retried = false;
            if (!seenAbove)
            {
                var againstMinimum = InSourceOrder(Compare(value, atMinimum));
                if (againstMinimum == Less)
                {
                    open = openAfter;
                    continue;
                }

                if (againstMinimum == Same)
                {
                    if (code == 1 || code == 6 || (code is 2 or 3 or 4 && !minIncluded))
                    {
                        open = openAfter;
                        continue;
                    }

                    var atMinimumCode = code & ~1;
                    if (Compat170 && atMinimumCode == 4 && InSourceOrder(Compare(value, atLast)) != Less)
                    {
                        open = false;
                        continue;
                    }

                    var first = Boundaries(value, atMinimumCode, true);
                    if (first == Status.Failed || (first == Status.Stop && !Compat170))
                    {
                        return false;
                    }

                    if (first == Status.Continue)
                    {
                        open = openAfter;
                        continue;
                    }

                    retried = true;
                }
                else if (_compatibilityLevel >= 140)
                {
                    var againstLast = InSourceOrder(Compare(value, atLast));
                    if (againstLast != Less && (againstLast != Same || code == 4))
                    {
                        continue;
                    }
                }

                seenAbove = !retried;
            }

            var status = Boundaries(value, code, false);
            if (status == Status.Failed)
            {
                return false;
            }

            if (status == Status.Stop)
            {
                break;
            }

            open = openAfter;
        }

        boundaries = EngineHistogramIntervalFilter.Close(_hist, _builder, open);
        return true;
    }

    private bool IsEmptyOutsideTheKeys(IReadOnlyList<IntervalElement> elements, WalkKey atMinimum, WalkKey atLast, bool minIncluded)
    {
        var first = elements[0];
        var last = elements[^1];
        IntervalElement? lower = (first.Code & 1) == 0 ? first : null;
        IntervalElement? upper = (last.Code & 4) == 0 ? last : null;
        var lowerInclusive = lower is { } low && ((low.Code >> 1) & 1) == 1;
        var upperInclusive = upper is { } high && ((high.Code >> 1) & 1) == 1;
        if (_function.Increasing)
        {
            var upperMask = upperInclusive && minIncluded ? Greater : Greater | Same;
            var lowerMask = lowerInclusive ? Less : Less | Same;
            return (lower is { } from && (lowerMask & Compare(atLast, new WalkKey(from.Value, 0))) != 0)
                || (upper is { } to && (upperMask & Compare(atMinimum, new WalkKey(to.Value, 0))) != 0);
        }

        var minimumMask = lowerInclusive && minIncluded ? Less : Less | Same;
        var lastMask = upperInclusive ? Greater : Greater | Same;
        return (upper is { } ceiling && (lastMask & Compare(atLast, new WalkKey(ceiling.Value, 0))) != 0)
            || (lower is { } floor && (minimumMask & Compare(atMinimum, new WalkKey(floor.Value, 0))) != 0);
    }

    private Status Boundaries(WalkKey value, int code, bool atMinimum)
    {
        var (low, high) = (code, 0);
        if (!_function.Injective)
        {
            (low, high) = code switch
            {
                1 => (1, 0),
                2 => (6, 3),
                3 => (atMinimum ? 6 : 0, 3),
                4 => (0, 4),
                5 => (atMinimum ? 0 : 1, 4),
                6 => (6, 0),
                _ => (0, 0),
            };
        }

        var status = Find(value, atMinimum, low != 0, high != 0, out var first, out var second);
        if (status != Status.Continue)
        {
            return status;
        }

        if (first is { } lower && !Add(lower, low))
        {
            return Status.Failed;
        }

        if (second is { } upper && !Add(upper, high))
        {
            return Status.Failed;
        }

        return Status.Continue;
    }

    private bool Add(Position position, int code)
    {
        var (index, fraction) = position;
        WalkKey key;
        if (fraction != 1.0 && index > 0)
        {
            var step = _hist.Steps[index - 1];
            if (ReverseInterpolate(_hist.Boundary(index - 1), _hist.Boundary(index), fraction, fraction * step.DistinctUpper) is not { } found)
            {
                return false;
            }

            key = found;
        }
        else
        {
            key = _hist.Boundary(index);
        }

        if (index != 0)
        {
            _startIndex = index - 1;
        }

        if (fraction < 1.0 && Compare(key, _hist.Boundary(index)) != Less)
        {
            fraction = 1.0;
        }

        var startsRegion = index == 0 ? (code & 1) != 0 && (code & 2) != 0 : (code & 1) != 0;
        if (_builder.Latest is null && _builder.List.Count == 0 && startsRegion)
        {
            _builder.Enqueue(new EngineHistogramIntervalFilter.Boundary(_hist.MinKey, 0, 1.0, 6));
        }

        _builder.Enqueue(new EngineHistogramIntervalFilter.Boundary(key, index, fraction, code));
        return true;
    }

    private Status Find(WalkKey value, bool atMinimum, bool wantLower, bool wantUpper, out Position? lower, out Position? upper)
    {
        lower = null;
        upper = null;
        var count = _hist.Steps.Length;
        if (!(atMinimum && Compat170) && count <= _startIndex)
        {
            return Status.Stop;
        }

        var found = false;
        var index = 0;
        var upperIndex = 0;
        var fraction = 1.0;
        if (atMinimum)
        {
            found = true;
        }
        else
        {
            var status = Search(value, out index, out upperIndex, out fraction, out found);
            if (status != Status.Continue)
            {
                return status;
            }
        }

        var several = !_function.Injective && found;
        WalkKey? before = null;
        WalkKey? after = null;
        if (several && wantLower)
        {
            while (index > 0)
            {
                if (_function.Apply(_hist.Boundary(index - 1)) is not { } previous)
                {
                    return Status.Failed;
                }

                before = previous;
                if (Compare(previous, value) != Same)
                {
                    break;
                }

                index--;
            }
        }

        if (several && wantUpper)
        {
            while (upperIndex < count)
            {
                if (_function.Apply(_hist.Boundary(upperIndex + 1)) is not { } next)
                {
                    return Status.Failed;
                }

                after = next;
                if (Compare(next, value) != Same)
                {
                    break;
                }

                upperIndex++;
            }

            upperIndex++;
        }

        var widens = !_function.Injective && _function.Discrete;
        if (wantLower)
        {
            var (at, share) = (index, fraction);
            if (widens && at > 0)
            {
                var half = HalfWidth(false, value, several, before, at);
                share = Math.Max(0.0, EngineHistogramJoinWalk.Clamp(share - half));
            }

            lower = share <= 0.0 ? new Position(at - 1, 1.0) : new Position(at, share);
        }

        if (wantUpper)
        {
            if (upperIndex > count)
            {
                upper = new Position(count, 1.0);
                return Status.Continue;
            }

            var share = several ? 0.0 : fraction;
            if (widens)
            {
                var half = HalfWidth(true, value, several, after, index);
                share = Math.Min(1.0, EngineHistogramJoinWalk.Clamp(half + share));
            }

            upper = share <= 0.0 ? new Position(upperIndex - 1, 1.0) : new Position(upperIndex, share);
        }

        return Status.Continue;
    }

    private Status Search(WalkKey value, out int index, out int upperIndex, out double fraction, out bool found)
    {
        index = 0;
        upperIndex = 0;
        fraction = 1.0;
        found = false;
        var count = _hist.Steps.Length;
        var goesLower = _function.Increasing ? Less : Greater;
        if (_function.Apply(_hist.Boundary(count)) is not { } atLast)
        {
            return Status.Failed;
        }

        var high = count - 1;
        var low = _startIndex;
        var againstLast = Compare(value, atLast);
        if (againstLast == Same)
        {
            found = true;
            low = high;
        }
        else if (againstLast != goesLower)
        {
            return Status.Stop;
        }

        while (low < high)
        {
            var middle = (high + low) >> 1;
            if (_function.Apply(_hist.Steps[middle].Key) is not { } probe)
            {
                return Status.Failed;
            }

            var against = Compare(value, probe);
            if (against == Same)
            {
                low = middle;
                high = middle;
                found = true;
            }
            else if (against == goesLower)
            {
                high = middle;
            }
            else
            {
                low = middle + 1;
            }
        }

        index = low + 1;
        upperIndex = high + 1;
        if (found)
        {
            return Status.Continue;
        }

        if (_function.Apply(_hist.Boundary(_function.Increasing ? high : high + 1)) is not { } smaller
            || _function.Apply(_hist.Boundary(_function.Increasing ? high + 1 : high)) is not { } larger)
        {
            fraction = 0.5;
            return Status.Continue;
        }

        var ratio = EngineHistogramIntervalFilter.Interpolate(value, smaller, larger);
        fraction = _function.Increasing ? ratio : EngineHistogramJoinWalk.Clamp(1.0 - ratio);
        return Status.Continue;
    }

    private double HalfWidth(bool forUpper, WalkKey value, bool several, WalkKey? neighbor, int index)
    {
        WalkKey? smaller;
        WalkKey? larger;
        if (several)
        {
            var neighborIsSmaller = forUpper != _function.Increasing;
            smaller = neighborIsSmaller ? neighbor : value;
            larger = neighborIsSmaller ? value : neighbor;
        }
        else
        {
            if (index <= 0)
            {
                return 0.0;
            }

            var previous = _function.Apply(_hist.Boundary(index - 1));
            var current = _function.Apply(_hist.Boundary(index));
            if (previous is null || current is null)
            {
                return 0.0;
            }

            smaller = _function.Increasing ? previous : current;
            larger = _function.Increasing ? current : previous;
        }

        if (smaller is not { } from || larger is not { } to)
        {
            return 0.0;
        }

        var (start, end) = (ToDouble(from.Value), ToDouble(to.Value));
        return (end > start ? EngineHistogramJoinWalk.Clamp(1.0 / EngineHistogramJoinWalk.Clamp(end - start)) : 1.0) / 2.0;
    }

    private WalkKey? ReverseInterpolate(WalkKey low, WalkKey high, double fraction, double distinct)
    {
        if (_function.ColumnType.Category == SqlTypeCategory.BigInt)
        {
            var from = Convert.ToInt64(low.Value, CultureInfo.InvariantCulture);
            var to = Convert.ToInt64(high.Value, CultureInfo.InvariantCulture);
            var moved = from + (long)((-(double)from * fraction) + ((double)to * fraction));
            return new WalkKey(Math.Min(Math.Max(moved, from + 1), to), 0);
        }

        var discrete = _hist.Discrete;
        if (fraction <= 0.0 && !discrete)
        {
            return null;
        }

        if (fraction >= 1.0)
        {
            return high;
        }

        var start = ToDouble(low.Value);
        var end = ToDouble(high.Value);
        if (start == end)
        {
            return high;
        }

        var share = Math.Max(fraction, 0.0);
        var delta = EngineHistogramJoinWalk.Clamp(EngineHistogramJoinWalk.Clamp(end - start) * share);
        if (discrete)
        {
            delta = Math.Max(delta, Math.Ceiling(distinct));
        }

        var target = Math.Min(EngineHistogramJoinWalk.Clamp(start + delta), end);
        if (ColumnKey(target, low.Value) is not { } result)
        {
            return null;
        }

        if (Compare(result, low) != Greater)
        {
            if (discrete)
            {
                if (ColumnKey(target + 1.0, low.Value) is not { } next)
                {
                    return null;
                }

                result = next;
            }
            else
            {
                do
                {
                    share = EngineHistogramJoinWalk.Clamp(2.0 * share);
                    if (share > 1.0
                        || ColumnKey(start + EngineHistogramJoinWalk.Clamp(share * (end - start)), low.Value) is not { } wider)
                    {
                        return null;
                    }

                    result = wider;
                }
                while (Compare(result, low) != Greater);
            }
        }

        if (Compare(result, high) == Greater)
        {
            return high;
        }

        return Compare(result, low) == Less ? low : result;
    }

    private WalkKey? ColumnKey(double number, object like)
    {
        switch (like)
        {
            case byte or short or int or long:
                return new WalkKey(Convert.ChangeType((long)Math.Truncate(number), like.GetType(), CultureInfo.InvariantCulture), 0);
            case decimal when Math.Abs(number) < (double)decimal.MaxValue:
                var scale = _function.ColumnType.Category is SqlTypeCategory.Money or SqlTypeCategory.SmallMoney
                    ? 4
                    : _function.ColumnType.Scale ?? 0;
                return new WalkKey(Math.Round((decimal)number, Math.Clamp(scale, 0, 28), MidpointRounding.AwayFromZero), 0);
            case double or float:
                return new WalkKey(number, 0);
            case DateTime:
                var ticks = number * TimeSpan.TicksPerDay;
                if (!(ticks >= 0.0 && ticks < DateTime.MaxValue.Ticks))
                {
                    return null;
                }

                var moment = new DateTime((long)Math.Round(ticks));
                return new WalkKey(_function.ColumnType.Category == SqlTypeCategory.Date ? moment.Date : moment, 0);
            case TimeSpan:
                return new WalkKey(TimeSpan.FromTicks((long)Math.Round(number * TimeSpan.TicksPerDay)), 0);
            default:
                return null;
        }
    }

    private uint InSourceOrder(uint comparison) => _function.Increasing ? comparison : Mirrored(comparison);

    private static uint Mirrored(uint comparison) => comparison switch
    {
        Less => Greater,
        Greater => Less,
        _ => comparison,
    };

    private static int Reversed(int code) => ((code & 1) << 2) | (code & 2) | ((code >> 2) & 1);

    private static uint Compare(WalkKey left, WalkKey right)
    {
        var order = left.CompareTo(right);
        return order < 0 ? Less : order > 0 ? Greater : Same;
    }

    private static double ToDouble(object value) => value switch
    {
        DateTime moment => (double)moment.Ticks / TimeSpan.TicksPerDay,
        TimeSpan time => (double)time.Ticks / TimeSpan.TicksPerDay,
        _ => Convert.ToDouble(value, CultureInfo.InvariantCulture),
    };
}
