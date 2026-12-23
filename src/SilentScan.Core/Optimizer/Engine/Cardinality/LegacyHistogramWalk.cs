using System.Globalization;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed class LegacyHistogramWalk
{
    private const double Epsilon = 1.08e-19;

    private const double DensityEffectLimit = 0.9;

    private const double UniqueAverageLimit = 1.1;

    private const double SeenAllUniqueFraction = 0.1;

    private const double LargestDomain = 1000000000.0;

    private readonly record struct Key(double Number, SqlSortString? Text, string? Plain = null)
    {
        public bool IsText => Text is not null || Plain is not null;

        public int CompareTo(Key other)
        {
            if (Text is { } text && other.Text is { } otherText)
            {
                return text.CompareTo(otherText);
            }

            return Plain is not null && other.Plain is not null
                ? string.CompareOrdinal(Plain, other.Plain)
                : Number.CompareTo(other.Number);
        }
    }

    private readonly record struct Step(Key Upper, double RangeRows, double EqualRows, double AverageRangeRows);

    private readonly record struct Portion(double EqualRows, double RangeRows, bool Missed, double PerValue, double Average);

    private readonly Key _minimum;

    private readonly bool _minimumIncluded;

    private readonly IReadOnlyList<Step> _steps;

    private LegacyHistogramWalk(Key minimum, bool minimumIncluded, IReadOnlyList<Step> steps)
    {
        _minimum = minimum;
        _minimumIncluded = minimumIncluded;
        _steps = steps;
    }

    public int StepCount => _steps.Count;

    public double KeyedRows => _steps.Sum(static step => step.RangeRows + step.EqualRows);

    public bool HasRepeatedRangeValues => _steps.Any(static step => step.RangeRows > 0.0 && step.AverageRangeRows > 1.01);

    public LegacyHistogramWalk ReducedBy(double selectivity)
    {
        var steps = _steps
            .Select(step => new Step(
                step.Upper,
                step.RangeRows * selectivity,
                step.EqualRows * selectivity,
                UpdatedAverage(step.RangeRows, step.AverageRangeRows, selectivity)))
            .ToList();
        return new LegacyHistogramWalk(_minimum, _minimumIncluded, steps);
    }

    private static double UpdatedAverage(double rangeRows, double average, double selectivity)
    {
        if (average <= 1.0)
        {
            return average;
        }

        var before = Math.Max(1.0, rangeRows);
        var after = Math.Max(1.0, before * selectivity);
        var capped = Math.Min(average, before);
        var distinct = Math.Max(1.0, before / capped);
        if (after / before > DensityEffectLimit)
        {
            return Math.Min(capped, after);
        }

        if (capped < UniqueAverageLimit || distinct * SeenAllUniqueFraction >= after)
        {
            return 1.0;
        }

        if (after * SeenAllUniqueFraction > distinct)
        {
            return Math.Min(after, after * SeenAllUniqueFraction / distinct);
        }

        var draws = after;
        var domain = distinct;
        if (distinct > LargestDomain)
        {
            draws = after / distinct * LargestDomain;
            domain = LargestDomain;
        }

        var seen = (1.0 - Math.Pow(1.0 - (1.0 / domain), draws)) * distinct;
        return Math.Min(capped, Math.Min(after, Math.Max(1.0, after / seen)));
    }

    public bool SharesOrderWith(LegacyHistogramWalk other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return _steps.Count == 0
            || other._steps.Count == 0
            || (_minimum.Text?.SortId == other._minimum.Text?.SortId && (_minimum.Plain is null) == (other._minimum.Plain is null));
    }

    public static (LegacyHistogramWalk Histogram, double ColumnRows)? Load(CatalogStatisticsInfo statistic, double tableRows) =>
        Load(statistic, tableRows, static raw => TryKey(raw, out var number) ? new Key(number, null) : null);

    public static (LegacyHistogramWalk Histogram, double ColumnRows)? LoadText(CatalogStatisticsInfo statistic, double tableRows, int sortId) =>
        Load(statistic, tableRows, raw => raw is string text ? new Key(0.0, new SqlSortString(text, sortId)) : null);

    public static (LegacyHistogramWalk Histogram, double ColumnRows)? LoadPlainText(CatalogStatisticsInfo statistic, double tableRows) =>
        Load(statistic, tableRows, static raw => raw is string text && text.All(static c => char.IsAsciiDigit(c) || char.IsAsciiLetterLower(c))
            ? new Key(0.0, null, text)
            : null);

    private static (LegacyHistogramWalk Histogram, double ColumnRows)? Load(
        CatalogStatisticsInfo statistic,
        double tableRows,
        Func<object, Key?> toKey)
    {
        ArgumentNullException.ThrowIfNull(statistic);
        var total = statistic.HistogramSteps.Sum(static step => step.RangeRows + step.EqualRows);
        if (total <= 0.0 || tableRows <= 0.0)
        {
            return null;
        }

        var factor = tableRows / total;
        var steps = new List<Step>();
        foreach (var step in statistic.HistogramSteps)
        {
            if (step.RangeHighKey is not { } raw)
            {
                continue;
            }

            if (toKey(raw) is not { } key)
            {
                return null;
            }

            steps.Add(new Step(key, step.RangeRows * factor, step.EqualRows * factor, step.AverageRangeRows * factor));
        }

        return steps.Count == 0 ? null : (new LegacyHistogramWalk(steps[0].Upper, true, steps), tableRows);
    }

    public static double? RestrictedRows(
        CatalogStatisticsInfo statistic,
        double tableRows,
        (object? Value, bool Inclusive) low,
        (object? Value, bool Inclusive) high)
    {
        ArgumentNullException.ThrowIfNull(statistic);
        var lowKey = 0.0;
        var highKey = 0.0;
        if ((low.Value is not null && !TryKey(low.Value, out lowKey))
            || (high.Value is not null && !TryKey(high.Value, out highKey))
            || Load(statistic, tableRows) is not { } loaded)
        {
            return null;
        }

        return loaded.Histogram.Restrict(
            low.Value is null ? null : lowKey,
            low.Inclusive,
            high.Value is null ? null : highKey,
            high.Inclusive).KeyedRows;
    }

    private static bool TryKey(object value, out double key)
    {
        if (value is byte or short or int or long or float or double or decimal)
        {
            key = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            return true;
        }

        var temporal = value as TemporalConstant ?? TemporalConstant.FromClrValue(value);
        key = temporal?.Ticks ?? 0.0;
        return temporal is not null;
    }

    private LegacyHistogramWalk Less(Key value, bool inclusive)
    {
        if (_steps.Count == 0 || IsBelow(_steps[^1].Upper, value, inclusive))
        {
            return this;
        }

        if (!IsBelow(_minimum, value, inclusive))
        {
            return new LegacyHistogramWalk(_minimum, _minimumIncluded, []);
        }

        var index = 0;
        while (IsBelow(_steps[index].Upper, value, inclusive))
        {
            index++;
        }

        var kept = _steps.Take(index).ToList();
        var lower = index > 0 ? _steps[index - 1].Upper : _minimum;
        var cut = _steps[index];
        var fraction = Fraction(lower, value, cut.Upper);
        if (lower.CompareTo(value) != 0 && fraction > 0.0)
        {
            var (rows, average) = CutRows(fraction, cut);
            var equal = inclusive ? Math.Min(rows, average) : 0.0;
            kept.Add(new Step(value, Math.Max(0.0, rows - equal), equal, average));
        }

        return new LegacyHistogramWalk(_minimum, _minimumIncluded, kept);
    }

    private LegacyHistogramWalk Greater(Key value, bool inclusive)
    {
        if (_steps.Count == 0 || IsAbove(_minimum, value, inclusive))
        {
            return this;
        }

        if (!IsAbove(_steps[^1].Upper, value, inclusive))
        {
            return new LegacyHistogramWalk(value, inclusive, []);
        }

        var index = 0;
        while (!IsAbove(_steps[index].Upper, value, inclusive))
        {
            index++;
        }

        var cut = _steps[index];
        var above = 1.0 - Fraction(index > 0 ? _steps[index - 1].Upper : _minimum, value, cut.Upper);
        if (above < 1.0)
        {
            var (rows, average) = CutRows(above, cut);
            cut = cut with { RangeRows = rows, AverageRangeRows = average };
        }

        return new LegacyHistogramWalk(value, inclusive, [cut, .. _steps.Skip(index + 1)]);
    }

    public static double JoinRows(LegacyHistogramWalk left, double leftScale, LegacyHistogramWalk right, double rightScale)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var total = 0.0;
        Walk(left, leftScale, right, rightScale, (_, first, second) => total += Matched(first, second));
        return total;
    }

    public static double SemiRows(LegacyHistogramWalk exposed, double exposedScale, LegacyHistogramWalk other, double otherScale)
    {
        ArgumentNullException.ThrowIfNull(exposed);
        ArgumentNullException.ThrowIfNull(other);
        var total = 0.0;
        Walk(exposed, exposedScale, other, otherScale, (_, first, second) => total += SemiMatched(first, second, otherScale));
        return total;
    }

    public LegacyHistogramWalk And(LegacyHistogramWalk other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var steps = new List<Step>();
        Walk(this, 1.0, other, 1.0, (key, first, second) => steps.Add(new Step(
            key,
            Math.Min(first.RangeRows, second.RangeRows),
            Math.Min(first.EqualRows, second.EqualRows),
            Math.Min(first.Average, second.Average))));
        while (steps.Count > 0 && steps[^1].RangeRows == 0.0 && steps[^1].EqualRows == 0.0)
        {
            steps.RemoveAt(steps.Count - 1);
        }

        return new LegacyHistogramWalk(Smaller(_minimum, other._minimum), _minimumIncluded, steps);
    }

    public LegacyHistogramWalk Equal(double value) => Equal(new Key(value, null));

    public LegacyHistogramWalk EqualText(string value, int sortId) => Equal(new Key(0.0, new SqlSortString(value, sortId)));

    private LegacyHistogramWalk Equal(Key value)
    {
        if (_steps.Count == 0 || value.CompareTo(_minimum) < 0 || value.CompareTo(_steps[^1].Upper) > 0)
        {
            return new LegacyHistogramWalk(_minimum, _minimumIncluded, []);
        }

        var index = 0;
        while (_steps[index].Upper.CompareTo(value) < 0)
        {
            index++;
        }

        var step = _steps[index];
        var equal = step.Upper.CompareTo(value) == 0 ? step.EqualRows : Math.Min(step.RangeRows, step.AverageRangeRows);
        return new LegacyHistogramWalk(value, true, [new Step(value, 0.0, equal, step.AverageRangeRows)]);
    }

    public LegacyHistogramWalk Or(LegacyHistogramWalk other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (_steps.Count == 0)
        {
            return other;
        }

        if (other._steps.Count == 0)
        {
            return this;
        }

        var steps = new List<Step>();
        Walk(this, 1.0, other, 1.0, (key, first, second) => steps.Add(new Step(
            key,
            Math.Max(first.RangeRows, second.RangeRows),
            Math.Max(first.EqualRows, second.EqualRows),
            Math.Max(first.Average, second.Average))));
        return new LegacyHistogramWalk(Smaller(_minimum, other._minimum), _minimumIncluded, steps);
    }

    public LegacyHistogramWalk Restrict(double? low, bool lowInclusive, double? high, bool highInclusive) =>
        Restrict(
            low is { } lowValue ? new Key(lowValue, null) : null,
            lowInclusive,
            high is { } highValue ? new Key(highValue, null) : null,
            highInclusive);

    public LegacyHistogramWalk RestrictText(string? low, bool lowInclusive, string? high, bool highInclusive, int sortId) =>
        Restrict(
            low is null ? null : new Key(0.0, new SqlSortString(low, sortId)),
            lowInclusive,
            high is null ? null : new Key(0.0, new SqlSortString(high, sortId)),
            highInclusive);

    private LegacyHistogramWalk Restrict(Key? low, bool lowInclusive, Key? high, bool highInclusive)
    {
        var above = low is { } lowValue ? Greater(lowValue, lowInclusive) : null;
        var below = high is { } highValue ? Less(highValue, highInclusive) : null;
        if (above is not null && below is not null)
        {
            return above.And(below);
        }

        return above ?? below ?? this;
    }

    private static void Walk(
        LegacyHistogramWalk left,
        double leftScale,
        LegacyHistogramWalk right,
        double rightScale,
        Action<Key, Portion, Portion> visit)
    {
        if (left._steps.Count == 0 || right._steps.Count == 0)
        {
            return;
        }

        var minimum = Smaller(left._minimum, right._minimum);
        var first = new Cursor(Pad(left, minimum, right._steps[^1].Upper, leftScale), leftScale);
        var second = new Cursor(Pad(right, minimum, left._steps[^1].Upper, rightScale), rightScale);
        first.CountKeysWithin(second);
        second.CountKeysWithin(first);

        var previous = minimum;
        while (true)
        {
            var firstKey = first.Upper;
            var secondKey = second.Upper;
            var key = Smaller(firstKey, secondKey);
            var secondPortion = second.Take(previous, key);
            var firstPortion = first.Take(previous, key);
            if (leftScale > Epsilon && rightScale > Epsilon && !MoveToEqual(ref firstPortion, secondPortion))
            {
                MoveToEqual(ref secondPortion, firstPortion);
            }

            visit(key, firstPortion, secondPortion);
            previous = key;

            var advanceFirst = firstKey.CompareTo(secondKey) <= 0;
            var advanceSecond = secondKey.CompareTo(firstKey) <= 0;
            if ((advanceFirst && first.IsLast) || (advanceSecond && second.IsLast))
            {
                return;
            }

            if (advanceFirst)
            {
                first.Advance();
            }

            if (advanceSecond)
            {
                second.Advance();
            }

            if (advanceFirst)
            {
                first.CountKeysWithin(second);
            }

            if (advanceSecond)
            {
                second.CountKeysWithin(first);
            }
        }
    }

    private static Key Smaller(Key first, Key second) => first.CompareTo(second) <= 0 ? first : second;

    private static bool IsBelow(Key key, Key value, bool inclusive) =>
        inclusive ? key.CompareTo(value) <= 0 : key.CompareTo(value) < 0;

    private static bool IsAbove(Key key, Key value, bool inclusive) =>
        inclusive ? key.CompareTo(value) >= 0 : key.CompareTo(value) > 0;

    private static double Fraction(Key lower, Key value, Key upper)
    {
        if (value.CompareTo(upper) == 0)
        {
            return 1.0;
        }

        if (value.CompareTo(lower) == 0)
        {
            return 0.0;
        }

        if (value.Text is not { } text || lower.Text is not { } lowerText || upper.Text is not { } upperText)
        {
            return (value.Number - lower.Number) / (upper.Number - lower.Number);
        }

        if (!lowerText.TryKeyBytes(true, out var lowBytes)
            || !text.TryKeyBytes(true, out var valueBytes)
            || !upperText.TryKeyBytes(true, out var highBytes)
            || !EngineSqlSortOrder.TryInterpolateLegacy(text.SortId, lowBytes, valueBytes, highBytes, out var fraction))
        {
            throw new UnmodeledEstimateException("The legacy interpolation of a string histogram step is not modelled for these keys.");
        }

        return fraction;
    }

    private static (double Rows, double Average) CutRows(double fraction, Step step)
    {
        var rows = fraction * step.RangeRows;
        if (rows <= 0.0)
        {
            return (rows, 1.0);
        }

        if (step.AverageRangeRows > rows)
        {
            rows = Math.Min(step.AverageRangeRows, step.RangeRows);
        }

        return (rows, step.AverageRangeRows);
    }

    private static List<Step> Pad(LegacyHistogramWalk histogram, Key minimum, Key otherLast, double scale)
    {
        var steps = histogram._steps.ToList();
        var first = steps[0];
        if (first.RangeRows > 0.0 && minimum.CompareTo(histogram._minimum) < 0 && histogram._minimum.CompareTo(first.Upper) < 0)
        {
            var equal = histogram._minimumIncluded ? Math.Min(first.AverageRangeRows * scale, first.RangeRows) : 0.0;
            steps[0] = first with { RangeRows = Math.Max(0.0, first.RangeRows - equal) };
            steps.Insert(0, new Step(histogram._minimum, 0.0, equal, 1.0));
        }

        if (otherLast.CompareTo(steps[^1].Upper) > 0)
        {
            steps.Add(new Step(otherLast, 0.0, 0.0, 1.0));
        }

        return steps;
    }

    private static double Matched(Portion left, Portion right)
    {
        var equal = left.EqualRows >= Epsilon && right.EqualRows >= Epsilon ? left.EqualRows * right.EqualRows : 0.0;
        if (left.PerValue < Epsilon || right.PerValue < Epsilon)
        {
            return equal;
        }

        var distinct = Math.Min(left.RangeRows / left.PerValue, right.RangeRows / right.PerValue);
        return distinct < Epsilon
            ? equal
            : equal + Math.Min(left.PerValue * right.PerValue * distinct, left.RangeRows * right.RangeRows);
    }

    private static double SemiMatched(Portion exposed, Portion other, double otherScale)
    {
        var exposedDistinct = exposed.PerValue == 0.0 ? 0.0 : exposed.RangeRows / exposed.PerValue;
        var otherDistinct = other.PerValue == 0.0 ? 0.0 : other.RangeRows / other.PerValue;
        var share = otherScale == 0.0 ? 0.0 : Math.Min(1.0, other.EqualRows / otherScale);
        return (exposed.PerValue * Math.Min(exposedDistinct, otherDistinct)) + (share * exposed.EqualRows);
    }

    private static bool MoveToEqual(ref Portion target, Portion other)
    {
        if (target.EqualRows != 0.0 || !target.Missed || target.RangeRows == 0.0 || other.EqualRows == 0.0)
        {
            return false;
        }

        var moved = Math.Min(target.RangeRows, target.PerValue);
        var otherDistinct = (other.RangeRows / other.PerValue) + 1.0;
        if (otherDistinct > target.RangeRows / target.PerValue)
        {
            moved = Math.Min(moved, target.RangeRows / otherDistinct);
        }

        target = target with { EqualRows = moved, RangeRows = target.RangeRows - moved };
        return true;
    }

    private sealed class Cursor(List<Step> steps, double scale)
    {
        private int _index;

        private int _keysWithin = 1;

        private double _remaining = steps[0].RangeRows;

        public Key Upper => steps[_index].Upper;

        public bool IsLast => _index == steps.Count - 1;

        private int Count => steps.Count;

        private Key KeyAt(int index) => steps[index].Upper;

        public void Advance()
        {
            _index++;
            _remaining = steps[_index].RangeRows;
        }

        public void CountKeysWithin(Cursor other)
        {
            _keysWithin = 1;
            for (var i = other._index; i < other.Count && other.KeyAt(i).CompareTo(Upper) < 0; i++)
            {
                _keysWithin++;
            }
        }

        public Portion Take(Key previous, Key key)
        {
            var step = steps[_index];
            var perValue = step.AverageRangeRows * scale;
            var share = 0.0;
            if (_remaining > 0.0)
            {
                var width = step.Upper.Number - previous.Number;
                var distance = key.Number - previous.Number;
                var reserved = _keysWithin > 1 ? Math.Max(0.0, _remaining - ((_keysWithin - 1) * perValue)) : _remaining;
                if (step.Upper.IsText)
                {
                    share = _remaining / _keysWithin;
                }
                else if (width == 0.0)
                {
                    share = _remaining;
                }
                else if (distance != 0.0)
                {
                    share = reserved > 0.0
                        ? Math.Min(_remaining, (reserved * distance / width) + perValue)
                        : _remaining / _keysWithin;
                }

                _remaining = Math.Max(0.0, _remaining - share);
                _keysWithin--;
            }

            var matched = key.CompareTo(step.Upper) == 0;
            return new Portion(matched ? step.EqualRows : 0.0, share, !matched, perValue, step.AverageRangeRows);
        }
    }
}
