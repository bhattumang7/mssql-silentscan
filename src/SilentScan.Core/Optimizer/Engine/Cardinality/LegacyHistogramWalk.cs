using System.Globalization;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed class LegacyHistogramWalk
{
    private const double Epsilon = 1.08e-19;

    private const double DensityEffectLimit = 0.9;

    private const double UniqueAverageLimit = 1.1;

    private const double SeenAllUniqueFraction = 0.1;

    private const double LargestDomain = 1000000000.0;

    private const double CoalesceTolerance = 0.05000000074505806;

    private const double TotalTolerance = 0.01;

    private const double MergeShareLimit = 0.009999999776482582;

    private const double RoundingResidue = 1e-12;

    private const int CompactStepLimit = 200;

    private const double CompactToleranceLimit = 0.82;

    private readonly record struct Key(double Number, SqlSortString? Text, string? Plain = null)
    {
        public object? Raw { get; init; }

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

    private LegacyHistogramWalk(Key minimum, bool minimumIncluded, IReadOnlyList<Step> steps, double nullRows = 0.0)
    {
        _minimum = minimum;
        _minimumIncluded = minimumIncluded;
        _steps = steps;
        NullRows = nullRows;
    }

    public int StepCount => _steps.Count;

    public double NullRows { get; }

    public double KeyedRows => _steps.Sum(static step => step.RangeRows + step.EqualRows);

    public double TotalRows => _steps.Aggregate(NullRows, static (total, step) => total + (step.EqualRows + step.RangeRows));

    public LegacyHistogramWalk ReducedBy(double selectivity, double inputRows)
    {
        var total = TotalRows;
        if (total <= 0.0)
        {
            return this;
        }

        var steps = _steps
            .Select(step =>
            {
                if (step.AverageRangeRows <= 1.0)
                {
                    return step;
                }

                var updated = UpdatedAverage(inputRows * (step.RangeRows / total), step.AverageRangeRows, selectivity);
                return Close(updated, step.AverageRangeRows) ? step : step with { AverageRangeRows = updated };
            })
            .ToList();
        return new LegacyHistogramWalk(_minimum, _minimumIncluded, steps, NullRows);
    }

    private static bool Close(double first, double second, double tolerance = CoalesceTolerance)
    {
        var larger = Math.Max(first, second);
        var smaller = Math.Min(first, second);
        return larger == 0.0 ? smaller == larger : smaller / larger >= 1.0 - tolerance;
    }

    internal static double UpdatedAverage(double stepRows, double average, double selectivity)
    {
        var before = Math.Max(1.0, stepRows);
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
            return Math.Min(after, after / distinct);
        }

        var draws = after;
        var domain = distinct;
        if (distinct > LargestDomain)
        {
            draws = after / distinct * LargestDomain;
            domain = LargestDomain;
        }

        var seen = (1.0 - Math.Pow(1.0 - (1.0 / domain), draws)) * distinct;
        if (seen <= 0.0)
        {
            return capped;
        }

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

    public static (LegacyHistogramWalk Histogram, double ColumnRows)? LoadBinary(CatalogStatisticsInfo statistic, double tableRows) =>
        Load(statistic, tableRows, static raw => raw switch
        {
            byte[] bytes => new Key(0.0, SqlSortString.FromBytes(bytes, EngineSqlSortOrder.RawBinarySortId)),
            Guid identifier => new Key(0.0, SqlSortString.FromBytes(EngineSqlSortOrder.GuidKeyBytes(identifier), EngineSqlSortOrder.RawBinarySortId)),
            _ => null,
        });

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
        var nullRows = 0.0;
        foreach (var step in statistic.HistogramSteps)
        {
            if (step.RangeHighKey is not { } raw)
            {
                nullRows += (step.RangeRows + step.EqualRows) * factor;
                continue;
            }

            if (toKey(raw) is not { } key)
            {
                return null;
            }

            steps.Add(new Step(key with { Raw = raw }, step.RangeRows * factor, step.EqualRows * factor, step.AverageRangeRows * factor));
        }

        return steps.Count == 0 ? null : (new LegacyHistogramWalk(steps[0].Upper, true, steps, nullRows), tableRows);
    }

    public static LegacyHistogramWalk NullConstant(double rows) => new(default, false, [], rows);

    public static LegacyHistogramWalk? Constant(object value, double rows, int? sortId)
    {
        Key key;
        if (sortId is { } order)
        {
            if (value is not string text)
            {
                return null;
            }

            key = new Key(0.0, new SqlSortString(text, order)) { Raw = text };
        }
        else
        {
            if (!TryKey(value, out var number))
            {
                return null;
            }

            key = new Key(number, null) { Raw = value };
        }

        return new LegacyHistogramWalk(key, true, [new Step(key, 0.0, rows, 1.0)]);
    }

    public LegacyHistogramWalk Normalized(double rows)
    {
        var total = TotalRows;
        if (total <= 0.0)
        {
            return this;
        }

        var factor = rows / total;
        return new LegacyHistogramWalk(
            _minimum,
            _minimumIncluded,
            [.. _steps.Select(step => step with { RangeRows = step.RangeRows * factor, EqualRows = step.EqualRows * factor })],
            NullRows * factor);
    }

    public LegacyHistogramWalk? ReplacingNulls(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (NullRows <= 0.0 || KeyFor(value) is not { } found)
        {
            return null;
        }

        var key = found with { Raw = value };
        var steps = _steps.ToList();
        var minimum = _minimum;
        var nulls = new Step(key, 0.0, NullRows, 1.0);
        if (steps[^1].Upper.CompareTo(key) < 0)
        {
            steps.Add(nulls);
        }
        else if (minimum.CompareTo(key) > 0)
        {
            steps.Insert(0, nulls);
            minimum = key;
        }
        else
        {
            var index = 0;
            while (steps[index].Upper.CompareTo(key) < 0)
            {
                index++;
            }

            var step = steps[index];
            if (step.Upper.CompareTo(key) == 0)
            {
                steps[index] = step with { EqualRows = step.EqualRows + NullRows };
            }
            else
            {
                if (step.RangeRows > 0.0)
                {
                    var below = Fraction(index > 0 ? steps[index - 1].Upper : minimum, key, step.Upper) * step.RangeRows;
                    nulls = nulls with { RangeRows = below, AverageRangeRows = step.AverageRangeRows };
                    steps[index] = step with { RangeRows = step.RangeRows - below };
                }

                steps.Insert(index, nulls);
            }
        }

        return new LegacyHistogramWalk(minimum, _minimumIncluded, steps);
    }

    public LegacyHistogramWalk? Shifted(long delta)
    {
        if (_minimum.IsText || _steps.Any(static step => step.Upper.Raw is not (byte or short or int or long)))
        {
            return null;
        }

        Key Move(Key key)
        {
            var moved = key.Number + delta;
            return new Key(moved, null) { Raw = (long)moved };
        }

        return new LegacyHistogramWalk(
            Move(_minimum),
            _minimumIncluded,
            [.. _steps.Select(step => step with { Upper = Move(step.Upper) })],
            NullRows);
    }

    public LegacyHistogramWalk Union(LegacyHistogramWalk other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return UnionAll(this, 1.0, other, 1.0);
    }

    public List<CatalogHistogramStep> ToSteps()
    {
        var steps = new List<CatalogHistogramStep>(_steps.Count + 1);
        if (NullRows > 0.0)
        {
            steps.Add(new CatalogHistogramStep(null, null, 0.0, NullRows, 0.0, 1.0));
        }

        foreach (var step in _steps)
        {
            var raw = step.Upper.Raw
                ?? throw new UnmodeledEstimateException("A step boundary of a combined histogram has no value to hand on.");
            steps.Add(new CatalogHistogramStep(
                raw,
                Convert.ToString(raw, CultureInfo.InvariantCulture),
                step.RangeRows,
                step.EqualRows,
                step.AverageRangeRows > 0.0 ? step.RangeRows / step.AverageRangeRows : 0.0,
                step.AverageRangeRows));
        }

        return steps;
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

    public double Minimum => _minimum.Number;

    public List<LegacyAggregateStep> AggregateSteps() =>
        [.. _steps.Select(static step => new LegacyAggregateStep(step.Upper.Number, step.RangeRows, step.EqualRows, step.AverageRangeRows))];

    public static LegacyHistogramWalk FromAggregate(double minimum, IReadOnlyList<LegacyAggregateStep> rows, bool integral)
    {
        ArgumentNullException.ThrowIfNull(rows);
        Key Make(double value)
        {
            var raw = integral && value == Math.Floor(value) && value >= long.MinValue && value < long.MaxValue
                ? (object)(long)value
                : value;
            return new Key(value, null) { Raw = raw };
        }

        return new LegacyHistogramWalk(
            Make(minimum),
            true,
            [.. rows.Select(row => new Step(Make(row.Value), row.RangeRows, row.EqualRows, row.AverageRangeRows))]);
    }

    public LegacyHistogramWalk Rerowed(IReadOnlyList<LegacyAggregateStep> rows, double nullRows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return new LegacyHistogramWalk(
            _minimum,
            _minimumIncluded,
            [.. _steps.Select((step, index) => new Step(step.Upper, rows[index].RangeRows, rows[index].EqualRows, rows[index].AverageRangeRows))],
            nullRows);
    }

    public LegacyHistogramWalk SingleValue(bool last)
    {
        var key = last ? _steps[^1].Upper : _minimum;
        return new LegacyHistogramWalk(_minimum, _minimumIncluded, [new Step(key, 0.0, 1.0, 1.0)]);
    }

    public LegacyHistogramWalk Compacted(double groups)
    {
        var total = TotalRows;
        if (total == 0.0 || _steps.Count < 2)
        {
            return this;
        }

        var scale = groups / total;
        var steps = _steps;
        var tolerance = CoalesceTolerance;
        do
        {
            steps = Compact(steps, scale, tolerance);
            tolerance *= 2.0;
        }
        while (steps.Count > CompactStepLimit && tolerance <= CompactToleranceLimit);

        return new LegacyHistogramWalk(_minimum, _minimumIncluded, steps, NullRows);
    }

    private List<Step> Compact(IReadOnlyList<Step> steps, double scale, double tolerance)
    {
        var output = new List<Step> { steps[0] };
        var lower = _minimum;
        for (var i = 1; i < steps.Count; i++)
        {
            var current = steps[i];
            var previous = output[^1];
            if (current.Upper.CompareTo(previous.Upper) == 0)
            {
                output[^1] = previous with { EqualRows = previous.EqualRows + current.RangeRows + current.EqualRows };
                continue;
            }

            var range = current.RangeRows + previous.RangeRows + previous.EqualRows;
            var distinct = (current.RangeRows * scale / current.AverageRangeRows)
                + (scale / previous.AverageRangeRows * previous.RangeRows)
                + 1.0;
            var average = Math.Max(1.0, scale * range / distinct);
            var fraction = previous.Upper.CompareTo(lower) == 0 ? 0.0 : Fraction(lower, previous.Upper, current.Upper);
            var boundary = previous.EqualRows * scale;
            if (Close(previous.AverageRangeRows, average, tolerance)
                && Close(current.AverageRangeRows, average, tolerance)
                && (average > boundary || Close(boundary, average, tolerance))
                && Close(previous.RangeRows + previous.EqualRows, fraction * range, tolerance)
                && Close((1.0 - fraction) * range, current.RangeRows, tolerance))
            {
                output[^1] = new Step(current.Upper, range, current.EqualRows, average);
                continue;
            }

            lower = previous.Upper;
            output.Add(current);
        }

        return output;
    }

    public double? ComparisonRowsAgainst(ComparisonOperator comparison, object value, double floorScale = 1.0)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (KeyFor(value) is not { } key)
        {
            return null;
        }

        return comparison switch
        {
            ComparisonOperator.Equal => Equal(key, floorScale).KeyedRows,
            ComparisonOperator.NotEqual => Math.Max(0.0, TotalRows - NullRows - Equal(key, floorScale).KeyedRows),
            ComparisonOperator.LessThan => Restrict(null, false, key, false, floorScale).KeyedRows,
            ComparisonOperator.LessThanOrEqual => Restrict(null, false, key, true, floorScale).KeyedRows,
            ComparisonOperator.GreaterThan => Restrict(key, false, null, false, floorScale).KeyedRows,
            ComparisonOperator.GreaterThanOrEqual => Restrict(key, true, null, false, floorScale).KeyedRows,
            _ => null,
        };
    }

    public double? BetweenRows(object low, object high, double floorScale = 1.0)
    {
        ArgumentNullException.ThrowIfNull(low);
        ArgumentNullException.ThrowIfNull(high);
        return KeyFor(low) is { } lowKey && KeyFor(high) is { } highKey
            ? Restrict(lowKey, true, highKey, true, floorScale).KeyedRows
            : null;
    }

    private Key? KeyFor(object value)
    {
        if (_minimum.Text is { } order)
        {
            if (order.SortId != EngineSqlSortOrder.RawBinarySortId)
            {
                return value is string text ? new Key(0.0, new SqlSortString(text, order.SortId)) : null;
            }

            return value switch
            {
                byte[] bytes => new Key(0.0, SqlSortString.FromBytes(bytes, order.SortId)),
                Guid identifier => new Key(0.0, SqlSortString.FromBytes(EngineSqlSortOrder.GuidKeyBytes(identifier), order.SortId)),
                _ => null,
            };
        }

        if (_minimum.Plain is not null)
        {
            return value is string plain && plain.All(static c => char.IsAsciiDigit(c) || char.IsAsciiLetterLower(c))
                ? new Key(0.0, null, plain)
                : null;
        }

        return TryKey(value, out var number) ? new Key(number, null) : null;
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

    private LegacyHistogramWalk Less(Key value, bool inclusive, double floorScale)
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
            var (rows, average) = CutRows(fraction, cut, floorScale);
            var equal = inclusive ? Math.Min(rows, average) : 0.0;
            kept.Add(new Step(value, Math.Max(0.0, rows - equal), equal, average));
        }

        return new LegacyHistogramWalk(_minimum, _minimumIncluded, kept);
    }

    private LegacyHistogramWalk Greater(Key value, bool inclusive, double floorScale)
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
            var (rows, average) = CutRows(above, cut, floorScale);
            cut = cut with { RangeRows = rows, AverageRangeRows = average };
        }

        return new LegacyHistogramWalk(value, inclusive, [cut, .. _steps.Skip(index + 1)]);
    }

    public static double JoinRows(LegacyHistogramWalk left, double leftScale, LegacyHistogramWalk right, double rightScale, bool matchesNulls = false)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var total = matchesNulls ? MatchedNulls(left, right) : 0.0;
        Walk(left, leftScale, right, rightScale, (_, first, second) => total += Matched(first, second));
        return total;
    }

    public static double SemiRows(LegacyHistogramWalk exposed, double exposedScale, LegacyHistogramWalk other, double otherScale, bool matchesNulls = false)
    {
        ArgumentNullException.ThrowIfNull(exposed);
        ArgumentNullException.ThrowIfNull(other);
        var total = matchesNulls ? SemiMatchedNulls(exposed, other, otherScale) : 0.0;
        Walk(exposed, exposedScale, other, otherScale, (_, first, second) => total += SemiMatched(first, second, otherScale));
        return total;
    }

    public bool HasNumericKeys => _steps.Count > 0 && !_minimum.IsText;

    public static double ComparisonRows(
        LegacyHistogramWalk first,
        double firstScale,
        LegacyHistogramWalk second,
        double secondScale,
        ComparisonOperator comparison)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        var total = 0.0;
        WalkPartners(first, firstScale, second, secondScale, comparison, (kept, partners) =>
        {
            if (kept.RangeRows >= Epsilon && partners.Range >= Epsilon)
            {
                total += kept.RangeRows * partners.Range;
            }

            if (kept.EqualRows >= Epsilon && partners.Equal >= Epsilon)
            {
                total += kept.EqualRows * partners.Equal;
            }
        });
        return total;
    }

    public static double ComparisonSemiRows(
        LegacyHistogramWalk exposed,
        double exposedScale,
        LegacyHistogramWalk other,
        double otherScale,
        ComparisonOperator comparison)
    {
        ArgumentNullException.ThrowIfNull(exposed);
        ArgumentNullException.ThrowIfNull(other);
        var total = 0.0;
        WalkPartners(exposed, exposedScale, other, otherScale, comparison, (kept, partners) =>
        {
            if (partners.Range > 0.0)
            {
                total += kept.RangeRows;
            }

            if (partners.Equal > 0.0)
            {
                total += kept.EqualRows;
            }
        });
        return total;
    }

    private static void WalkPartners(
        LegacyHistogramWalk kept,
        double keptScale,
        LegacyHistogramWalk partner,
        double partnerScale,
        ComparisonOperator comparison,
        Action<Portion, (double Range, double Equal)> visit)
    {
        var partnerRows = partner.KeyedRows;
        var seen = 0.0;
        Walk(
            kept,
            keptScale,
            partner,
            partnerScale,
            (_, first, second) =>
            {
                seen += second.EqualRows + second.RangeRows;
                if (Math.Abs(partnerRows - seen) <= partnerRows * RoundingResidue)
                {
                    seen = partnerRows;
                }

                visit(first, Partners(comparison, second, seen, partnerRows));
            },
            movesRows: false);
    }

    private static (double Range, double Equal) Partners(ComparisonOperator comparison, Portion partner, double seen, double partnerRows)
    {
        var halfRange = partner.RangeRows > Epsilon ? partner.RangeRows / 2.0 : 0.0;
        return comparison switch
        {
            ComparisonOperator.LessThan => (partnerRows - seen + partner.EqualRows + halfRange, partnerRows - seen),
            ComparisonOperator.LessThanOrEqual => (partnerRows - seen + partner.EqualRows + halfRange, partnerRows - seen + partner.EqualRows),
            ComparisonOperator.GreaterThan => (Math.Max(0.0, seen - partner.EqualRows - halfRange), seen - partner.EqualRows),
            ComparisonOperator.GreaterThanOrEqual => (Math.Max(0.0, seen - partner.EqualRows - halfRange), seen),
            ComparisonOperator.NotEqual => (partnerRows - Math.Min(partner.RangeRows, partner.PerValue), partnerRows - partner.EqualRows),
            _ => throw new ArgumentOutOfRangeException(nameof(comparison)),
        };
    }

    public static LegacyHistogramWalk? JoinOutput(LegacyHistogramWalk left, double leftScale, LegacyHistogramWalk right, double rightScale, bool matchesNulls)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var otherTotal = right.TotalRows;
        if (otherTotal <= 0.0 || !CanOutput(left, right))
        {
            return null;
        }

        var perOtherRow = 1.0 / otherTotal;
        var output = new Output(Smaller(left._minimum, right._minimum));
        Walk(left, leftScale, right, rightScale, (key, first, second) => output.Add(
            key,
            MatchedRange(first, second) * perOtherRow,
            MatchedEqual(first, second) * perOtherRow,
            first.Average * second.Average,
            first.PerValue * second.PerValue * perOtherRow));
        return output.Finish(left, matchesNulls ? MatchedNulls(left, right) * perOtherRow : 0.0, left.TotalRows);
    }

    public static LegacyHistogramWalk? SemiOutput(LegacyHistogramWalk exposed, double exposedScale, LegacyHistogramWalk other, double otherScale, bool matchesNulls)
    {
        ArgumentNullException.ThrowIfNull(exposed);
        ArgumentNullException.ThrowIfNull(other);
        if (!CanOutput(exposed, other))
        {
            return null;
        }

        var output = new Output(Smaller(exposed._minimum, other._minimum));
        Walk(exposed, exposedScale, other, otherScale, (key, first, second) => output.Add(
            key,
            SemiMatchedRange(first, second),
            SemiMatchedEqual(first, second, otherScale),
            first.Average,
            first.PerValue));
        return output.Finish(exposed, matchesNulls ? SemiMatchedNulls(exposed, other, otherScale) : 0.0, exposed.TotalRows);
    }

    public static LegacyHistogramWalk NullsOnly() => new(default, false, [], 1.0);

    public static LegacyHistogramWalk Complement(
        LegacyHistogramWalk original,
        LegacyHistogramWalk semi,
        double originalRows,
        bool keepsNulls)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(semi);
        var semiRows = semi.TotalRows;
        if (original._steps.Count == 0
            || semi._steps.Count == 0
            || originalRows <= MergeShareLimit
            || semiRows / (originalRows + semiRows) <= MergeShareLimit)
        {
            return original;
        }

        var originalScale = original.TotalRows / originalRows;
        var semiScale = originalRows / semiRows;
        var ratio = originalScale / semiScale;
        var output = new Output(Smaller(original._minimum, semi._minimum));
        Walk(
            original,
            originalScale,
            semi,
            semiScale,
            (key, first, second) => output.Append(
                key,
                Math.Abs(first.RangeRows - (second.RangeRows * ratio)),
                Math.Abs(first.EqualRows - (second.EqualRows * ratio)),
                first.Average),
            movesRows: false);
        var nullRows = Math.Abs(original.NullRows - (semi.NullRows * ratio));
        return output.Finish(original, keepsNulls ? Math.Max(nullRows, original.NullRows) : nullRows, semiRows);
    }

    public static LegacyHistogramWalk MergeByRows(LegacyHistogramWalk inner, double innerRows, LegacyHistogramWalk other, double otherRows)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(other);
        var rows = innerRows + otherRows;
        if (rows <= 0.0 || otherRows / rows < MergeShareLimit)
        {
            return inner;
        }

        return innerRows / rows < MergeShareLimit ? other : UnionAll(inner, inner.TotalRows / innerRows, other, other.TotalRows / otherRows);
    }

    internal static LegacyHistogramWalk UnionAll(LegacyHistogramWalk first, double firstScale, LegacyHistogramWalk second, double secondScale)
    {
        var firstFactor = firstScale == 0.0 ? 0.0 : 1.0 / firstScale;
        var secondFactor = secondScale == 0.0 ? 0.0 : 1.0 / secondScale;
        var nullRows = (first.NullRows * firstFactor) + (second.NullRows * secondFactor);
        if (first._steps.Count == 0 || second._steps.Count == 0)
        {
            var (kept, factor) = first._steps.Count == 0 ? (second, secondFactor) : (first, firstFactor);
            if (kept._steps.Count == 0)
            {
                return new LegacyHistogramWalk(kept._minimum, kept._minimumIncluded, [], nullRows);
            }

            var alone = new Output(kept._minimum);
            foreach (var step in kept._steps)
            {
                alone.Add(step.Upper, step.RangeRows * factor, step.EqualRows * factor, step.AverageRangeRows, step.AverageRangeRows);
            }

            return alone.Finish(kept, nullRows, double.PositiveInfinity);
        }

        var output = new Output(Smaller(first._minimum, second._minimum));
        Walk(
            first,
            firstScale,
            second,
            secondScale,
            (key, left, right) =>
            {
                var leftRange = left.RangeRows * firstFactor;
                var rightRange = right.RangeRows * secondFactor;
                var leftDistinct = left.Average > 0.0 ? leftRange / left.Average : 0.0;
                var rightDistinct = right.Average > 0.0 ? rightRange / right.Average : 0.0;
                var distinct = (leftDistinct + rightDistinct + Math.Max(leftDistinct, rightDistinct)) / 2.0;
                var average = distinct == 0.0 ? 1.0 : (leftRange + rightRange) / distinct;
                output.Add(key, leftRange + rightRange, (left.EqualRows * firstFactor) + (right.EqualRows * secondFactor), average, average);
            },
            movesRows: false);
        return output.Finish(first, nullRows, double.PositiveInfinity);
    }

    private static bool CanOutput(LegacyHistogramWalk left, LegacyHistogramWalk right) =>
        left._steps.Count > 0 && right._steps.Count > 0 && left._minimum.Plain is null && right._minimum.Plain is null;

    private static double MatchedNulls(LegacyHistogramWalk left, LegacyHistogramWalk right) =>
        left.NullRows >= Epsilon && right.NullRows >= Epsilon ? right.NullRows * left.NullRows : 0.0;

    private static double SemiMatchedNulls(LegacyHistogramWalk exposed, LegacyHistogramWalk other, double otherScale) =>
        otherScale == 0.0 ? 0.0 : Math.Min(1.0, other.NullRows / otherScale) * exposed.NullRows;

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

    private LegacyHistogramWalk Equal(Key value, double floorScale = 1.0)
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
        var equal = step.Upper.CompareTo(value) == 0 ? step.EqualRows : Math.Min(step.RangeRows, step.AverageRangeRows * floorScale);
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

    private LegacyHistogramWalk Restrict(Key? low, bool lowInclusive, Key? high, bool highInclusive, double floorScale = 1.0)
    {
        var above = low is { } lowValue ? Greater(lowValue, lowInclusive, floorScale) : null;
        var below = high is { } highValue ? Less(highValue, highInclusive, floorScale) : null;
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
        Action<Key, Portion, Portion> visit,
        bool movesRows = true)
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
            if (movesRows && leftScale > Epsilon && rightScale > Epsilon && !MoveToEqual(ref firstPortion, secondPortion))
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

    private static (double Rows, double Average) CutRows(double fraction, Step step, double floorScale)
    {
        var rows = fraction * step.RangeRows;
        if (rows <= 0.0)
        {
            return (rows, 1.0);
        }

        var floor = step.AverageRangeRows * floorScale;
        if (floor > rows)
        {
            rows = Math.Min(floor, step.RangeRows);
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

    private static double Matched(Portion left, Portion right) => MatchedEqual(left, right) + MatchedRange(left, right);

    private static double MatchedEqual(Portion left, Portion right) =>
        left.EqualRows >= Epsilon && right.EqualRows >= Epsilon ? right.EqualRows * left.EqualRows : 0.0;

    private static double MatchedRange(Portion left, Portion right)
    {
        if (left.PerValue < Epsilon || right.PerValue < Epsilon)
        {
            return 0.0;
        }

        var distinct = Math.Min(right.RangeRows / right.PerValue, left.RangeRows / left.PerValue);
        if (distinct < Epsilon)
        {
            return 0.0;
        }

        var product = left.RangeRows >= Epsilon && right.RangeRows >= Epsilon ? right.RangeRows * left.RangeRows : 0.0;
        return Math.Min(left.PerValue * distinct * right.PerValue, product);
    }

    private static double SemiMatched(Portion exposed, Portion other, double otherScale) =>
        SemiMatchedRange(exposed, other) + SemiMatchedEqual(exposed, other, otherScale);

    private static double SemiMatchedRange(Portion exposed, Portion other)
    {
        var exposedDistinct = exposed.PerValue == 0.0 ? 0.0 : exposed.RangeRows / exposed.PerValue;
        var otherDistinct = other.PerValue == 0.0 ? 0.0 : other.RangeRows / other.PerValue;
        return exposed.PerValue * Math.Min(exposedDistinct, otherDistinct);
    }

    private static double SemiMatchedEqual(Portion exposed, Portion other, double otherScale) =>
        (otherScale == 0.0 ? 0.0 : Math.Min(1.0, other.EqualRows / otherScale)) * exposed.EqualRows;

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

    private sealed class Output
    {
        private readonly List<Step> _steps = [];

        private readonly Key _walkMinimum;

        private Key _outputMinimum;

        public Output(Key walkMinimum)
        {
            _walkMinimum = walkMinimum;
            _outputMinimum = walkMinimum;
        }

        public void Add(Key key, double rangeRows, double equalRows, double average, double perValue)
        {
            if (_steps.Count == 0 && rangeRows == 0.0 && equalRows == 0.0)
            {
                _outputMinimum = key;
                return;
            }

            if (rangeRows == 0.0)
            {
                average = 1.0;
                perValue = 0.0;
            }

            if (_steps.Count > 0 && TryExtend(key, rangeRows, equalRows, average, perValue))
            {
                return;
            }

            _steps.Add(new Step(key, rangeRows, equalRows, average));
        }

        public void Append(Key key, double rangeRows, double equalRows, double average)
        {
            if (_steps.Count == 0 && rangeRows == 0.0 && equalRows == 0.0)
            {
                _outputMinimum = key;
                return;
            }

            _steps.Add(new Step(key, rangeRows, equalRows, rangeRows == 0.0 ? 1.0 : average));
        }

        public LegacyHistogramWalk Finish(LegacyHistogramWalk kept, double nullRows, double cap)
        {
            while (_steps.Count > 0 && _steps[^1].RangeRows == 0.0 && _steps[^1].EqualRows == 0.0)
            {
                _steps.RemoveAt(_steps.Count - 1);
            }

            var total = _steps.Aggregate(nullRows, static (sum, step) => sum + (step.EqualRows + step.RangeRows));
            if (total > cap && !Close(total, cap, TotalTolerance))
            {
                var factor = cap / total;
                for (var i = 0; i < _steps.Count; i++)
                {
                    _steps[i] = _steps[i] with { RangeRows = _steps[i].RangeRows * factor, EqualRows = _steps[i].EqualRows * factor };
                }

                nullRows *= factor;
            }

            var included = kept._minimumIncluded && kept._minimum.CompareTo(_walkMinimum) == 0;
            return new LegacyHistogramWalk(_outputMinimum, included, _steps, nullRows);
        }

        private bool TryExtend(Key key, double rangeRows, double equalRows, double average, double perValue)
        {
            var last = _steps[^1];
            var lastRows = last.EqualRows + last.RangeRows;
            if ((lastRows == 0.0) != (rangeRows + equalRows == 0.0)
                || !Close(last.AverageRangeRows, average)
                || (last.EqualRows != 0.0 && !Close(perValue, last.EqualRows)))
            {
                return false;
            }

            var total = rangeRows + lastRows;
            var fraction = Fraction(_steps.Count == 1 ? _walkMinimum : _steps[^2].Upper, last.Upper, key);
            if (!Close(lastRows, fraction * total) || !Close(rangeRows, (1.0 - fraction) * total))
            {
                return false;
            }

            _steps[^1] = new Step(key, total, equalRows, average);
            return true;
        }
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
                        ? Math.Min(_remaining, (reserved / (width / distance)) + perValue)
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
