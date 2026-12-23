using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static class FilteredStatsCarry
{
    public static EngineStatsState Apply(
        EngineStatsState input,
        EngineStatsState output,
        LegacyFilteredOutput? legacy,
        ConstraintProperty predicate,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        if (legacy is not null)
        {
            return output.WithColumns(LegacyColumns(input, output, legacy, predicate));
        }

        if (options.Estimator != CardinalityEstimator.New || !input.IsFilteredLeaf || input.FilteredStats.Count == 0)
        {
            return output;
        }

        var chosen = FilteredStatsSelector.BestInContext(input, predicate, colRefs);
        return output.WithColumns(output.ColumnStats.Values
            .Select(info => info with { Context = chosen.GetValueOrDefault(info.ColRef) })
            .ToList());
    }

    private static List<ColRefStatInfo> LegacyColumns(
        EngineStatsState input,
        EngineStatsState output,
        LegacyFilteredOutput legacy,
        ConstraintProperty predicate)
    {
        var carried = new List<ColRefStatInfo>();
        foreach (var column in legacy.Replaced)
        {
            var info = output.ColumnStats[column.Column];
            var rows = HistogramEvaluator.TotalHistogramRows(column.Statistic, input.RowCount);
            var restriction = column.RestrictedByResidual ? predicate.GetDomain(column.Column) : null;
            Carry(info, Load(() => JoinCeCalculator.LoadLegacyStatistic(info, column.Statistic, rows, restriction)), column.Reductions);
        }

        var replaced = legacy.Replaced.Select(static column => column.Column).ToHashSet();
        foreach (var (colRef, info) in input.ColumnStats)
        {
            if (!replaced.Contains(colRef) && !legacy.PredicateColumns.Contains(colRef) && info.LeadingStats is { HistogramSteps.Count: > 0 } statistic)
            {
                Carry(
                    output.ColumnStats[colRef],
                    Load(() => JoinCeCalculator.LoadLegacyStatistic(info, statistic, input.BaseRowCount, null)),
                    legacy.SelectSelectivities);
            }
        }

        return carried;

        void Carry(ColRefStatInfo info, (LegacyHistogramWalk Histogram, double ColumnRows)? loaded, IReadOnlyList<double> reductions)
        {
            if (loaded is not { } side)
            {
                return;
            }

            var joined = new LegacyJoinedHistogram(side.Histogram, side.ColumnRows);
            foreach (var selectivity in reductions)
            {
                joined = joined.FilteredBy(selectivity);
            }

            carried.Add(info with { LegacyJoined = joined });
        }
    }

    private static (LegacyHistogramWalk Histogram, double ColumnRows)? Load(Func<(LegacyHistogramWalk Histogram, double ColumnRows)?> load)
    {
        try
        {
            return load();
        }
        catch (UnmodeledEstimateException)
        {
            return null;
        }
    }
}
