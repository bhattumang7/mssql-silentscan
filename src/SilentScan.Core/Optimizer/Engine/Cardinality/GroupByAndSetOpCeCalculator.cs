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
        CardinalityModelOptions options,
        IReadOnlyList<IReadOnlyList<ColRefId>>? groupingSets = null,
        bool keyed = false,
        bool unionDistinct = false)
    {
        ArgumentNullException.ThrowIfNull(childStats);
        ArgumentNullException.ThrowIfNull(groupByCols);
        ArgumentNullException.ThrowIfNull(options);

        if (childStats.FilteredOuterJoin is { } filteredJoin
            && (groupByCols.Any(column => !childStats.ColumnStats.ContainsKey(column) && filteredJoin.ColumnStats.ContainsKey(column))
                || (options.EffectiveCompatibilityLevel < Algebrizer.QueryNormalizer.FirstCompatibilityLevelWithAntiSemiReduction
                    && groupByCols.Count > 0
                    && groupByCols.All(filteredJoin.ColumnStats.ContainsKey))))
        {
            childStats = filteredJoin;
        }

        if (hasGroupingSets)
        {
            if (groupingSets is null)
            {
                throw new UnmodeledEstimateException("GROUP BY with grouping sets whose set list is not a plain column rollup, cube or grouping sets is not modelled.");
            }

            var total = groupingSets.Count < MaxExpandedGroupingSets
                ? groupingSets.Sum(set => set.Count == 0 ? 1.0 : EstimateGroupBy(childStats, set, false, options).EstimatedRows)
                : EstimateWithGroupingSetList(childStats, groupByCols, groupingSets, options);
            total = CardinalityConstants.ApplyRowFloor(total, options.DisableOneRowFloor);
            return (total, childStats.ScaleRows(total));
        }

        double estGroups;
        if (groupByCols.Count == 0)
        {
            estGroups = 1.0;
        }
        else if (JoinCollectionDistinct.TryEstimate(childStats, groupByCols, true, options) is { } joinDistinct)
        {
            estGroups = joinDistinct;
        }
        else if (options.Estimator == CardinalityEstimator.Legacy && groupByCols.All(c => childStats.Constraints.IsConstant(c)))
        {
            estGroups = 1.0;
        }
        else if (WithoutComputedConstants(childStats, groupByCols, options) is { } varying)
        {
            estGroups = varying.Count == 0 ? 1.0 : EstimateGroupBy(childStats, varying, false, options).EstimatedRows;
        }
        else if (UnionCollectionDistinct(childStats, groupByCols, options) is { } unionCollectionDistinct)
        {
            estGroups = unionCollectionDistinct;
        }
        else if (JoinCeCalculator.UsesCollectionDistinct(childStats, groupByCols, options))
        {
            var requested = ColRefSet.From(groupByCols.Where(c => !childStats.Constraints.IsConstant(c)));
            estGroups = requested.IsEmpty
                ? CardUtilSql12.CardDistinct(DistinctPlanKind.Trivial, true, childStats.RowCount, () => childStats.RowCount, () => childStats.RowCount)
                : JoinCeCalculator.LeafColumnsDistinct(childStats, requested, true, options);
        }
        else if (SoleGroupingColumnHistogramDistinct(childStats, groupByCols, options) is { } soleDistinct)
        {
            estGroups = Math.Min(Math.Max(1.0, childStats.RowCount), soleDistinct);
        }
        else if (options.Estimator == CardinalityEstimator.Legacy
            && !HasRobustHistogramDistinct(childStats, groupByCols, options)
            && LegacyMultiColumnDensity.GroupDistinct(childStats, groupByCols, keyed) is { } densityDistinct)
        {
            estGroups = densityDistinct;
        }
        else if (groupByCols.Count == 1 && childStats.ColumnStats.TryGetValue(groupByCols[0], out var singleInfo))
        {
            var distinct = LegacyHistogramDistinct(childStats, singleInfo, options)
                ?? ColumnDistinct(childStats, groupByCols[0], singleInfo, options);
            estGroups = Math.Min(Math.Max(1.0, childStats.RowCount), distinct);
        }
        else if (groupByCols.Count > 1)
        {
            var (matchedDensities, remainingCols) = childStats.PartitionMultiColDensities(groupByCols);
            if (matchedDensities.Count == 1 && remainingCols.Count == 0)
            {
                var rawGroups = 1.0 / Math.Max(1e-12, matchedDensities[0].AllDensity);
                var scaled = GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(
                    childStats.BaseRowCount, rawGroups, childStats.RowCount, options.Estimator);
                estGroups = Math.Min(Math.Max(1.0, childStats.RowCount), scaled);
            }
            else
            {
                var distincts = new List<double>(matchedDensities.Count + remainingCols.Count);
                foreach (var dv in matchedDensities)
                {
                    var rawGroups = 1.0 / Math.Max(1e-12, dv.AllDensity);
                    var scaled = GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(
                        childStats.BaseRowCount, rawGroups, childStats.RowCount, options.Estimator);
                    distincts.Add(Math.Min(Math.Max(1.0, childStats.RowCount), scaled));
                }

                foreach (var col in remainingCols)
                {
                    var d = childStats.ColumnStats.TryGetValue(col, out var info)
                        ? ColumnDistinct(childStats, col, info, options)
                        : Math.Sqrt(Math.Max(1.0, childStats.RowCount));
                    distincts.Add(d);
                }

                estGroups = distincts.Count == 1
                    ? distincts[0]
                    : GroupByAndTopCardinalityEstimator.CombineDistinctCounts(childStats.RowCount, distincts, options);
            }
        }
        else
        {
            estGroups = GroupByAndTopCardinalityEstimator.CardGuessedDistinctCount(childStats.RowCount, groupByCols.Count);
        }

        if (unionDistinct && options.Estimator == CardinalityEstimator.Legacy && groupByCols.Count > 0)
        {
            estGroups = BoundUnionFromBelow(childStats, groupByCols, estGroups, options);
        }

        estGroups = CardinalityConstants.ApplyRowFloor(estGroups, options.DisableOneRowFloor);
        var grouped = WithGroupedHistograms(childStats, childStats.ScaleRows(estGroups), groupByCols, options);
        var output = grouped.WithAggregateInput(new AggregateInput(childStats.RowCount, estGroups, childStats, groupByCols));
        if (options.Estimator == CardinalityEstimator.Legacy && groupByCols.Count > 0)
        {
            output = LegacyDistinctOutput.Apply(childStats, output, groupByCols, estGroups);
        }

        return (estGroups, output);
    }

    private static double? UnionCollectionDistinct(
        EngineStatsState childStats,
        IReadOnlyList<ColRefId> groupByCols,
        CardinalityModelOptions options)
    {
        if (options.Estimator != CardinalityEstimator.New
            || childStats.UnionInputs is not { } union
            || Math.Abs(childStats.RowCount - (union.Left.RowCount + union.Right.RowCount)) > 1e-6 * Math.Max(1.0, childStats.RowCount)
            || groupByCols.Any(column => union.Mappings.All(m => m.OutputCol != column)))
        {
            return null;
        }

        var requested = groupByCols.Where(column => !childStats.Constraints.IsConstant(column))
            .Distinct()
            .OrderBy(static column => column.Value)
            .ToList();
        var arms = new List<(EngineStatsState Stats, List<ColRefId> Columns)>();
        AddUnionInputs(childStats, requested, arms);
        if (JoinCollectionDistinct.UnionDistinct(
            childStats.RowCount,
            requested,
            arms.Select(static arm => new UnionDistinctArm(arm.Stats, arm.Columns)).ToList(),
            options) is { } collected)
        {
            return collected;
        }

        if (groupByCols.Count < 2)
        {
            return null;
        }

        var inputs = new List<(EngineStatsState Stats, List<ColRefId> Columns)>();
        AddUnionInputs(childStats, [.. groupByCols], inputs);
        if (inputs.Exists(static input => input.Columns.Exists(column =>
            !input.Stats.ColumnStats.ContainsKey(column) && !input.Stats.Constraints.IsConstant(column))))
        {
            return null;
        }

        var distincts = inputs.Select(input => EstimateGroupBy(input.Stats, input.Columns, false, options).EstimatedRows).ToList();
        return GroupByAndTopCardinalityEstimator.EstimateUnionDistinct(distincts, childStats.RowCount, options);
    }

    private static List<ColRefId>? WithoutComputedConstants(
        EngineStatsState childStats,
        IReadOnlyList<ColRefId> groupByCols,
        CardinalityModelOptions options)
    {
        if (options.Estimator != CardinalityEstimator.New)
        {
            return null;
        }

        var varying = groupByCols
            .Where(column => childStats.ColumnStats.ContainsKey(column) || !childStats.Constraints.IsConstant(column))
            .ToList();
        return varying.Count < groupByCols.Count ? varying : null;
    }

    private static double BoundUnionFromBelow(
        EngineStatsState childStats,
        IReadOnlyList<ColRefId> groupByCols,
        double estimate,
        CardinalityModelOptions options)
    {
        if (childStats.UnionInputs is not { } union
            || (options.EffectiveCompatibilityLevel < 130 && !options.QueryOptimizerHotfixesEnabled))
        {
            return estimate;
        }

        if (groupByCols.Any(column => union.Mappings.All(m => m.OutputCol != column)))
        {
            return estimate;
        }

        var bounded = estimate;
        var inputs = new List<(EngineStatsState Stats, List<ColRefId> Columns)>();
        AddUnionInputs(childStats, [.. groupByCols], inputs);
        foreach (var (stats, columns) in inputs)
        {
            if (stats.RowCount > bounded)
            {
                bounded = Math.Max(bounded, EstimateGroupBy(stats, columns, false, options).EstimatedRows);
            }
        }

        return Math.Min(bounded, Math.Max(1.0, childStats.RowCount));
    }

    private static void AddUnionInputs(EngineStatsState stats, List<ColRefId> columns, List<(EngineStatsState Stats, List<ColRefId> Columns)> inputs)
    {
        if (stats.UnionInputs is { } union)
        {
            var maps = columns.Select(column => union.Mappings.FirstOrDefault(m => m.OutputCol == column)).ToList();
            if (maps.TrueForAll(static m => m is not null))
            {
                AddUnionInputs(union.Left, maps.Select(static m => m!.LeftCol).ToList(), inputs);
                AddUnionInputs(union.Right, maps.Select(static m => m!.RightCol).ToList(), inputs);
                return;
            }
        }

        inputs.Add((stats, columns));
    }

    private static EngineStatsState WithGroupedHistograms(
        EngineStatsState childStats,
        EngineStatsState grouped,
        IReadOnlyList<ColRefId> groupByCols,
        CardinalityModelOptions options)
    {
        if (options.Estimator != CardinalityEstimator.New)
        {
            return grouped;
        }

        var carried = new List<ColRefStatInfo>();
        foreach (var column in groupByCols)
        {
            if (childStats.ColumnStats.TryGetValue(column, out var childInfo)
                && grouped.ColumnStats.TryGetValue(column, out var info)
                && JoinCeCalculator.JoinInputHistogram(childInfo, childStats, column, false, options.IntervalTranslationLevel) is { } histogram)
            {
                carried.Add(info with { AlignedHistogram = histogram.Grouped(childStats.RowCount, grouped.RowCount), AlignedDomain = grouped.Constraints.GetDomain(column) });
            }
        }

        return grouped.WithColumns(carried);
    }

    private const int MaxExpandedGroupingSets = 5;

    private static double? SoleGroupingColumnHistogramDistinct(EngineStatsState stats, IReadOnlyList<ColRefId> columns, CardinalityModelOptions options)
    {
        if (options.Estimator != CardinalityEstimator.Legacy || columns.Count < 2)
        {
            return null;
        }

        return LegacyDistinctOutput.GroupingColumns(stats, columns) is [var sole]
            && stats.ColumnStats.TryGetValue(sole, out var info)
                ? LegacyHistogramDistinct(stats, info, options)
                : null;
    }

    private static bool HasRobustHistogramDistinct(EngineStatsState stats, IReadOnlyList<ColRefId> columns, CardinalityModelOptions options) =>
        columns.Count == 1
        && stats.ColumnStats.TryGetValue(columns[0], out var info)
        && LegacyHistogramDistinct(stats, info, options) is not null;

    private static double? LegacyHistogramDistinct(EngineStatsState stats, ColRefStatInfo info, CardinalityModelOptions options)
    {
        if (options.Estimator != CardinalityEstimator.Legacy)
        {
            return null;
        }

        LegacyHistogramWalk histogram;
        if (info is { LegacyJoined: null, LegacyPassed: { } passed })
        {
            histogram = passed.Histogram;
        }
        else if (JoinCeCalculator.LegacySide(stats, info) is { } loaded)
        {
            histogram = JoinCeCalculator.ReducedByOtherColumns(stats, info, loaded).Histogram;
        }
        else
        {
            return null;
        }

        return LegacyKeyDensity.IsRobust(stats.RowCount, histogram.StepCount)
            ? Math.Max(1.0, LegacyAggregateHistogram.DistinctCount(histogram, stats.RowCount))
            : null;
    }

    private static double ColumnDistinct(EngineStatsState stats, ColRefId col, ColRefStatInfo info, CardinalityModelOptions options)
    {
        var domain = stats.Constraints.GetDomain(col);
        var filtered = stats.RowCount < stats.BaseRowCount - 0.5 || !domain.IsUnconstrained;
        if (!filtered || options.Estimator != CardinalityEstimator.New)
        {
            return Math.Max(1.0, info.DistinctCount);
        }

        if (domain.Intervals.Count == 0 && domain.AllowsNull)
        {
            return 1.0;
        }

        return JoinCeCalculator.BuildRangeJoinHistogram(info, stats, true, options.IntervalTranslationLevel) is { } histogram
            ? Math.Max(1.0, histogram.TotalDistinct)
            : Math.Max(1.0, info.DistinctCount);
    }

    private static double EstimateWithGroupingSetList(
        EngineStatsState childStats,
        IReadOnlyList<ColRefId> groupByCols,
        IReadOnlyList<IReadOnlyList<ColRefId>> groupingSets,
        CardinalityModelOptions options)
    {
        var allGroups = EstimateGroupBy(childStats, groupByCols, false, options).EstimatedRows;
        var perColumn = Math.Abs(Math.Pow(allGroups, 1.0 / groupByCols.Distinct().Count()));
        var total = 0.0;
        foreach (var set in groupingSets)
        {
            var setCard = 1.0;
            foreach (var _ in set)
            {
                setCard *= perColumn;
            }

            total += setCard;
        }

        return total;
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
            new TopSpecification(top.ConstantCount, top.Percent, top.Offset, top.IsVariable, top.WithTies, top.IsNullTop, top.IsNullOffset),
            options,
            orderByDistinctCount: top.OrderByDistinctCount);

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
            var dLeft = Math.Max(1.0, lInfo?.DistinctCount ?? 1.0);
            var dRight = Math.Max(1.0, rInfo?.DistinctCount ?? 1.0);
            var combinedDistinct = GroupByAndTopCardinalityEstimator.EstimateUnionDistinct([dLeft, dRight], totalRows, options);
            var total = Math.Max(1.0, leftStats.RowCount + rightStats.RowCount);
            var nullFrac = ((lInfo?.NullFraction ?? 0.0) * leftStats.RowCount + (rInfo?.NullFraction ?? 0.0) * rightStats.RowCount) / total;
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

        var outputs = mappings.Select(m => m.OutputCol).ToList();
        var combinedConstraints = leftStats.Constraints.Remap(mappings.Select(m => m.LeftCol).ToList(), outputs)
            .Union(rightStats.Constraints.Remap(mappings.Select(m => m.RightCol).ToList(), outputs));
        var outStats = new EngineStatsState(
            totalRows,
            Math.Max(1.0, totalRows),
            cols,
            [],
            [],
            combinedConstraints)
        {
            UnionInputs = new UnionAllInputs(leftStats, rightStats, mappings),
        };
        return (totalRows, options.Estimator == CardinalityEstimator.Legacy
            ? LegacyUnionAll.Apply(outStats, leftStats, rightStats, mappings)
            : outStats);
    }
}
