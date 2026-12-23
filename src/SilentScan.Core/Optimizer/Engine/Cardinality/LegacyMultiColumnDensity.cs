using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static class LegacyMultiColumnDensity
{
    private const double SelectiveLimit = 0.9;
    private const double LeastFrequency = 1.0;
    private const double LeastCard = 1.0;
    private const double SkewFrequency = 1.1;
    private const double SkewLimit = 10.0;
    private const double Missing = -1.0;
    private const int MostSetColumns = 65;
    private const int MostKeptFrequencies = 16;
    private const double EqualityGuess = 0.10000000149011612;

    internal sealed record Side(DensityGroup Group, double Rows);

    public static double? GroupDistinct(EngineStatsState stats, IReadOnlyList<ColRefId> columns, bool keyed = false)
    {
        var grouped = LegacyDistinctOutput.GroupingColumns(stats, columns);
        if (grouped.Exists(column => !stats.ColumnStats.TryGetValue(column, out var info)
                || (info.LeadingStats is not { DensityVector.Count: > 0 }
                    && stats.LegacyDensities?.FindDensityByColumn(LegacyJoinDensity.Key(column)) is null))
            || ColumnNames(stats, grouped) is not { } names
            || SideOf(stats) is not { } side)
        {
            return null;
        }

        var rows = side.Rows;
        var distinct = 1.0;
        if (grouped.Count > 0)
        {
            var unique = keyed || (stats.LegacyDensities is null && GroupsOnKey(stats, names));
            distinct = rows <= LeastCard || unique ? rows : DensityDistinct(side.Group, names, rows);
            distinct = Math.Max(1.0, distinct);
        }

        return Math.Min(rows, Math.Max(1.0, Math.Min(distinct, rows)));
    }

    private static bool GroupsOnKey(EngineStatsState stats, List<string> names)
    {
        var table = stats.ColumnStats.Values.Select(static i => i.SourceTable).FirstOrDefault(static t => t is not null);
        if (table is null)
        {
            return false;
        }

        var covered = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        foreach (var (column, info) in stats.ColumnStats)
        {
            if (info.ColumnName is { } name && stats.Constraints.IsConstant(column))
            {
                covered.Add(name);
            }
        }

        return table.Indexes.Any(index => index is { IsUnique: true, IsFiltered: false, IsDisabled: false, KeyColumns.Count: > 0 }
            && index.KeyColumns.All(covered.Contains));
    }

    private static double DensityDistinct(DensityGroup group, List<string> names, double rows)
    {
        var remaining = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var frequencies = new List<double>();
        while (TakeSmallestPrefix(group, remaining) is { } frequency)
        {
            if (frequencies.Count < MostKeptFrequencies)
            {
                frequencies.Add(frequency);
            }
            else if (frequencies.Max() is var largest && largest > frequency)
            {
                frequencies[frequencies.IndexOf(largest)] = frequency;
            }
        }

        frequencies.Sort();
        var distinct = 0.0;
        var previous = rows;
        foreach (var frequency in frequencies)
        {
            var current = Math.Min(frequency, rows);
            if (distinct == 0.0)
            {
                distinct = Math.Max(1.0, rows / current);
            }
            else
            {
                current = LegacyHistogramWalk.UpdatedAverage(rows, current, previous / rows);
                distinct *= Math.Max(1.0, previous / current);
            }

            previous = current;
            distinct = Math.Min(distinct, rows);
        }

        if (remaining.Count == 0)
        {
            return distinct;
        }

        var guess = Math.Max(1.0, rows * EqualityGuess);
        for (var i = 0; i < remaining.Count; i++)
        {
            previous = LegacyHistogramWalk.UpdatedAverage(rows, guess, previous / rows);
            distinct = Math.Min(rows, distinct + ((rows - distinct) / previous));
        }

        return Math.Max(distinct, Math.Sqrt(rows));
    }

    private static double? TakeSmallestPrefix(DensityGroup group, HashSet<string> remaining)
    {
        var best = Missing;
        IReadOnlyList<string>? taken = null;
        var length = 0;
        for (var i = 0; i < group.Count; i++)
        {
            var set = group.ColumnsOf(i);
            var matched = 0;
            while (matched < set.Count && remaining.Contains(set[matched]))
            {
                matched++;
            }

            if (matched == 0)
            {
                continue;
            }

            var frequency = group.ValuesOf(i)[matched - 1];
            if (frequency >= 0.0 && (taken is null || frequency < best || (frequency == best && matched > length)))
            {
                best = frequency;
                taken = set;
                length = matched;
            }
        }

        if (taken is null)
        {
            return null;
        }

        remaining.ExceptWith(taken.Take(length));
        return best;
    }

    public static double? JoinSelectivity(
        EngineStatsState left,
        EngineStatsState right,
        IReadOnlyList<JoinColPredicate> predicates,
        IReadOnlyList<double> selectivities,
        JoinKind kind)
    {
        if (predicates.Count < 2
            || predicates.Any(static p => p.Operator != ComparisonOperator.Equal)
            || ColumnNames(left, predicates.Select(static p => p.LeftCol)) is not { } leftColumns
            || ColumnNames(right, predicates.Select(static p => p.RightCol)) is not { } rightColumns
            || SideOf(left) is not { } leftSide
            || SideOf(right) is not { } rightSide)
        {
            return null;
        }

        var independent = selectivities.Aggregate(1.0, static (product, s) => product * s);
        if (selectivities.Count(static s => s < SelectiveLimit) == 1
            || leftSide.Rows < LeastCard
            || rightSide.Rows < LeastCard)
        {
            return independent;
        }

        var leftFrequency = leftSide.Group.FindMultiColumnDensity(leftColumns)?.Value ?? Missing;
        var rightFrequency = rightSide.Group.FindMultiColumnDensity(rightColumns)?.Value ?? Missing;
        var hasLeft = leftFrequency >= LeastFrequency;
        var hasRight = rightFrequency >= LeastFrequency;
        var semi = kind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi or JoinKind.RightSemi or JoinKind.RightAntiSemi;
        var leftExposed = kind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi;
        double selectivity;
        if (semi)
        {
            if (!hasLeft || !hasRight)
            {
                return independent;
            }

            var smaller = Math.Min(leftSide.Rows / leftFrequency, rightSide.Rows / rightFrequency);
            selectivity = leftExposed
                ? smaller * leftFrequency / leftSide.Rows
                : smaller * rightFrequency / rightSide.Rows;
        }
        else
        {
            var bound = Math.Min(
                hasLeft ? leftFrequency / leftSide.Rows : 1.0,
                hasRight ? rightFrequency / rightSide.Rows : 1.0);
            if (!(hasLeft && hasRight) && bound >= 1.0)
            {
                return independent;
            }

            selectivity = bound;
        }

        selectivity = Math.Min(1.0, selectivity);
        if (leftFrequency >= SkewFrequency && rightFrequency >= SkewFrequency)
        {
            selectivity = Math.Min(1.0, selectivity * JoinSkewFactor(left, right, leftSide, rightSide, predicates, selectivities, kind));
        }

        return selectivity;
    }

    public static double? FilterSelectivity(
        EngineStatsState stats,
        IReadOnlyList<ScalarOp> conjuncts,
        IReadOnlyList<double> selectivities)
    {
        var equalities = new List<(ColRefId Column, int Conjunct)>();
        for (var i = 0; i < conjuncts.Count; i++)
        {
            var column = conjuncts[i] switch
            {
                ScaComp { Operator: ComparisonOperator.Equal, Left: ScaColRef l, Right: ScaConst or ScaParam } => l.ColRef,
                ScaComp { Operator: ComparisonOperator.Equal, Left: ScaConst or ScaParam, Right: ScaColRef r } => r.ColRef,
                _ => (ColRefId?)null,
            };
            if (column is { } found && stats.ColumnStats.ContainsKey(found))
            {
                equalities.Add((found, i));
            }
        }

        if (equalities.Count < 2)
        {
            return null;
        }

        var leader = equalities[0].Column;
        var grouped = equalities.Where((e, i) => i == 0 || e.Column != leader).ToList();
        if (grouped.Count < 2
            || stats.LegacyDensities is not null
            || ColumnNames(stats, grouped.Select(static e => e.Column)) is not { } columns
            || SideOf(stats) is not { } side)
        {
            return null;
        }

        var all = selectivities.Aggregate(1.0, static (product, s) => product * s);
        if (grouped.Count(e => selectivities[e.Conjunct] < SelectiveLimit) == 1)
        {
            return all;
        }

        if (side.Rows < LeastCard
            || side.Group.FindMultiColumnDensity(columns) is not { } match
            || match.Value < LeastFrequency)
        {
            return null;
        }

        var selectivity = Math.Min(1.0, match.Value / side.Rows);
        selectivity = Math.Min(1.0, selectivity * FilterSkewFactor(stats, side, match, grouped, selectivities));
        var members = grouped.Select(static e => e.Conjunct).ToHashSet();
        for (var i = 0; i < selectivities.Count; i++)
        {
            if (!members.Contains(i))
            {
                selectivity *= selectivities[i];
            }
        }

        return Math.Min(selectivity, selectivities.Min());
    }

    internal static bool IsSkewedJoin(
        EngineStatsState left,
        EngineStatsState right,
        IReadOnlyList<JoinColPredicate> predicates,
        IReadOnlyList<double> selectivities) =>
        SideOf(left) is { } leftSide
        && SideOf(right) is { } rightSide
        && JoinSkewFactor(left, right, leftSide, rightSide, predicates, selectivities, JoinKind.Inner) != 1.0;

    private static double JoinSkewFactor(
        EngineStatsState left,
        EngineStatsState right,
        Side leftSide,
        Side rightSide,
        IReadOnlyList<JoinColPredicate> predicates,
        IReadOnlyList<double> selectivities,
        JoinKind kind)
    {
        var best = 1.0;
        var factor = 1.0;
        for (var i = 0; i < predicates.Count; i++)
        {
            if (!left.ColumnStats.TryGetValue(predicates[i].LeftCol, out var leftInfo)
                || !right.ColumnStats.TryGetValue(predicates[i].RightCol, out var rightInfo)
                || leftInfo.LeadingStats is not { HistogramSteps.Count: > 0 }
                || rightInfo.LeadingStats is not { HistogramSteps.Count: > 0 }
                || GroupKey(left, predicates[i].LeftCol) is not { } leftName
                || GroupKey(right, predicates[i].RightCol) is not { } rightName
                || leftSide.Group.FindDensityByColumn(leftName) is not { } leftFrequency
                || rightSide.Group.FindDensityByColumn(rightName) is not { } rightFrequency
                || leftFrequency <= 0.0
                || rightFrequency <= 0.0)
            {
                continue;
            }

            var smaller = Math.Min(leftSide.Rows / leftFrequency, rightSide.Rows / rightFrequency);
            var expected = kind switch
            {
                JoinKind.LeftSemi or JoinKind.LeftAntiSemi => smaller * leftFrequency / leftSide.Rows,
                JoinKind.RightSemi or JoinKind.RightAntiSemi => smaller * rightFrequency / rightSide.Rows,
                _ => smaller * (leftFrequency / leftSide.Rows) * (rightFrequency / rightSide.Rows),
            };
            expected = Math.Min(1.0, expected);
            var actual = selectivities[i];
            var ratio = double.MaxValue;
            if (actual > expected)
            {
                ratio = actual / expected;
            }
            else if (actual > 0.0)
            {
                ratio = expected / actual;
            }

            if (ratio > best)
            {
                best = ratio;
                factor = actual / expected;
            }
        }

        return best > SkewLimit ? factor : 1.0;
    }

    private static double FilterSkewFactor(
        EngineStatsState stats,
        Side side,
        DensityMatch match,
        List<(ColRefId Column, int Conjunct)> grouped,
        IReadOnlyList<double> selectivities)
    {
        var best = -1.0;
        var position = 0;
        var histogram = 0.0;
        var density = 0.0;
        for (var i = 0; i < grouped.Count; i++)
        {
            var info = stats.ColumnStats[grouped[i].Column];
            if (info.LeadingStats is not { HistogramSteps.Count: > 0, DensityVector.Count: > 0 } statistics)
            {
                return 1.0;
            }

            var estimated = Math.Min(Math.Max(selectivities[grouped[i].Conjunct] * stats.BaseRowCount, 1.0), stats.BaseRowCount);
            var average = info.IsUnique ? 1.0 : stats.BaseRowCount * statistics.DensityVector[0].AllDensity;
            if (estimated <= 0.0 || average <= 0.0)
            {
                return 1.0;
            }

            var ratio = estimated > average ? estimated / average : average / estimated;
            if (ratio > best)
            {
                best = ratio;
                position = match.Positions[i];
                histogram = estimated;
                density = average;
            }
        }

        if (best <= SkewLimit)
        {
            return 1.0;
        }

        if (position == 0)
        {
            return histogram / density;
        }

        var frequencies = side.Group.ValuesOf(match.SetIndex);
        return frequencies[position - 1] / frequencies[position] * histogram / side.Rows;
    }

    private static List<string>? ColumnNames(EngineStatsState stats, IEnumerable<ColRefId> columns)
    {
        var names = new List<string>();
        foreach (var column in columns)
        {
            if (GroupKey(stats, column) is not { } name)
            {
                return null;
            }

            names.Add(name);
        }

        return names;
    }

    private static string? GroupKey(EngineStatsState stats, ColRefId column)
    {
        if (!stats.ColumnStats.TryGetValue(column, out var info))
        {
            return null;
        }

        return stats.LegacyDensities is null ? info.ColumnName : LegacyJoinDensity.Key(column);
    }

    internal static (double Predicate, double Distinct) Correlated(
        EngineStatsState stats,
        ColRefId column,
        IReadOnlyList<ColRefId> filteredColumns,
        double selectivity)
    {
        if (SideOf(stats) is not { } side || GroupKey(stats, column) is not { } key)
        {
            return (selectivity, 1.0);
        }

        var filtered = filteredColumns.Select(c => GroupKey(stats, c)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var histograms = filtered.ToDictionary(static name => name, _ => selectivity, StringComparer.OrdinalIgnoreCase);
        (double Unmatched, double InSet, int Set)? best = null;
        var matched = Array.Empty<bool>();
        for (var i = 0; i < side.Group.Count; i++)
        {
            var set = side.Group.ColumnsOf(i);
            if (set.Count < 2 || !string.Equals(set[0], key, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var width = Math.Min(set.Count, MostSetColumns);
            matched = new bool[set.Count];
            var matches = 0;
            foreach (var name in filtered)
            {
                for (var j = width - 1; j >= 0; j--)
                {
                    if (string.Equals(set[j], name, StringComparison.OrdinalIgnoreCase))
                    {
                        matched[j] = true;
                        matches++;
                        break;
                    }
                }
            }

            var (unmatched, inSet) = Correlate(filtered, matched, set, histograms, matches, selectivity);
            if (best is not { } previous || unmatched > previous.Unmatched)
            {
                best = (unmatched, inSet, i);
            }
        }

        if (best is not { } chosen)
        {
            return (selectivity, 1.0);
        }

        var constants = stats.ColumnStats.Keys
            .Where(c => stats.Constraints.IsConstant(c))
            .Select(c => GroupKey(stats, c))
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var columns = side.Group.ColumnsOf(chosen.Set);
        var frequencies = side.Group.ValuesOf(chosen.Set);
        var factor = 1.0;
        for (var k = Math.Min(columns.Count, MostSetColumns) - 1; k >= 1; k--)
        {
            if (frequencies[k] <= 0.0 || frequencies[k - 1] <= 0.0)
            {
                continue;
            }

            if (constants.Contains(columns[k]))
            {
                factor = factor * frequencies[k] / frequencies[k - 1];
            }
            else if (k < matched.Length && matched[k])
            {
                factor *= Math.Max(frequencies[k] / frequencies[k - 1], chosen.InSet);
            }
        }

        return (chosen.Unmatched, factor);
    }

    internal static Side? SideOf(EngineStatsState stats)
    {
        if (stats.LegacyDensities is { } joined)
        {
            return new Side(joined, stats.RowCount);
        }

        if (!stats.IsFilteredLeaf
            || stats.BaseRowCount <= 0.0
            || stats.ColumnStats.Values.Select(static i => i.SourceTable).Distinct().ToList() is not [{ } table])
        {
            return null;
        }

        var loaded = DensityGroup.FromStatistics(table);
        var sets = Enumerable.Range(0, loaded.Count).Select(i => loaded.ColumnsOf(i)).ToList();
        var frequencies = Enumerable.Range(0, loaded.Count)
            .Select(i => loaded.ValuesOf(i).Select(v => v < 0.0 ? Missing : v * stats.BaseRowCount).ToArray())
            .ToList();
        if (stats.RowCount >= stats.BaseRowCount)
        {
            return new Side(new DensityGroup(sets, frequencies), stats.RowCount);
        }

        var selectivity = stats.RowCount / stats.BaseRowCount;
        if (selectivity <= 0.0 || selectivity >= SelectiveLimit)
        {
            var capped = new DensityGroup(sets, frequencies);
            capped.Cap(Math.Max(stats.RowCount, 1.0));
            return new Side(capped, stats.RowCount);
        }

        var filtered = new List<string>();
        var constant = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (column, info) in stats.ColumnStats)
        {
            var domain = stats.Constraints.GetDomain(column);
            if (info.ColumnName is not { } name || JoinCeCalculator.HasNoValueConstraint(domain))
            {
                continue;
            }

            filtered.Add(name);
            if (JoinCeCalculator.IsSinglePoint(domain))
            {
                constant.Add(name);
            }
        }

        var histograms = HistogramSelectivities(stats);
        for (var i = 0; i < sets.Count; i++)
        {
            Rescale(sets[i], frequencies[i], filtered, constant, histograms, selectivity, stats.BaseRowCount);
        }

        return new Side(new DensityGroup(sets, frequencies), stats.RowCount);
    }

    private static Dictionary<string, double> HistogramSelectivities(EngineStatsState stats)
    {
        var histograms = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (column, value) in stats.FilterColumnSelectivities)
        {
            if (stats.ColumnStats.TryGetValue(column, out var info) && info.ColumnName is { } name)
            {
                histograms[name] = value;
            }
        }

        return histograms;
    }

    private static (double Unmatched, double InSet) Correlate(
        List<string> filtered,
        bool[] matched,
        IReadOnlyList<string> set,
        Dictionary<string, double> histograms,
        int matches,
        double selectivity)
    {
        if (matches == 0)
        {
            return (selectivity, 1.0);
        }

        var product = 1.0;
        var withHistogram = 0;
        for (var j = 0; j < matched.Length; j++)
        {
            if (matched[j] && histograms.TryGetValue(set[j], out var value) && !double.IsNaN(value))
            {
                product *= value;
                withHistogram++;
            }
        }

        if (product <= 0.0 || product <= selectivity)
        {
            return (1.0, Math.Pow(selectivity, 1.0 / matches));
        }

        var share = filtered.Count > withHistogram
            ? Math.Pow(selectivity / product, 1.0 / (filtered.Count - withHistogram))
            : 1.0;
        return (
            Math.Pow(share, filtered.Count - matches),
            Math.Pow(product * Math.Pow(share, matches - withHistogram), 1.0 / matches));
    }

    internal static void Rescale(
        IReadOnlyList<string> set,
        double[] frequencies,
        List<string> filtered,
        HashSet<string> constant,
        Dictionary<string, double> histograms,
        double selectivity,
        double rows)
    {
        var width = Math.Min(set.Count, MostSetColumns);
        var matched = new bool[set.Count];
        var matches = 0;
        foreach (var column in filtered)
        {
            for (var j = width - 1; j >= 0; j--)
            {
                if (string.Equals(set[j], column, StringComparison.OrdinalIgnoreCase))
                {
                    matched[j] = true;
                    matches++;
                    break;
                }
            }
        }

        var (unmatched, inSet) = Correlate(filtered, matched, set, histograms, matches, selectivity);
        var factor = 1.0;
        for (var k = set.Count - 1; k >= 1; k--)
        {
            if (frequencies[k] <= 0.0 || frequencies[k - 1] <= 0.0)
            {
                continue;
            }

            if (constant.Contains(set[k]))
            {
                factor = factor * frequencies[k] / frequencies[k - 1];
            }
            else if (matched[k])
            {
                var ratio = frequencies[k] / frequencies[k - 1];
                factor = inSet > ratio ? inSet * factor : frequencies[k] * factor / frequencies[k - 1];
            }

            frequencies[k - 1] = Math.Max(factor * frequencies[k - 1], frequencies[k]);
        }

        var after = Math.Max(rows * unmatched, 1.0);
        for (var k = 0; k < frequencies.Length; k++)
        {
            if (frequencies[k] > 0.0)
            {
                frequencies[k] = LegacyHistogramWalk.UpdatedAverage(rows, frequencies[k], after / rows);
            }
        }
    }
}
