using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static class LikeLegacyRangeFilter
{
    private readonly record struct Step(SqlSortString Key, double RangeRows, double EqualRows, double AverageRangeRows);

    private readonly record struct Histogram(SqlSortString Minimum, IReadOnlyList<Step> Steps);

    public static double Selectivity(
        CatalogStatisticsInfo statistics,
        LikeRangeBounds.Bounds bounds,
        int sortId,
        int columnLength,
        double tableRows)
    {
        if (bounds.Low is not { } low || bounds.High is not { } high || low.Length > columnLength || high.Length > columnLength)
        {
            throw new UnmodeledEstimateException("The LikeRangeStart and LikeRangeEnd bounds do not fit the column, and their conversion to the column type is not modelled.");
        }

        var total = 0.0;
        var steps = new List<Step>();
        foreach (var step in statistics.HistogramSteps)
        {
            total += step.RangeRows + step.EqualRows;
            if (step.RangeHighKey is string key)
            {
                steps.Add(new Step(new SqlSortString(key, sortId), step.RangeRows, step.EqualRows, step.AverageRangeRows));
            }
            else if (step.RangeHighKey is not null)
            {
                throw new UnmodeledEstimateException("The histogram of the column does not hold string keys.");
            }
        }

        if (steps.Count == 0 || total <= 0.0 || tableRows <= 0.0)
        {
            throw new UnmodeledEstimateException("The LikeRangeStart and LikeRangeEnd bounds need a histogram with rows.");
        }

        var scale = total / tableRows;
        var histogram = new Histogram(steps[0].Key, steps);
        histogram = FilterGreaterOrEqual(histogram, SqlSortString.FromBytes(low, sortId), scale);
        histogram = FilterLess(histogram, SqlSortString.FromBytes(high, sortId), scale);
        return CardinalityConstants.ClampSelectivity(histogram.Steps.Sum(static step => step.RangeRows + step.EqualRows) / total);
    }

    private static Histogram FilterGreaterOrEqual(Histogram histogram, SqlSortString value, double scale)
    {
        var steps = histogram.Steps;
        if (steps.Count == 0 || histogram.Minimum.CompareTo(value) >= 0)
        {
            return histogram;
        }

        var index = FirstNotBelow(steps, value);
        if (index == steps.Count)
        {
            return histogram with { Steps = [] };
        }

        var step = steps[index];
        var above = 1.0 - Fraction(index > 0 ? steps[index - 1].Key : histogram.Minimum, value, step.Key);
        if (above < 1.0)
        {
            var rows = Floored(above * step.RangeRows, step, scale);
            step = step with { RangeRows = rows, AverageRangeRows = rows > 0.0 ? step.AverageRangeRows : 1.0 };
        }

        return new Histogram(value, [step, .. steps.Skip(index + 1)]);
    }

    private static Histogram FilterLess(Histogram histogram, SqlSortString value, double scale)
    {
        var steps = histogram.Steps;
        if (steps.Count == 0 || steps[^1].Key.CompareTo(value) < 0)
        {
            return histogram;
        }

        if (histogram.Minimum.CompareTo(value) >= 0)
        {
            return histogram with { Steps = [] };
        }

        var index = FirstNotBelow(steps, value);
        var kept = steps.Take(index).ToList();
        var lower = index > 0 ? steps[index - 1].Key : histogram.Minimum;
        if (lower.CompareTo(value) != 0)
        {
            var step = steps[index];
            var fraction = Fraction(lower, value, step.Key);
            if (fraction > 0.0)
            {
                var rows = Floored(fraction * step.RangeRows, step, scale);
                kept.Add(new Step(value, rows, 0.0, rows > 0.0 ? step.AverageRangeRows : 1.0));
            }
        }

        return histogram with { Steps = kept };
    }

    private static int FirstNotBelow(IReadOnlyList<Step> steps, SqlSortString value)
    {
        var low = 0;
        var high = steps.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (steps[middle].Key.CompareTo(value) < 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    private static double Floored(double rows, Step step, double scale) =>
        rows > 0.0 && step.AverageRangeRows * scale > rows
            ? Math.Min(step.AverageRangeRows * scale, step.RangeRows)
            : rows;

    private static double Fraction(SqlSortString lower, SqlSortString value, SqlSortString upper)
    {
        if (value.CompareTo(upper) == 0)
        {
            return 1.0;
        }

        if (value.CompareTo(lower) == 0)
        {
            return 0.0;
        }

        if (!lower.TryKeyBytes(true, out var lowBytes)
            || !value.TryKeyBytes(true, out var valueBytes)
            || !upper.TryKeyBytes(true, out var highBytes)
            || !EngineSqlSortOrder.TryInterpolateLegacy(value.SortId, lowBytes, valueBytes, highBytes, out var fraction))
        {
            throw new UnmodeledEstimateException("The legacy interpolation of a string histogram step is not modelled for these keys.");
        }

        return fraction;
    }
}
