using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static class LegacyDistinctOutput
{
    private const double UniqueAverageLimit = 1.1;
    private const double SeenAllUniqueFraction = 0.1;
    private const double BisectionRatio = 1.01;
    private const double CoalesceTolerance = 0.05000000074505806;
    private const double TotalTolerance = 0.01;

    public static List<ColRefId> GroupingColumns(EngineStatsState stats, IReadOnlyList<ColRefId> columns)
    {
        var kept = new List<ColRefId>(columns.Count);
        foreach (var column in columns)
        {
            if (!stats.Constraints.IsConstant(column)
                && !JoinShape.EquivalentColumns(stats, column).Overlaps(kept))
            {
                kept.Add(column);
            }
        }

        return kept;
    }

    public static EngineStatsState Apply(EngineStatsState child, EngineStatsState grouped, IReadOnlyList<ColRefId> columns, double groups)
    {
        var keys = GroupingColumns(child, columns);
        if (keys.Count == 0 || child.RowCount <= 0.0)
        {
            return grouped;
        }

        var selectivity = Math.Clamp(groups / child.RowCount, 0.0, 1.0);
        var carried = new List<ColRefStatInfo>(keys.Count);
        foreach (var column in keys)
        {
            if (child.ColumnStats.TryGetValue(column, out var childInfo)
                && grouped.ColumnStats.TryGetValue(column, out var info)
                && JoinCeCalculator.LegacySide(child, childInfo) is { } loaded)
            {
                var histogram = Histogram(JoinCeCalculator.ReducedByOtherColumns(child, childInfo, loaded).Histogram, child.RowCount, selectivity);
                carried.Add(info with { LegacyJoined = new LegacyJoinedHistogram(histogram, histogram.TotalRows) });
            }
        }

        return grouped.WithColumns(carried).WithLegacyDensities(Densities(child, keys, selectivity));
    }

    private static DensityGroup? Densities(EngineStatsState child, List<ColRefId> keys, double selectivity)
    {
        var outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in keys)
        {
            if (child.LegacyDensities is not null)
            {
                outputs[LegacyJoinDensity.Key(column)] = LegacyJoinDensity.Key(column);
            }
            else if (child.ColumnStats.TryGetValue(column, out var info) && info.ColumnName is { } name)
            {
                outputs[name] = LegacyJoinDensity.Key(column);
            }
        }

        var sets = new List<string[]>();
        var values = new List<double[]>();
        if (LegacyMultiColumnDensity.SideOf(child) is { } side)
        {
            for (var i = 0; i < side.Group.Count; i++)
            {
                var columns = side.Group.ColumnsOf(i);
                var frequencies = side.Group.ValuesOf(i);
                var set = new List<string>(columns.Count);
                var kept = new List<double>(columns.Count);
                while (set.Count < columns.Count && outputs.TryGetValue(columns[set.Count], out var output))
                {
                    var value = frequencies[set.Count];
                    if (value >= 0.0)
                    {
                        value = Math.Max(1.0, value * selectivity);
                        if (kept.Count > 0 && kept[^1] >= 0.0)
                        {
                            value = Math.Min(value, kept[^1]);
                        }
                    }

                    set.Add(output);
                    kept.Add(value);
                }

                if (set.Count > 0)
                {
                    sets.Add([.. set]);
                    values.Add([.. kept]);
                }
            }
        }

        if (keys.Count == 1)
        {
            var single = LegacyJoinDensity.Key(keys[0]);
            if (!sets.Exists(set => string.Equals(set[0], single, StringComparison.OrdinalIgnoreCase)))
            {
                sets.Add([single]);
                values.Add([1.0]);
            }
        }

        return sets.Count == 0 ? null : new DensityGroup(sets, values);
    }

    internal static LegacyHistogramWalk Histogram(LegacyHistogramWalk input, double inputRows, double selectivity)
    {
        var total = input.TotalRows;
        if (total <= 0.0)
        {
            return input;
        }

        var groups = 1.0;
        var distinct = LegacyAggregateHistogram.CardDistinct(input, inputRows);
        if (distinct >= 1.0)
        {
            var frequency = Math.Max(1.0, inputRows / distinct);
            var outputRows = Math.Max(1.0, inputRows * selectivity);
            var grouped = Math.Max(1.0, Math.Min(frequency, inputRows / outputRows));
            groups = RowsPerValue(inputRows, frequency, grouped);
        }

        var changed = false;
        var steps = input.AggregateSteps()
            .Select(step =>
            {
                var (range, average, equal, converted) = Converted(
                    (step.RangeRows, step.AverageRangeRows, step.EqualRows), inputRows, selectivity, groups, total);
                changed |= converted;
                return Close(range, step.RangeRows, CoalesceTolerance)
                    && Close(average, step.AverageRangeRows, CoalesceTolerance)
                    && Close(equal, step.EqualRows, CoalesceTolerance)
                        ? step
                        : step with { RangeRows = range, AverageRangeRows = average, EqualRows = equal };
            })
            .ToList();
        var nullRows = input.NullRows;
        if (nullRows > 0.0)
        {
            var (_, _, equal, converted) = Converted((0.0, 1.0, nullRows), inputRows, selectivity, groups, total);
            if (converted)
            {
                nullRows = equal;
                changed = true;
            }
        }

        var output = input.Rerowed(steps, nullRows);
        return changed && !Close(output.TotalRows, total, TotalTolerance) ? output.Normalized(total) : output;
    }

    private static (double Range, double Average, double Equal, bool Changed) Converted(
        (double Range, double Average, double Equal) step,
        double inputRows,
        double selectivity,
        double groups,
        double total)
    {
        var (range, average, equal) = step;
        var changed = false;
        if (average > 1.0)
        {
            var updated = Math.Max(1.0, Math.Min(average * selectivity, groups));
            range *= Math.Min(1.0, updated / average);
            average = updated;
            changed = true;
        }

        var scaled = equal / total * inputRows;
        if (scaled > 1.0)
        {
            var updated = Math.Max(1.0, Math.Min(scaled * selectivity, groups));
            equal *= Math.Min(1.0, updated / scaled);
            changed = true;
        }
        else if (average > 1.0)
        {
            average = Math.Max(1.0, average * selectivity);
        }

        return (range, average, equal, changed);
    }

    internal static double RowsPerValue(double inputRows, double inputFrequency, double outputFrequency)
    {
        if (outputFrequency < UniqueAverageLimit)
        {
            return 1.0;
        }

        if (outputFrequency > 1.0 / SeenAllUniqueFraction)
        {
            return inputFrequency / outputFrequency;
        }

        var low = 1.0;
        var high = inputRows;
        while (high / low > BisectionRatio)
        {
            var middle = (high + low) / 2.0;
            if (outputFrequency > LegacyHistogramWalk.UpdatedAverage(inputRows, inputFrequency, middle / inputRows))
            {
                low = middle;
            }
            else
            {
                high = middle;
            }
        }

        return Math.Max(1.0, Math.Min((high + low) / 2.0, inputRows));
    }

    private static bool Close(double first, double second, double tolerance)
    {
        var larger = Math.Max(first, second);
        var smaller = Math.Min(first, second);
        return larger == 0.0 ? smaller == larger : smaller / larger >= 1.0 - tolerance;
    }
}
