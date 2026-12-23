using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

public sealed record FilteredColumnSource(CatalogStatisticsInfo Statistic, double Multiplier, bool IsExact);

public sealed record FilteredStatsDelivery(
    IReadOnlyDictionary<ColRefId, FilteredColumnSource> Columns,
    IReadOnlySet<ColRefId> FilterColumns,
    double FilterSelectivity,
    bool InUse)
{
    public static FilteredStatsDelivery None { get; } =
        new(new Dictionary<ColRefId, FilteredColumnSource>(), new HashSet<ColRefId>(), 1.0, false);
}

internal sealed record ContextStatistic(CatalogStatisticsInfo Statistic, double FilterSelectivity);

public static class FilteredStatsSelector
{
    private sealed record Candidate(
        ColRefId Column,
        CatalogStatisticsInfo Statistic,
        ConstraintProperty Filter,
        double FilterSelectivity,
        double SampleFraction)
    {
        public bool HasHistogram => Statistic.HistogramSteps.Count > 0;

        public long? ModificationCounter => Statistic.Properties?.ModificationCounter;

        public bool ShouldReplace(Candidate other)
        {
            if (!FilterSelectivity.Equals(other.FilterSelectivity))
            {
                return FilterSelectivity < other.FilterSelectivity;
            }

            if (Column == other.Column
                && ModificationCounter is { } own
                && other.ModificationCounter is { } theirs
                && own != theirs)
            {
                return own < theirs;
            }

            return SampleFraction > other.SampleFraction;
        }

        public bool FiltersOnlyItsColumn => Filter.Domains.Keys.All(key => key == Column);

        public bool IsIndependentOf(ConstraintProperty query) =>
            SampleFraction > 0.0 && Filter.Domains.All(entry => entry.Value.Implies(query.Domains[entry.Key]));
    }

    public static FilteredStatsDelivery Deliver(
        EngineStatsState stats,
        ScalarOp predicate,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(stats);
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(colRefs);
        ArgumentNullException.ThrowIfNull(options);

        if (options.Estimator == CardinalityEstimator.Legacy || stats.FilteredStats.Count == 0)
        {
            return FilteredStatsDelivery.None;
        }

        var queryConstraint = ConstraintProperty.ExtractWithResidual(predicate, ColRefSet.From(stats.ColumnStats.Keys), null, colRefs, out _);
        if (queryConstraint.IsContradiction || queryConstraint.Domains.Count == 0)
        {
            return FilteredStatsDelivery.None;
        }

        var candidates = AcceptedCandidates(stats, predicate, queryConstraint, colRefs, options);
        return candidates.Count == 0 ? FilteredStatsDelivery.None : Choose(candidates, queryConstraint);
    }

    private static List<Candidate> AcceptedCandidates(
        EngineStatsState stats,
        ScalarOp predicate,
        ConstraintProperty queryConstraint,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        var bindings = new List<ColumnBinding>(stats.ColumnStats.Count);
        foreach (var (cid, info) in stats.ColumnStats)
        {
            if (info.ColumnName is not null)
            {
                bindings.Add(new ColumnBinding(info.ColumnName, cid));
            }
        }

        var requested = predicate.UsedColRefs().ToList();
        var candidates = new List<Candidate>();
        foreach (var filtered in stats.FilteredStats)
        {
            var leading = filtered.KeyColumns.Count > 0 ? filtered.KeyColumns[0] : null;
            var binding = bindings.Find(b => string.Equals(b.ColumnName, leading, StringComparison.OrdinalIgnoreCase));
            if (binding is null || !requested.Contains(binding.ColRef) || string.IsNullOrWhiteSpace(filtered.FilterDefinition))
            {
                continue;
            }

            var filter = ConstraintProperty.ExtractFromFilterDefinition(filtered.FilterDefinition, bindings, colRefs, out var hasResidual);
            if (filter.Domains.Count == 0)
            {
                throw new UnmodeledEstimateException("A filtered statistic's filter predicate has no modelled value domain.");
            }

            if (hasResidual
                || !queryConstraint.Implies(filter)
                || (options.EffectiveCompatibilityLevel < 130 && filter.Domains.ContainsKey(binding.ColRef)))
            {
                continue;
            }

            candidates.Add(Describe(binding.ColRef, filtered, filter, stats));
        }

        return candidates;
    }

    internal static double FilteredSelectivity(CatalogStatisticsInfo statistic, double baseRows)
    {
        var rows = statistic.Properties?.Rows ?? 0;
        var unfiltered = (double)(statistic.Properties?.UnfilteredRows ?? 0);
        if (unfiltered <= 0.0)
        {
            unfiltered = baseRows;
        }

        return rows == 0 || unfiltered <= 0.0 ? 1.0 : rows / unfiltered;
    }

    internal static Dictionary<ColRefId, ContextStatistic> BestInContext(EngineStatsState stats, ConstraintProperty context, ColRefTable colRefs)
    {
        var bindings = stats.ColumnStats
            .Where(static entry => entry.Value.ColumnName is not null)
            .Select(static entry => new ColumnBinding(entry.Value.ColumnName!, entry.Key))
            .ToList();
        var chosen = new Dictionary<ColRefId, ContextStatistic>();
        foreach (var binding in bindings)
        {
            Candidate? best = null;
            foreach (var filtered in stats.FilteredStats)
            {
                if (filtered.KeyColumns.Count == 0
                    || !string.Equals(filtered.KeyColumns[0], binding.ColumnName, StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(filtered.FilterDefinition))
                {
                    continue;
                }

                var filter = ConstraintProperty.ExtractFromFilterDefinition(filtered.FilterDefinition, bindings, colRefs, out var hasResidual);
                if (hasResidual
                    || filter.Domains.Count == 0
                    || !filter.Domains.Keys.All(context.Domains.ContainsKey)
                    || !context.Implies(filter))
                {
                    continue;
                }

                var candidate = Describe(binding.ColRef, filtered, filter, stats);
                if (best is null || candidate.ShouldReplace(best))
                {
                    best = candidate;
                }
            }

            if (best is { HasHistogram: true })
            {
                chosen[binding.ColRef] = new ContextStatistic(best.Statistic, best.FilterSelectivity);
            }
        }

        return chosen;
    }

    private static Candidate Describe(ColRefId column, CatalogStatisticsInfo statistic, ConstraintProperty filter, EngineStatsState stats)
    {
        var rows = statistic.Properties?.Rows ?? 0;
        var filterSelectivity = FilteredSelectivity(statistic, stats.BaseRowCount);
        var sampleFraction = rows == 0 ? 0.0 : Math.Min(1.0, (statistic.Properties?.RowsSampled ?? 0) / (double)rows);
        return new Candidate(column, statistic, filter, filterSelectivity, sampleFraction);
    }

    private static FilteredStatsDelivery Choose(List<Candidate> candidates, ConstraintProperty queryConstraint)
    {
        var ordered = Rank(candidates);
        RequireDeterminedOrder(ordered);

        var delivered = new Dictionary<ColRefId, FilteredColumnSource>();
        var covered = new HashSet<ColRefId>();
        var used = new HashSet<ColRefId>();
        var selectivity = 1.0;
        foreach (var candidate in ordered)
        {
            if (used.Contains(candidate.Column) || !covered.Add(candidate.Column))
            {
                continue;
            }

            if (candidate.IsIndependentOf(queryConstraint))
            {
                var filterColumns = candidate.Filter.Domains.Keys.ToList();
                if (!filterColumns.Exists(used.Contains))
                {
                    selectivity *= candidate.FilterSelectivity;
                    used.UnionWith(filterColumns);
                    foreach (var column in filterColumns)
                    {
                        delivered.Remove(column);
                    }
                }
                else if (!candidate.FiltersOnlyItsColumn && !filterColumns.TrueForAll(used.Contains))
                {
                    throw new UnmodeledEstimateException("A filtered statistic whose filter partly overlaps an applied filter is not modelled.");
                }
            }

            if (!used.Contains(candidate.Column) && candidate.HasHistogram)
            {
                delivered[candidate.Column] = new FilteredColumnSource(candidate.Statistic, 1.0, false);
            }
        }

        foreach (var own in ordered.Where(c => c.HasHistogram && c.FiltersOnlyItsColumn && !used.Contains(c.Column)).GroupBy(static c => c.Column))
        {
            var best = own.First();
            delivered[best.Column] = new FilteredColumnSource(best.Statistic, best.FilterSelectivity, best.IsIndependentOf(queryConstraint));
        }

        return new FilteredStatsDelivery(delivered, used, selectivity, true);
    }

    private static List<Candidate> Rank(List<Candidate> inserted)
    {
        var heap = new List<Candidate>(inserted.Count + 1) { inserted[0] };
        foreach (var candidate in inserted)
        {
            heap.Add(candidate);
            var slot = heap.Count - 1;
            while (slot >= 2 && candidate.ShouldReplace(heap[slot / 2]))
            {
                heap[slot] = heap[slot / 2];
                slot /= 2;
            }

            heap[slot] = candidate;
        }

        var ordered = new List<Candidate>(inserted.Count);
        while (heap.Count > 1)
        {
            ordered.Add(heap[1]);
            var last = heap[^1];
            heap.RemoveAt(heap.Count - 1);
            if (heap.Count > 1)
            {
                SiftDown(heap, last);
            }
        }

        return ordered;
    }

    private static void SiftDown(List<Candidate> heap, Candidate last)
    {
        var count = heap.Count - 1;
        var slot = 1;
        while (slot <= count / 2)
        {
            var child = slot * 2;
            if (child < count && heap[child + 1].ShouldReplace(heap[child]))
            {
                child++;
            }

            if (last.ShouldReplace(heap[child]))
            {
                break;
            }

            heap[slot] = heap[child];
            slot = child;
        }

        heap[slot] = last;
    }

    private static void RequireDeterminedOrder(List<Candidate> ordered)
    {
        var built = ordered.Where(static c => c.HasHistogram).ToList();
        for (var i = 0; i < built.Count; i++)
        {
            for (var j = i + 1; j < built.Count; j++)
            {
                if (built[i].Column == built[j].Column
                    && built[i].FilterSelectivity.Equals(built[j].FilterSelectivity)
                    && (built[i].ModificationCounter is null || built[j].ModificationCounter is null))
                {
                    throw new UnmodeledEstimateException("Two filtered statistics rank equally and their order is not modelled.");
                }
            }
        }
    }

    public static double EstimateWithFilteredStat(
        CatalogStatisticsInfo filteredStat,
        EngineStatsState stats,
        ColRefId colRef,
        ComparisonOperator op,
        object? value,
        CardinalityModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(filteredStat);
        ArgumentNullException.ThrowIfNull(stats);
        ArgumentNullException.ThrowIfNull(options);

        var fraction = Describe(colRef, filteredStat, ConstraintProperty.Empty, stats).FilterSelectivity;
        return CardinalityConstants.ClampSelectivity(EstimateInFilteredHistogram(filteredStat, stats, op, value, options) * fraction);
    }

    private static double EstimateInFilteredHistogram(
        CatalogStatisticsInfo filteredStat,
        EngineStatsState stats,
        ComparisonOperator op,
        object? value,
        CardinalityModelOptions options)
    {
        var filteredTotal = filteredStat.Properties?.Rows ?? stats.BaseRowCount;

        return op switch
        {
            ComparisonOperator.Equal => EngineHistogramCalculator.EvaluateEquality(filteredStat, value, filteredTotal, options),
            ComparisonOperator.LessThan => EngineHistogramCalculator.EvaluateInterval(filteredStat, null, false, value, false, filteredTotal, options),
            ComparisonOperator.LessThanOrEqual => EngineHistogramCalculator.EvaluateInterval(filteredStat, null, false, value, true, filteredTotal, options),
            ComparisonOperator.GreaterThan => EngineHistogramCalculator.EvaluateInterval(filteredStat, value, false, null, false, filteredTotal, options),
            ComparisonOperator.GreaterThanOrEqual => EngineHistogramCalculator.EvaluateInterval(filteredStat, value, true, null, false, filteredTotal, options),
            _ => CardinalityConstants.SelectivityEqual,
        };
    }
}
