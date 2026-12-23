using System.Globalization;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal readonly record struct IntervalElement(object Value, int Code);

internal static class EngineHistogramIntervalFilter
{
    public const int LessThan = 1;
    public const int Equal = 2;
    public const int LessThanOrEqual = 3;
    public const int GreaterThan = 4;
    public const int NotEqual = 5;
    public const int GreaterThanOrEqual = 6;
    private const int NoValues = 0;
    private const int AllValues = 7;

    internal sealed class Boundary(WalkKey value, int index, double fraction, int kind)
    {
        public WalkKey Value { get; } = value;

        public int Index { get; } = index;

        public double Fraction { get; } = fraction;

        public int Kind { get; } = kind;

        public Boundary WithKind(int newKind) => new(Value, Index, Fraction, newKind);
    }

    internal sealed class IntervalBuilder
    {
        public List<Boundary> List { get; } = [];

        public Boundary? Latest { get; private set; }

        public void Flush()
        {
            if (Latest is not null)
            {
                List.Add(Latest);
            }

            Latest = null;
        }

        public void Enqueue(Boundary incoming)
        {
            if (Latest is null)
            {
                Latest = incoming;
                return;
            }

            if (CompareBoundaries(Latest, incoming) == 1)
            {
                List.Add(Latest);
                Latest = incoming;
                return;
            }

            var latestKind = (uint)Latest.Kind;
            var kind = (uint)incoming.Kind;
            switch (latestKind)
            {
                case 6:
                    Latest = kind == 1 ? null : Latest.WithKind(kind - 2 < 2 ? 2 : 4);
                    break;
                case 2:
                    if (((kind - 4) & 0xfffffffd) == 0)
                    {
                        Latest = Latest.WithKind(6);
                    }

                    break;
                case 1:
                    if (kind == 6)
                    {
                        Latest = null;
                    }
                    else
                    {
                        Latest = Latest.WithKind(kind == 2 ? 3 : 5);
                    }

                    break;
                case 3:
                    if (((kind - 4) & 0xfffffffd) == 0)
                    {
                        Latest = null;
                    }

                    break;
                case 4:
                    if (kind - 1 <= 2)
                    {
                        Latest = null;
                    }

                    break;
                case 5:
                    if (kind - 1 <= 2)
                    {
                        Latest = Latest.WithKind(1);
                    }

                    break;
                default:
                    if (kind == 0)
                    {
                        Latest = null;
                    }
                    else if (latestKind != kind)
                    {
                        Latest = Latest.WithKind((int)kind);
                    }

                    break;
            }
        }

        public List<Boundary>? FinalizeBoundaries()
        {
            Flush();
            return List.Count > 0 ? List : null;
        }
    }

    private enum KeyFamily
    {
        SortOrderText,
        Whole,
        Number,
        Moment,
        TimeOfDay,
    }

    private sealed class PlannedSteps
    {
        public double Sum { get; set; }

        public double Last { get; set; }

        public List<(WalkKey? Value, bool IncludePoint, double Width)> Pending { get; } = [];

        public void Reset()
        {
            Sum = 0.0;
            Last = 0.0;
            Pending.Clear();
        }
    }

    private sealed class Output
    {
        public (WalkKey Key, double Density, double Distinct, double Upper)? Min { get; set; }

        public List<WalkStep> Steps { get; } = [];
    }

    public static bool TryFilter(
        WalkHistogram hist,
        IReadOnlyList<IntervalElement> elements,
        bool nullIncluded,
        int compatibilityLevel,
        out WalkHistogram? result)
    {
        result = null;
        if (FamilyOf(hist) is not { } family)
        {
            return false;
        }

        foreach (var element in elements)
        {
            if (!BelongsTo(element.Value, family, hist))
            {
                return false;
            }

            if (element.Code is < 0 or > AllValues)
            {
                return false;
            }
        }

        if (hist.IsEmpty)
        {
            result = nullIncluded ? hist : hist.WithoutNulls();
            return true;
        }

        return TryTruncate(hist, Translate(hist, elements, compatibilityLevel), nullIncluded, out result);
    }

    public static bool TryTruncate(WalkHistogram hist, List<Boundary>? boundaries, bool nullIncluded, out WalkHistogram? result)
    {
        result = null;
        if (boundaries is { Count: 0 })
        {
            result = nullIncluded ? hist : hist.WithoutNulls();
            return true;
        }

        var output = new Output();
        if (boundaries is not null)
        {
            Truncate(hist, boundaries, output);
        }

        var (nullDensity, nullDistinct, nullDistinctUpper) = nullIncluded
            ? (hist.NullDensity, hist.NullDistinct, hist.NullDistinctUpper)
            : (0.0, 0.0, 0.0);
        if (output.Min is null)
        {
            if (output.Steps.Count > 0)
            {
                return false;
            }

            result = new WalkHistogram(hist.MinKey, 0.0, 0.0, 0.0, [], nullDensity, nullDistinct, nullDistinctUpper, hist.Kind, hist.Discrete);
            return true;
        }

        var min = output.Min.Value;
        result = new WalkHistogram(min.Key, min.Density, min.Distinct, min.Upper, output.Steps.ToArray(), nullDensity, nullDistinct, nullDistinctUpper, hist.Kind, hist.Discrete);
        return true;
    }

    public static bool TryOverlapSelectivity(
        WalkHistogram inner,
        WalkHistogram outer,
        int compatibilityLevel,
        out double selectivity)
    {
        selectivity = 0.0;
        if (inner.IsEmpty)
        {
            selectivity = 1.0;
            return true;
        }

        if (outer.IsEmpty)
        {
            return true;
        }

        if (inner.TotalRows <= 0.0)
        {
            selectivity = 1.0;
            return true;
        }

        if (FamilyOf(inner) is not { } family
            || FamilyOf(outer) != family
            || !BelongsTo(outer.MinKey.Value, family, inner))
        {
            return false;
        }

        IntervalElement[] elements =
        [
            new(outer.MinKey.Value, GreaterThanOrEqual),
            new(outer.LastKey.Value, LessThanOrEqual),
        ];
        var boundaries = Translate(inner, elements, compatibilityLevel);
        if (boundaries is { Count: 0 })
        {
            selectivity = 1.0;
            return true;
        }

        if (boundaries is null)
        {
            selectivity = 0.0;
            return true;
        }

        if (!TryIntervalRows(inner, boundaries, out var rows))
        {
            return false;
        }

        var ratio = EngineHistogramJoinWalk.Clamp(rows / inner.TotalRows);
        selectivity = ratio <= 0.0 ? 0.0 : Math.Min(ratio, 1.0);
        return true;
    }

    private static bool TryIntervalRows(WalkHistogram hist, List<Boundary> boundaries, out double rows)
    {
        rows = 0.0;
        var first = boundaries[0];
        var last = boundaries[^1];
        var count = hist.Steps.Length;
        if (count < first.Index || count < last.Index)
        {
            return false;
        }

        if (boundaries.Count == 1)
        {
            if ((first.Kind & 2) == 0)
            {
                rows = 0.0;
            }
            else if (first.Index == 0)
            {
                rows = EngineHistogramJoinWalk.Clamp(hist.MinDensity * hist.MinDistinct);
            }
            else
            {
                rows = SingletonStepRows(hist.Steps[first.Index - 1]);
            }

            return true;
        }

        if (first.Index == 0 && last.Index == 0)
        {
            return false;
        }

        var lowFraction = first.Fraction;
        if (first.Index != 0 && (first.Kind & 2) != 0 && hist.Discrete && hist.Kind == WalkKeyKind.Numeric)
        {
            var width = ToDouble(hist.Boundary(first.Index)) - ToDouble(hist.Boundary(first.Index - 1));
            var step = 1.0;
            if (ToDouble(hist.Boundary(first.Index - 1)) < ToDouble(hist.Boundary(first.Index)))
            {
                step = EngineHistogramJoinWalk.Clamp(1.0 / EngineHistogramJoinWalk.Clamp(width));
            }

            var moved = EngineHistogramJoinWalk.Clamp(lowFraction - step);
            lowFraction = moved < 0.0 ? 0.0 : moved;
        }

        var highFraction = last.Fraction;
        if (last.Index != 0 && (last.Kind & 2) == 0)
        {
            highFraction = SubtractSingletonWidth(hist, highFraction, last.Index - 1);
        }

        if (first.Index == last.Index)
        {
            var only = hist.Steps[first.Index - 1];
            rows = highFraction <= lowFraction
                ? SingletonStepRows(only)
                : EngineHistogramJoinWalk.Clamp(EngineHistogramJoinWalk.Clamp(highFraction - lowFraction) * only.Rows);
            return true;
        }

        double sum;
        if (first.Index == 0)
        {
            sum = (first.Kind & 2) == 0 ? 0.0 : EngineHistogramJoinWalk.Clamp(hist.MinDensity * hist.MinDistinct);
        }
        else
        {
            var lowStep = hist.Steps[first.Index - 1];
            sum = EngineHistogramJoinWalk.Clamp(EngineHistogramJoinWalk.Clamp(1.0 - lowFraction) * lowStep.Rows);
        }

        for (var i = first.Index; i < last.Index - 1; i++)
        {
            sum = EngineHistogramJoinWalk.Clamp(sum + hist.Steps[i].Rows);
        }

        var highPart = EngineHistogramJoinWalk.Clamp(highFraction * hist.Steps[last.Index - 1].Rows);
        rows = EngineHistogramJoinWalk.Clamp(highPart + sum);
        return true;
    }

    private static double SingletonStepRows(WalkStep step)
    {
        if (1.0 > step.Distinct)
        {
            return step.Rows;
        }

        return step.Distinct <= 0.0 ? 0.0 : EngineHistogramJoinWalk.Clamp(step.Rows / step.Distinct);
    }

    private static List<Boundary>? Translate(
        WalkHistogram hist,
        IReadOnlyList<IntervalElement> elements,
        int compatibilityLevel)
    {
        if (elements.Count == 0)
        {
            return [];
        }

        var last = elements[^1];
        var first = elements[0];
        IntervalElement? upper = (last.Code & 4) == 0 ? last : null;
        IntervalElement? lower = (first.Code & 1) == 0 ? first : null;
        var upperInclusive = upper is { } u && ((u.Code >> 1) & 1) == 1;
        var lowerInclusive = lower is { } l && ((l.Code >> 1) & 1) == 1;
        var upperMask = 4u;
        var minIncluded = hist.MinDensity > 0.0 && hist.MinDistinct > 0.0;
        if (!upperInclusive || !minIncluded)
        {
            upperMask |= 2u;
        }

        var lowerMask = lowerInclusive ? 1u : 3u;
        if (lower is { } lowBound && (lowerMask & Compare(hist.LastKey, Key(lowBound.Value))) != 0)
        {
            return null;
        }

        if (upper is { } highBound && (upperMask & Compare(hist.MinKey, Key(highBound.Value))) != 0)
        {
            return null;
        }

        var builder = new IntervalBuilder();
        var startIndex = 0;
        var seenAbove = false;
        var open = true;
        var compat170 = compatibilityLevel >= 170;
        foreach (var element in elements)
        {
            if (compat170 ? startIndex > hist.Steps.Length : startIndex >= hist.Steps.Length)
            {
                break;
            }

            if (element.Code == AllValues)
            {
                continue;
            }

            if (element.Code == NoValues)
            {
                open = false;
                continue;
            }

            var key = Key(element.Value);
            var openAfter = ((element.Code >> 2) & 1) == 1;
            if (!seenAbove)
            {
                var againstMin = Compare(key, hist.MinKey);
                if (againstMin == 1)
                {
                    open = openAfter;
                    continue;
                }

                if (againstMin == 2)
                {
                    var minEmpty = !minIncluded;
                    var ignoredAtMin = element.Code == LessThan
                        || element.Code == GreaterThanOrEqual
                        || (element.Code is 2 or LessThanOrEqual && minEmpty)
                        || (element.Code == GreaterThan && minEmpty);
                    if (ignoredAtMin)
                    {
                        open = openAfter;
                        continue;
                    }

                    var atMinCode = element.Code & ~1;
                    if (compat170 && atMinCode == GreaterThan && Compare(key, hist.LastKey) != 1)
                    {
                        open = false;
                        continue;
                    }

                    builder.Enqueue(new Boundary(hist.MinKey, 0, 1.0, atMinCode));
                    open = openAfter;
                    continue;
                }

                if (compatibilityLevel > 139)
                {
                    var againstLast = Compare(key, hist.LastKey);
                    if (againstLast != 1 && (againstLast != 2 || element.Code == GreaterThan))
                    {
                        continue;
                    }
                }

                seenAbove = true;
            }

            if (!TryLocate(hist, key, startIndex, out var index, out var fraction))
            {
                break;
            }

            if (index != 0)
            {
                startIndex = index - 1;
            }

            var boundaryValue = fraction == 1.0 ? (index == 0 ? hist.MinKey : hist.Steps[index - 1].Key) : key;
            var startsRegion = index == 0 ? ((element.Code & 1) != 0 && (element.Code & 2) != 0) : (element.Code & 1) != 0;
            if (builder.Latest is null && builder.List.Count == 0 && startsRegion)
            {
                builder.Enqueue(new Boundary(hist.MinKey, 0, 1.0, 6));
            }

            builder.Enqueue(new Boundary(boundaryValue, index, fraction, element.Code));
            open = openAfter;
        }

        return Close(hist, builder, open);
    }

    public static List<Boundary>? Close(WalkHistogram hist, IntervalBuilder builder, bool open)
    {
        if (open)
        {
            var latest = builder.Latest ?? (builder.List.Count > 0 ? builder.List[^1] : null);
            if (latest is not null && (latest.Index != 0 || (latest.Kind & 2) == 0))
            {
                var count = hist.Steps.Length;
                builder.Enqueue(new Boundary(hist.LastKey, count, 1.0, 3));
                var closed = builder.FinalizeBoundaries();
                if (closed is not null)
                {
                    return closed;
                }
            }

            return [];
        }

        return builder.FinalizeBoundaries();
    }

    private static bool TryLocate(WalkHistogram hist, WalkKey value, int startIndex, out int index, out double fraction)
    {
        index = 0;
        fraction = 0.0;
        var count = hist.Steps.Length;
        if (count <= startIndex)
        {
            return false;
        }

        var found = false;
        var low = startIndex;
        var high = count - 1;
        var againstLast = Compare(value, hist.Steps[count - 1].Key);
        if (againstLast == 2)
        {
            found = true;
            low = high;
        }
        else if (againstLast != 1)
        {
            return false;
        }

        while (high > low)
        {
            var mid = (high + low) >> 1;
            var against = Compare(value, hist.Steps[mid].Key);
            if (against == 1)
            {
                high = mid;
            }
            else if (against == 2)
            {
                low = mid;
                high = mid;
                found = true;
            }
            else
            {
                low = mid + 1;
            }
        }

        fraction = found ? 1.0 : Interpolate(value, hist.Boundary(low), hist.Boundary(low + 1));
        index = low + 1;
        if (fraction <= 0.0)
        {
            index -= 1;
            fraction = 1.0;
        }

        return true;
    }

    public static double Interpolate(WalkKey value, WalkKey low, WalkKey high)
    {
        if (value.CompareTo(low) < 0 || value.CompareTo(high) > 0)
        {
            return 0.5;
        }

        if (value.Value is SqlSortString)
        {
            if (!EngineHistogramJoinWalk.TryStringFraction(value, low, high, out var stringFraction, out _))
            {
                throw new UnmodeledEstimateException("A string key that cannot be reduced to single-byte sort-order weights is not modelled in the histogram interval filter.");
            }

            return stringFraction;
        }

        var lowValue = ToDouble(low);
        var highValue = ToDouble(high);
        var point = ToDouble(value);
        if (highValue == lowValue)
        {
            return lowValue <= point ? 1.0 : 0.0;
        }

        var ratio = EngineHistogramJoinWalk.Clamp(
            EngineHistogramJoinWalk.Clamp(point - lowValue) / EngineHistogramJoinWalk.Clamp(highValue - lowValue));
        var bounded = ratio <= 1.0 ? ratio : 1.0;
        return bounded >= 0.0 ? bounded : 0.0;
    }

    private static void Truncate(WalkHistogram hist, List<Boundary> boundaries, Output output)
    {
        var planned = new PlannedSteps();
        var previous = 0;
        foreach (var boundary in boundaries)
        {
            if (boundary.Index == 0)
            {
                if ((boundary.Kind & 2) != 0)
                {
                    output.Min = (hist.MinKey, hist.MinDensity, hist.MinDistinct, hist.MinDistinctUpper);
                }
                else if ((boundary.Kind & 4) != 0)
                {
                    output.Min = (hist.MinKey, 1.0, 0.0, 0.0);
                }

                continue;
            }

            if (previous < boundary.Index)
            {
                CommitSteps(planned, hist, output, previous, boundary.Index, (boundary.Kind & 1) != 0);
                planned.Reset();
            }

            AddPlanned(planned, hist, boundary.Value, boundary.Index, boundary.Fraction, (boundary.Kind & 2) != 0, (boundary.Kind & 1) != 0);
            previous = boundary.Index;
        }

        if (previous != 0)
        {
            CopyToHistogram(planned, output, hist.Steps[previous - 1], false);
        }
    }

    private static void CommitSteps(PlannedSteps planned, WalkHistogram hist, Output output, int from, int to, bool wholeSteps)
    {
        if (from != 0)
        {
            CopyToHistogram(planned, output, hist.Steps[from - 1], wholeSteps);
        }

        if (!wholeSteps)
        {
            return;
        }

        while (from + 1 < to)
        {
            output.Steps.Add(hist.Steps[from]);
            from++;
        }
    }

    private static void AddPlanned(PlannedSteps planned, WalkHistogram hist, WalkKey value, int index, double fraction, bool includePoint, bool keepWidth)
    {
        var offset = EngineHistogramJoinWalk.Clamp(fraction - planned.Last);
        var width = SubtractSingletonWidth(hist, offset, index - 1);
        planned.Sum = EngineHistogramJoinWalk.Clamp(width + planned.Sum);
        planned.Pending.Add((value, includePoint, keepWidth ? width : 0.0));
        if (!(fraction <= planned.Last))
        {
            planned.Last = fraction;
        }
    }

    private static double SubtractSingletonWidth(WalkHistogram hist, double offset, int stepIndex)
    {
        var high = stepIndex == -1 ? hist.MinKey : hist.Steps[stepIndex].Key;
        var low = stepIndex == 0 ? hist.MinKey : hist.Steps[stepIndex - 1].Key;
        if (hist.Kind == WalkKeyKind.SortOrderString || !hist.Discrete)
        {
            return EngineHistogramJoinWalk.Clamp(offset) < 0.0 ? 0.0 : EngineHistogramJoinWalk.Clamp(offset);
        }

        var lowValue = ToDouble(low);
        var highValue = ToDouble(high);
        var singleton = 1.0;
        if (lowValue < highValue)
        {
            singleton = EngineHistogramJoinWalk.Clamp(1.0 / EngineHistogramJoinWalk.Clamp(highValue - lowValue));
        }

        var width = EngineHistogramJoinWalk.Clamp(offset - singleton);
        return width < 0.0 ? 0.0 : width;
    }

    private static void CopyToHistogram(PlannedSteps planned, Output output, WalkStep step, bool includeRemainder)
    {
        if (step.Rows <= 0.0)
        {
            if (!includeRemainder)
            {
                return;
            }

            if (output.Min is null)
            {
                output.Min = (step.Key, 1.0, 0.0, 0.0);
                return;
            }

            output.Steps.Add(step);
            return;
        }

        var distinctBasis = step.Rows < 1.0 ? step.Rows : step.Distinct;
        var rowsPerValue = EngineHistogramJoinWalk.Clamp(step.Rows / distinctBasis);
        var distinctRatio = EngineHistogramJoinWalk.Clamp(distinctBasis / step.DistinctUpper);
        var count = (double)planned.Pending.Count;
        double singletonRows;
        double scale;
        if (count < step.DistinctUpper)
        {
            var remaining = EngineHistogramJoinWalk.Clamp(step.DistinctUpper - count);
            var span = EngineHistogramJoinWalk.Clamp(1.0 - planned.Last) + planned.Sum;
            singletonRows = 1.0;
            if (double.IsNaN(span))
            {
                scale = 0.0;
            }
            else
            {
                span = Math.Min(span, double.MaxValue);
                scale = span <= 0.0 ? 0.0 : EngineHistogramJoinWalk.Clamp(remaining / span);
            }
        }
        else
        {
            singletonRows = EngineHistogramJoinWalk.Clamp(step.DistinctUpper / count);
            scale = 0.0;
        }

        for (var i = 0; i <= planned.Pending.Count; i++)
        {
            WalkKey? value;
            bool includePoint;
            double width;
            if (i < planned.Pending.Count)
            {
                (value, includePoint, width) = planned.Pending[i];
            }
            else
            {
                if (!includeRemainder)
                {
                    return;
                }

                width = EngineHistogramJoinWalk.Clamp(1.0 - planned.Last);
                if (!(width > 0.0))
                {
                    return;
                }

                value = null;
                includePoint = false;
            }

            var distinctValues = EngineHistogramJoinWalk.Clamp(scale * width);
            if (includePoint)
            {
                distinctValues = EngineHistogramJoinWalk.Clamp(singletonRows + distinctValues);
            }

            var key = value ?? step.Key;
            if (output.Min is null)
            {
                var upper = Math.Min(distinctValues, 1.0);
                var distinct = EngineHistogramJoinWalk.Clamp(distinctRatio * upper);
                var density = rowsPerValue;
                if (density < 1.0)
                {
                    distinct = EngineHistogramJoinWalk.Clamp(distinct * density);
                    upper = EngineHistogramJoinWalk.Clamp(upper * density);
                    density = 1.0;
                }

                output.Min = (key, density, distinct, upper <= 0.0 ? distinct : upper);
            }
            else
            {
                var distinct = EngineHistogramJoinWalk.Clamp(distinctRatio * distinctValues);
                var rows = EngineHistogramJoinWalk.Clamp(rowsPerValue * EngineHistogramJoinWalk.Clamp(distinctRatio * distinctValues));
                output.Steps.Add(new WalkStep(key, rows, distinct, distinctValues <= 0.0 ? distinct : distinctValues));
            }
        }
    }

    private static uint CompareBoundaries(Boundary latest, Boundary incoming)
    {
        if (latest.Index < incoming.Index)
        {
            return 1u;
        }

        if (incoming.Index < latest.Index)
        {
            return 4u;
        }

        return Compare(latest.Value, incoming.Value);
    }

    private static uint Compare(WalkKey left, WalkKey right)
    {
        var order = left.CompareTo(right);
        return order < 0 ? 1u : order > 0 ? 4u : 2u;
    }

    private static WalkKey Key(object value) => new(value, 0);

    private static KeyFamily? FamilyOf(WalkHistogram hist)
    {
        if (hist.Kind == WalkKeyKind.SortOrderString)
        {
            return KeyFamily.SortOrderText;
        }

        if (hist.Kind != WalkKeyKind.Numeric)
        {
            return null;
        }

        return hist.MinKey.Value switch
        {
            byte or short or int or long => KeyFamily.Whole,
            decimal or double or float => KeyFamily.Number,
            DateTime => KeyFamily.Moment,
            TimeSpan => KeyFamily.TimeOfDay,
            _ => null,
        };
    }

    private static bool BelongsTo(object value, KeyFamily family, WalkHistogram hist) => family switch
    {
        KeyFamily.SortOrderText => value is SqlSortString text && (hist.MinKey.Value is not SqlSortString key || key.SortId == text.SortId),
        KeyFamily.Whole => value is byte or short or int or long,
        KeyFamily.Number => value is byte or short or int or long or decimal or double or float,
        KeyFamily.Moment => value is DateTime,
        _ => value is TimeSpan,
    };

    private static double ToDouble(WalkKey key) => key.Value switch
    {
        DateTime moment => (double)moment.Ticks / TimeSpan.TicksPerDay,
        TimeSpan time => (double)time.Ticks / TimeSpan.TicksPerDay,
        _ => Convert.ToDouble(key.Value, CultureInfo.InvariantCulture),
    };
}
