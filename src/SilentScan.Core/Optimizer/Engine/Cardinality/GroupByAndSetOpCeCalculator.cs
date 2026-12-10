using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

public static class GroupByAndSetOpCeCalculator
{
    public static (double EstimatedRows, EngineStatsState OutputStats) EstimateGroupBy(
        EngineStatsState childStats,
        IReadOnlyList<ColRefId> groupByCols,
        bool hasGroupingSets,
        CardinalityModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(childStats);
        ArgumentNullException.ThrowIfNull(groupByCols);
        ArgumentNullException.ThrowIfNull(options);

        double estGroups;
        if (groupByCols.Count == 0 && !hasGroupingSets)
        {
            estGroups = 1.0;
        }
        else if (groupByCols.Count >= 2 && childStats.TryFindMultiColDensity(groupByCols, out var allDensity))
        {
            var rawGroups = 1.0 / Math.Max(1e-12, allDensity);
            estGroups = Math.Min(Math.Max(1.0, childStats.RowCount), rawGroups);
        }
        else if (groupByCols.Count == 1 && childStats.ColumnStats.TryGetValue(groupByCols[0], out var singleInfo))
        {
            estGroups = Math.Min(Math.Max(1.0, childStats.RowCount), Math.Max(1.0, singleInfo.DistinctCount));
        }
        else if (groupByCols.Count > 1)
        {
            var distincts = new List<double>(groupByCols.Count);
            foreach (var col in groupByCols)
            {
                var d = childStats.ColumnStats.TryGetValue(col, out var info)
                    ? Math.Max(1.0, info.DistinctCount)
                    : Math.Sqrt(Math.Max(1.0, childStats.RowCount));
                distincts.Add(d);
            }

            if (options.Estimator == CardinalityEstimator.New)
            {
                var sorted = distincts.OrderByDescending(d => d).ToList();
                var combined = sorted[0];
                var exp = 0.5;
                for (var i = 1; i < sorted.Count && i < 4; i++)
                {
                    combined *= Math.Pow(sorted[i], exp);
                    exp *= 0.5;
                }

                estGroups = Math.Min(Math.Max(1.0, childStats.RowCount), combined);
            }
            else
            {
                var prod = distincts.Aggregate(1.0, (acc, d) => acc * d);
                estGroups = Math.Min(Math.Max(1.0, childStats.RowCount), prod);
            }
        }
        else
        {
            estGroups = GroupByAndTopCardinalityEstimator.CardGuessedDistinctCount(childStats.RowCount, groupByCols.Count);
        }

        if (hasGroupingSets && groupByCols.Count > 0)
        {
            estGroups = Math.Min(Math.Max(1.0, childStats.RowCount) * 2.0, estGroups * Math.Min(8.0, groupByCols.Count + 1.0));
        }

        estGroups = CardinalityConstants.ApplyRowFloor(estGroups, options.DisableOneRowFloor);
        return (estGroups, childStats.ScaleRows(estGroups));
    }

    public static (double EstimatedRows, EngineStatsState OutputStats) EstimateTop(
        EngineStatsState childStats,
        RelTop top,
        CardinalityModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(childStats);
        ArgumentNullException.ThrowIfNull(top);
        ArgumentNullException.ThrowIfNull(options);

        var estRows = GroupByAndTopCardinalityEstimator.EstimateTop(
            childStats.RowCount,
            top.ConstantCount,
            top.Percent,
            top.Offset,
            top.IsVariable,
            options);
        if (top.WithTies && estRows > 0.0 && estRows < childStats.RowCount)
        {
            estRows = Math.Min(childStats.RowCount, estRows * 1.1);
        }

        return (estRows, childStats.ScaleRows(estRows));
    }

    public static (double EstimatedRows, EngineStatsState OutputStats) EstimateUnionAll(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        IReadOnlyList<UnionColumnMap> mappings,
        CardinalityModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(leftStats);
        ArgumentNullException.ThrowIfNull(rightStats);
        ArgumentNullException.ThrowIfNull(mappings);
        ArgumentNullException.ThrowIfNull(options);

        var totalRows = CardinalityConstants.ApplyRowFloor(leftStats.RowCount + rightStats.RowCount, options.DisableOneRowFloor);
        var cols = new Dictionary<ColRefId, ColRefStatInfo>(mappings.Count);

        foreach (var map in mappings)
        {
            leftStats.ColumnStats.TryGetValue(map.LeftCol, out var lInfo);
            rightStats.ColumnStats.TryGetValue(map.RightCol, out var rInfo);
            var combinedDistinct = Math.Clamp(
                (lInfo?.DistinctCount ?? 1.0) + (rInfo?.DistinctCount ?? 1.0),
                1.0,
                Math.Max(1.0, totalRows));
            var nullFrac = ((lInfo?.NullFraction ?? 0.0) + (rInfo?.NullFraction ?? 0.0)) * 0.5;
            cols[map.OutputCol] = new ColRefStatInfo(
                map.OutputCol,
                lInfo?.SourceTable ?? rInfo?.SourceTable,
                lInfo?.ColumnName ?? rInfo?.ColumnName,
                null,
                combinedDistinct,
                nullFrac,
                Math.Max(lInfo?.AvgLength ?? 8.0, rInfo?.AvgLength ?? 8.0),
                IsUnique: false,
                IsAscendingKey: false);
        }

        var outStats = new EngineStatsState(
            totalRows,
            Math.Max(1.0, totalRows),
            cols,
            [],
            [],
            ConstraintProperty.Empty);
        return (totalRows, outStats);
    }
}
