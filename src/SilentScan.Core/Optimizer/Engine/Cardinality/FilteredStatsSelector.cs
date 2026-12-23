using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

public static class FilteredStatsSelector
{
    public static CatalogStatisticsInfo? TrySelectBestFilteredStat(
        EngineStatsState stats,
        ColRefId targetCol,
        ScalarOp fullPredicate,
        ColRefTable colRefs) =>
        TrySelectBestFilteredStat(stats, targetCol, fullPredicate, colRefs, out _, out _);

    public static CatalogStatisticsInfo? TrySelectBestFilteredStat(
        EngineStatsState stats,
        ColRefId targetCol,
        ScalarOp fullPredicate,
        ColRefTable colRefs,
        out ConstraintProperty? bestFilter,
        out int impliedCount)
    {
        bestFilter = null;
        impliedCount = 0;
        ArgumentNullException.ThrowIfNull(stats);
        ArgumentNullException.ThrowIfNull(fullPredicate);
        ArgumentNullException.ThrowIfNull(colRefs);

        if (stats.FilteredStats.Count == 0 || !stats.ColumnStats.TryGetValue(targetCol, out var targetInfo))
        {
            return null;
        }

        var targetColName = targetInfo.ColumnName;
        if (targetColName is null)
        {
            return null;
        }

        var queryConstraint = ConstraintProperty
            .ExtractWithResidual(fullPredicate, ColRefSet.From(stats.ColumnStats.Keys), null, colRefs, out _)
            .Intersect(stats.Constraints);
        if (queryConstraint.IsContradiction || queryConstraint.Domains.Count == 0)
        {
            return null;
        }

        var bindings = new List<ColumnBinding>(stats.ColumnStats.Count);
        foreach (var (cid, info) in stats.ColumnStats)
        {
            if (info.ColumnName is not null)
            {
                bindings.Add(new ColumnBinding(info.ColumnName, cid));
            }
        }

        CatalogStatisticsInfo? best = null;

        foreach (var fStat in stats.FilteredStats)
        {
            var leadingCol = fStat.KeyColumns.Count > 0 ? fStat.KeyColumns[0] : null;
            if (leadingCol is null
                || !string.Equals(leadingCol, targetColName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(fStat.FilterDefinition))
            {
                continue;
            }

            var filterConstraint = ConstraintProperty.ExtractFromFilterDefinition(fStat.FilterDefinition, bindings, colRefs, out var hasResidual);
            if (filterConstraint.Domains.Count == 0)
            {
                throw new UnmodeledEstimateException("A filtered statistic's filter predicate has no modelled value domain.");
            }

            if (hasResidual || !queryConstraint.Implies(filterConstraint))
            {
                continue;
            }

            impliedCount++;
            if (bestFilter is null || filterConstraint.Implies(bestFilter))
            {
                best = fStat;
                bestFilter = filterConstraint;
            }
        }

        return best;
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

        var filteredTotal = filteredStat.Properties?.Rows ?? stats.BaseRowCount;
        var unfilteredTotal = Math.Max(1.0, stats.BaseRowCount);
        var filterFraction = Math.Clamp(filteredTotal / unfilteredTotal, 0.0, 1.0);

        var localSel = op switch
        {
            ComparisonOperator.Equal => EngineHistogramCalculator.EvaluateEquality(filteredStat, value, filteredTotal, options),
            ComparisonOperator.LessThan => EngineHistogramCalculator.EvaluateInterval(filteredStat, null, false, value, false, filteredTotal, options),
            ComparisonOperator.LessThanOrEqual => EngineHistogramCalculator.EvaluateInterval(filteredStat, null, false, value, true, filteredTotal, options),
            ComparisonOperator.GreaterThan => EngineHistogramCalculator.EvaluateInterval(filteredStat, value, false, null, false, filteredTotal, options),
            ComparisonOperator.GreaterThanOrEqual => EngineHistogramCalculator.EvaluateInterval(filteredStat, value, true, null, false, filteredTotal, options),
            _ => CardinalityConstants.SelectivityEqual,
        };

        return CardinalityConstants.ClampSelectivity(localSel * filterFraction);
    }
}
