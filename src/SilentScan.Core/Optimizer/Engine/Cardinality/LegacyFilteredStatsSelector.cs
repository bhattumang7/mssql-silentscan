using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed record LegacyReplacedColumn(
    ColRefId Column,
    CatalogStatisticsInfo Statistic,
    IReadOnlyList<double> Reductions,
    bool RestrictedByResidual);

internal sealed record LegacyFilteredOutput(
    IReadOnlyList<LegacyReplacedColumn> Replaced,
    IReadOnlyList<double> SelectSelectivities,
    IReadOnlySet<ColRefId> PredicateColumns);

internal static class LegacyFilteredStatsSelector
{
    private const string NotModelled = "A filtered statistic is combined with the other conjuncts by a strategy that is not modelled.";

    private sealed record Chosen(
        ColRefId Column,
        CatalogStatisticsInfo Statistic,
        ConstraintProperty Filter,
        IReadOnlyList<ScalarOp> FilterConjuncts);

    public static bool TryEstimate(
        EngineStatsState stats,
        IReadOnlyList<ScalarOp> conjuncts,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        Func<EngineStatsState, IReadOnlyList<ScalarOp>, double> estimate,
        out double selectivity,
        out LegacyFilteredOutput? output)
    {
        selectivity = 1.0;
        output = null;
        if (options.Estimator != CardinalityEstimator.Legacy
            || stats.FilteredStats.Count == 0
            || !stats.IsFilteredLeaf
            || stats.HasFilterPredicate
            || stats.RowCount <= 0.0
            || conjuncts.Count == 0)
        {
            return false;
        }

        var inputColumns = ColRefSet.From(stats.ColumnStats.Keys);
        var predicate = conjuncts.Count == 1
            ? conjuncts[0]
            : new ScaLogical(LogicalBoolOp.And, EquatableList.From(conjuncts));
        if (conjuncts.Any(conjunct => conjunct.UsedColRefs().Count != 1 || !conjunct.UsedColRefs().ToList().TrueForAll(stats.ColumnStats.ContainsKey)))
        {
            return false;
        }

        var query = ConstraintProperty.ExtractWithResidual(predicate, inputColumns, null, colRefs, out var residualConjuncts);
        if (residualConjuncts.Count > 0 || query.IsContradiction)
        {
            return false;
        }

        var chosen = Choose(stats, conjuncts, query, colRefs);
        if (chosen.Count == 0)
        {
            return false;
        }

        (selectivity, output) = Apply(stats, conjuncts, chosen, colRefs, options, estimate);
        return true;
    }

    private static List<Chosen> Choose(
        EngineStatsState stats,
        IReadOnlyList<ScalarOp> conjuncts,
        ConstraintProperty query,
        ColRefTable colRefs)
    {
        var bindings = stats.ColumnStats
            .Where(static entry => entry.Value.ColumnName is not null)
            .Select(static entry => new ColumnBinding(entry.Value.ColumnName!, entry.Key))
            .ToList();
        var predicateColumns = conjuncts.SelectMany(static conjunct => conjunct.UsedColRefs().ToList()).ToHashSet();
        var interesting = bindings
            .Where(binding => predicateColumns.Contains(binding.ColRef) || colRefs.HasLoadedStatistics(binding.ColRef))
            .OrderBy(static binding => binding.ColRef.Value);

        var chosen = new List<Chosen>();
        foreach (var column in interesting)
        {
            Chosen? best = null;
            foreach (var statistic in stats.FilteredStats)
            {
                if (statistic.KeyColumns.Count == 0
                    || !string.Equals(statistic.KeyColumns[0], column.ColumnName, StringComparison.OrdinalIgnoreCase)
                    || ConstraintProperty.BindFilterDefinition(statistic.FilterDefinition, bindings, colRefs) is not { } bound)
                {
                    continue;
                }

                var filter = ConstraintProperty.ExtractFromFilterDefinition(statistic.FilterDefinition, bindings, colRefs, out var hasResidual);
                if (filter.Domains.Count == 0)
                {
                    throw new UnmodeledEstimateException("A filtered statistic's filter predicate has no modelled value domain.");
                }

                if (!filter.Domains.Keys.All(predicateColumns.Contains)
                    || hasResidual
                    || !query.Implies(filter)
                    || (best is not null && !filter.Implies(best.Filter)))
                {
                    continue;
                }

                var filterConjuncts = new List<ScalarOp>();
                ScalarOp.CollectConjuncts(ComparisonConstantConversion.Apply(bound, colRefs), filterConjuncts);
                best = new Chosen(column.ColRef, statistic, filter, filterConjuncts);
            }

            if (best is not null)
            {
                chosen.Add(best);
            }
        }

        return chosen;
    }

    private static (double Selectivity, LegacyFilteredOutput Output) Apply(
        EngineStatsState stats,
        IReadOnlyList<ScalarOp> conjuncts,
        List<Chosen> chosen,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        Func<EngineStatsState, IReadOnlyList<ScalarOp>, double> estimate)
    {
        var inputColumns = ColRefSet.From(stats.ColumnStats.Keys);
        var filters = chosen.Aggregate(ConstraintProperty.Empty, static (all, next) => all.Intersect(next.Filter));
        var residual = conjuncts.Where(conjunct => !IsImplied(conjunct, filters, inputColumns, colRefs)).ToList();

        var applied = new Dictionary<ColRefId, List<ScalarOp>>();
        var replaced = new Dictionary<ColRefId, CatalogStatisticsInfo>();
        var card = stats.RowCount;
        var selects = new List<double>();
        var installed = new List<(ColRefId Column, double Prior, int Select)>();
        var priorFiltered = 1.0;
        foreach (var candidate in chosen)
        {
            if (applied.ContainsKey(candidate.Column))
            {
                residual.AddRange(candidate.FilterConjuncts);
                continue;
            }

            if (candidate.Statistic.HistogramSteps.Count == 0)
            {
                throw new UnmodeledEstimateException(NotModelled);
            }

            var filterSelectivity = 1.0;
            var byColumn = candidate.FilterConjuncts.GroupBy(static conjunct => SingleColumn(conjunct)).ToList();
            foreach (var group in byColumn)
            {
                if (replaced.ContainsKey(group.Key))
                {
                    throw new UnmodeledEstimateException(NotModelled);
                }

                var added = group.ToList();
                filterSelectivity *= Conditional(stats, added, applied.GetValueOrDefault(group.Key), estimate);
                if (!applied.TryGetValue(group.Key, out var prior))
                {
                    applied[group.Key] = added;
                }
                else
                {
                    prior.AddRange(added);
                }
            }

            card = replaced.Count == 0
                ? CardSet(HistogramEvaluator.TotalHistogramRows(candidate.Statistic, stats.RowCount), stats.RowCount)
                : CardSet(card * filterSelectivity, stats.RowCount);
            replaced[candidate.Column] = candidate.Statistic;
            installed.Add((candidate.Column, priorFiltered, selects.Count));
            selects.Add(filterSelectivity);
            priorFiltered *= FilteredStatsSelector.FilteredSelectivity(candidate.Statistic, stats.BaseRowCount);
        }

        var residualSelectivity = EstimateResidual(stats, residual, applied, replaced, options, estimate);
        var residualColumns = residual.Select(SingleColumn).ToHashSet();
        var columns = installed
            .Select(entry =>
            {
                var restricted = residualColumns.Contains(entry.Column);
                var reductions = new List<double> { entry.Prior };
                reductions.AddRange(selects.Skip(entry.Select + 1));
                if (!restricted && residual.Count > 0)
                {
                    reductions.Add(residualSelectivity);
                }

                return new LegacyReplacedColumn(entry.Column, replaced[entry.Column], reductions, restricted);
            })
            .ToList();
        if (residual.Count > 0)
        {
            selects.Add(residualSelectivity);
        }

        var predicateColumns = conjuncts.SelectMany(static conjunct => conjunct.UsedColRefs().ToList()).ToHashSet();
        return (
            CardinalityConstants.ClampSelectivity(card * residualSelectivity / stats.RowCount),
            new LegacyFilteredOutput(columns, selects, predicateColumns));
    }

    private static double EstimateResidual(
        EngineStatsState stats,
        List<ScalarOp> residual,
        Dictionary<ColRefId, List<ScalarOp>> applied,
        Dictionary<ColRefId, CatalogStatisticsInfo> replaced,
        CardinalityModelOptions options,
        Func<EngineStatsState, IReadOnlyList<ScalarOp>, double> estimate)
    {
        var plain = new List<ScalarOp>();
        var onFiltered = new List<ScalarOp>();
        foreach (var conjunct in residual)
        {
            var column = SingleColumn(conjunct);
            (applied.ContainsKey(column) || replaced.ContainsKey(column) ? onFiltered : plain).Add(conjunct);
        }

        var residualColumns = residual.Select(SingleColumn).ToHashSet();
        if (stats.MultiColDensities.Any(density =>
                density.Columns.All(residualColumns.Contains)
                && density.Columns.Any(column => applied.ContainsKey(column) || replaced.ContainsKey(column))))
        {
            throw new UnmodeledEstimateException(NotModelled);
        }

        var parts = new List<double>();
        if (plain.Count > 0)
        {
            parts.Add(estimate(stats, plain));
        }

        foreach (var group in onFiltered.GroupBy(static conjunct => SingleColumn(conjunct)))
        {
            var members = group.ToList();
            parts.Add(replaced.TryGetValue(group.Key, out var statistic)
                ? estimate(stats.ScopedToHistogram(group.Key, statistic), members)
                : Conditional(stats, members, applied[group.Key], estimate));
        }

        return FilterCardinalityEstimator.CombineAnd(parts, options);
    }

    private static double Conditional(
        EngineStatsState stats,
        List<ScalarOp> added,
        List<ScalarOp>? prior,
        Func<EngineStatsState, IReadOnlyList<ScalarOp>, double> estimate)
    {
        if (prior is null)
        {
            return estimate(stats, added);
        }

        if (!added.TrueForAll(IsRange) || !prior.TrueForAll(IsRange))
        {
            throw new UnmodeledEstimateException(NotModelled);
        }

        var before = estimate(stats, prior);
        if (before <= 0.0)
        {
            throw new UnmodeledEstimateException(NotModelled);
        }

        return CardinalityConstants.ClampSelectivity(estimate(stats, [.. prior, .. added]) / before);
    }

    private static bool IsRange(ScalarOp conjunct) => conjunct is
        ScaComp { Operator: not ComparisonOperator.NotEqual, Left: ScaColRef, Right: ScaConst }
        or ScaComp { Operator: not ComparisonOperator.NotEqual, Left: ScaConst, Right: ScaColRef }
        or ScaBetween { IsNot: false, Column: ScaColRef }
        or ScaIsNull { IsNotNull: true, Child: ScaColRef };

    private static ColRefId SingleColumn(ScalarOp conjunct)
    {
        var columns = conjunct.UsedColRefs().ToList();
        return columns.Count == 1 ? columns[0] : throw new UnmodeledEstimateException(NotModelled);
    }

    private static bool IsImplied(ScalarOp conjunct, ConstraintProperty filters, ColRefSet inputColumns, ColRefTable colRefs)
    {
        if (conjunct is ScaLike)
        {
            return false;
        }

        var property = ConstraintProperty.ExtractFromScalar(conjunct, inputColumns, colRefs: colRefs);
        return property.Domains.Count > 0 && filters.Implies(property);
    }

    private static double CardSet(double rows, double maximum)
    {
        var card = Math.Min(Math.Max(0.0, rows), maximum);
        return card < 1.0 && maximum >= 1.0 ? 1.0 : card;
    }
}
