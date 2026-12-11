using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

public static class JoinCeCalculator
{
    public static (double EstimatedRows, EngineStatsState OutputStats) EstimateJoin(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        RelJoin join,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(leftStats);
        ArgumentNullException.ThrowIfNull(rightStats);
        ArgumentNullException.ThrowIfNull(join);
        ArgumentNullException.ThrowIfNull(colRefs);
        ArgumentNullException.ThrowIfNull(options);

        var leftRows = Math.Max(0.0, leftStats.RowCount);
        var rightRows = Math.Max(0.0, rightStats.RowCount);

        double residualSel = 1.0;
        if (join.ResidualPredicate is not null)
        {
            var combined = leftStats.CombineForJoin(rightStats, Math.Max(1.0, leftRows * rightRows), JoinKind.Inner);
            residualSel = SingleTableCeCalculator.EstimateSelectivity(combined, join.ResidualPredicate, colRefs, options);
        }

        double estRows;
        if (join.Predicates.Count == 0)
        {
            estRows = JoinCardinalityEstimator.EstimateCrossOrEmptyPredicateJoin(leftRows, rightRows, join.Kind, options, residualSel);
        }
        else
        {
            estRows = EstimatePredicateJoinRows(leftStats, rightStats, join, residualSel, options);
        }

        var outStats = leftStats.CombineForJoin(rightStats, estRows, join.Kind);
        return (estRows, outStats);
    }

    private static double EstimatePredicateJoinRows(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        RelJoin join,
        double residualSel,
        CardinalityModelOptions options)
    {
        var leftRows = Math.Max(1.0, leftStats.RowCount);
        var rightRows = Math.Max(1.0, rightStats.RowCount);

        var predSelectivities = new List<double>(join.Predicates.Count);
        foreach (var p in join.Predicates)
        {
            predSelectivities.Add(EstimateSingleJoinPredicateSelectivity(leftStats, rightStats, p, options));
        }

        double innerSel;
        if (predSelectivities.Count == 1)
        {
            innerSel = predSelectivities[0];
        }
        else if (options.Estimator == CardinalityEstimator.New)
        {
            var leftCols = join.Predicates.Select(p => p.LeftCol).ToList();
            var rightCols = join.Predicates.Select(p => p.RightCol).ToList();
            if (leftStats.TryFindMultiColDensity(leftCols, out var lDens)
                && rightStats.TryFindMultiColDensity(rightCols, out var rDens))
            {
                var dLeft = 1.0 / Math.Max(1e-12, lDens);
                var dRight = 1.0 / Math.Max(1e-12, rDens);
                innerSel = CardinalityConstants.ClampSelectivity(1.0 / Math.Max(1.0, Math.Max(dLeft, dRight)));
            }
            else
            {
                innerSel = FilterCardinalityEstimator.CombineAnd(predSelectivities, options);
            }
        }
        else
        {
            var leftCols = join.Predicates.Select(p => p.LeftCol).ToList();
            var rightCols = join.Predicates.Select(p => p.RightCol).ToList();
            if (leftStats.TryFindMultiColDensity(leftCols, out var lDens)
                && rightStats.TryFindMultiColDensity(rightCols, out var rDens))
            {
                innerSel = Math.Min(lDens, rDens);
            }
            else
            {
                innerSel = predSelectivities.Aggregate(1.0, (acc, s) => acc * s);
            }
        }

        innerSel = CardinalityConstants.ClampSelectivity(innerSel * residualSel);
        var innerRows = leftRows * rightRows * innerSel;
        innerRows = ApplyOverPopulatedDimensionAndSelfJoinAdjustments(leftStats, rightStats, join, innerRows, options);

        if (join.Kind is JoinKind.LeftSemi or JoinKind.RightSemi or JoinKind.LeftAntiSemi or JoinKind.RightAntiSemi)
        {
            var filteringRows = EstimateFilteringJoinRows(leftStats, rightStats, join.Predicates, join.Kind, residualSel, options);
            return CardinalityConstants.ApplyRowFloor(filteringRows, options.DisableOneRowFloor);
        }

        if (join.Kind is JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.FullOuter)
        {
            var leftAnti = join.Kind is JoinKind.LeftOuter or JoinKind.FullOuter
                ? EstimateOuterUnmatchedRows(leftStats, rightStats, join.Predicates, isLeftExposed: true, residualSel, options)
                : 0.0;
            var rightAnti = join.Kind is JoinKind.RightOuter or JoinKind.FullOuter
                ? EstimateOuterUnmatchedRows(leftStats, rightStats, join.Predicates, isLeftExposed: false, residualSel, options)
                : 0.0;
            var floor = join.Kind switch
            {
                JoinKind.LeftOuter => leftRows,
                JoinKind.RightOuter => rightRows,
                _ => Math.Max(leftRows, rightRows),
            };
            var outerRows = Math.Max(innerRows + leftAnti + rightAnti, floor);
            return CardinalityConstants.ApplyRowFloor(outerRows, options.DisableOneRowFloor);
        }

        return CardinalityConstants.ApplyRowFloor(innerRows, options.DisableOneRowFloor);
    }

    private static double EstimateOuterUnmatchedRows(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        EquatableList<JoinColPredicate> predicates,
        bool isLeftExposed,
        double residualSel,
        CardinalityModelOptions options)
    {
        var exposedRows = isLeftExposed ? Math.Max(1.0, leftStats.RowCount) : Math.Max(1.0, rightStats.RowCount);
        if (residualSel < 1.0)
        {
            var semiKind = isLeftExposed ? JoinKind.LeftSemi : JoinKind.RightSemi;
            var semiRows = EstimateFilteringJoinRows(leftStats, rightStats, predicates, semiKind, 1.0, options);
            var matchProb = Math.Clamp((semiRows / exposedRows) * residualSel, 0.0, 1.0);
            return exposedRows * (1.0 - matchProb);
        }

        var antiKind = isLeftExposed ? JoinKind.LeftAntiSemi : JoinKind.RightAntiSemi;
        return EstimateFilteringJoinRows(leftStats, rightStats, predicates, antiKind, 1.0, options);
    }

    private static double EstimateFilteringJoinRows(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        EquatableList<JoinColPredicate> predicates,
        JoinKind joinKind,
        double residualSel,
        CardinalityModelOptions options)
    {
        var isLeftExposed = joinKind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi;
        var isAnti = joinKind is JoinKind.LeftAntiSemi or JoinKind.RightAntiSemi;
        var exposedStats = isLeftExposed ? leftStats : rightStats;
        var otherStats = isLeftExposed ? rightStats : leftStats;
        var exposedRows = Math.Max(0.0, exposedStats.RowCount);
        var otherRows = Math.Max(0.0, otherStats.RowCount);
        if (otherRows <= 0.0)
        {
            return isAnti ? exposedRows : 0.0;
        }

        var eqPreds = predicates.Where(p => p.Operator == ComparisonOperator.Equal).ToList();
        double semiSel;
        if (eqPreds.Count == 0)
        {
            semiSel = 1.0;
        }
        else if (eqPreds.Count == 1)
        {
            var first = eqPreds[0];
            var exposedCol = isLeftExposed ? first.LeftCol : first.RightCol;
            var otherCol = isLeftExposed ? first.RightCol : first.LeftCol;
            var dExposed = exposedStats.ColumnStats.TryGetValue(exposedCol, out var eInfo)
                ? Math.Max(1.0, eInfo.DistinctCount)
                : Math.Max(1.0, Math.Sqrt(Math.Max(1.0, exposedRows)));
            var dOtherBase = otherStats.ColumnStats.TryGetValue(otherCol, out var oInfo)
                ? Math.Max(1.0, oInfo.DistinctCount)
                : Math.Max(1.0, Math.Sqrt(Math.Max(1.0, otherStats.BaseRowCount)));
            var dOther = otherRows < otherStats.BaseRowCount
                ? GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(otherStats.BaseRowCount, dOtherBase, otherRows)
                : dOtherBase;
            semiSel = CardinalityConstants.ClampSelectivity(Math.Min(dExposed, dOther) / dExposed);
        }
        else
        {
            var exposedCols = eqPreds.Select(p => isLeftExposed ? p.LeftCol : p.RightCol).ToList();
            var otherCols = eqPreds.Select(p => isLeftExposed ? p.RightCol : p.LeftCol).ToList();
            double dExposed;
            if (exposedStats.TryFindMultiColDensity(exposedCols, out var eDens))
            {
                dExposed = Math.Max(1.0, 1.0 / Math.Max(1e-12, eDens));
            }
            else
            {
                var exposedDistincts = exposedCols.Select(c => exposedStats.ColumnStats.TryGetValue(c, out var info) ? Math.Max(1.0, info.DistinctCount) : Math.Sqrt(Math.Max(1.0, exposedRows))).ToList();
                dExposed = GroupByAndTopCardinalityEstimator.CombineDistinctCounts(exposedRows, exposedDistincts, options);
            }

            double dOtherBase;
            if (otherStats.TryFindMultiColDensity(otherCols, out var oDens))
            {
                dOtherBase = Math.Max(1.0, 1.0 / Math.Max(1e-12, oDens));
            }
            else
            {
                var otherDistincts = otherCols.Select(c => otherStats.ColumnStats.TryGetValue(c, out var info) ? Math.Max(1.0, info.DistinctCount) : Math.Sqrt(Math.Max(1.0, otherStats.BaseRowCount))).ToList();
                dOtherBase = GroupByAndTopCardinalityEstimator.CombineDistinctCounts(otherStats.BaseRowCount, otherDistincts, options);
            }

            var dOther = otherRows < otherStats.BaseRowCount
                ? GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(otherStats.BaseRowCount, dOtherBase, otherRows, options.Estimator)
                : dOtherBase;
            semiSel = CardinalityConstants.ClampSelectivity(Math.Min(dExposed, dOther) / dExposed);
        }

        semiSel = CardinalityConstants.ClampSelectivity(semiSel * residualSel);
        return isAnti
            ? Math.Max(0.0, exposedRows * (1.0 - semiSel))
            : exposedRows * semiSel;
    }

    private static double EstimateSingleJoinPredicateSelectivity(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        JoinColPredicate pred,
        CardinalityModelOptions options)
    {
        leftStats.ColumnStats.TryGetValue(pred.LeftCol, out var lInfo);
        rightStats.ColumnStats.TryGetValue(pred.RightCol, out var rInfo);

        var leftNullFactor = pred.IsNullSafeEqual ? 1.0 : Math.Max(0.0, 1.0 - (lInfo?.NullFraction ?? 0.0));
        var rightNullFactor = pred.IsNullSafeEqual ? 1.0 : Math.Max(0.0, 1.0 - (rInfo?.NullFraction ?? 0.0));
        var nonNullFactor = leftNullFactor * rightNullFactor;

        if (pred.Operator != ComparisonOperator.Equal)
        {
            if (pred.Operator == ComparisonOperator.NotEqual)
            {
                var eqSel = EstimateSingleJoinPredicateSelectivity(
                    leftStats,
                    rightStats,
                    pred with { Operator = ComparisonOperator.Equal },
                    options);
                return CardinalityConstants.ClampSelectivity(nonNullFactor - eqSel);
            }

            return CardinalityConstants.ClampSelectivity(CardinalityConstants.SelectivityGreaterThan * nonNullFactor);
        }

        if (lInfo?.LeadingStats is { HistogramSteps.Count: > 0 }
            && rInfo?.LeadingStats is { HistogramSteps.Count: > 0 })
        {
            var alignedSel = EngineJoinHistogramAligner.EstimateEquiJoinSelectivity(
                lInfo, leftStats.BaseRowCount, Math.Max(1.0, leftStats.RowCount),
                rInfo, rightStats.BaseRowCount, Math.Max(1.0, rightStats.RowCount),
                options);
            return CardinalityConstants.ClampSelectivity(alignedSel * nonNullFactor);
        }

        var dLeft = lInfo?.DistinctCount ?? Math.Sqrt(Math.Max(1.0, leftStats.RowCount));
        var dRight = rInfo?.DistinctCount ?? Math.Sqrt(Math.Max(1.0, rightStats.RowCount));
        var maxDistinct = Math.Max(1.0, Math.Max(dLeft, dRight));
        return CardinalityConstants.ClampSelectivity((1.0 / maxDistinct) * nonNullFactor);
    }

    private static double ApplyOverPopulatedDimensionAndSelfJoinAdjustments(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        RelJoin join,
        double innerRows,
        CardinalityModelOptions options)
    {
        var adjusted = innerRows;
        foreach (var pred in join.Predicates)
        {
            if (pred.Operator != ComparisonOperator.Equal)
            {
                continue;
            }

            leftStats.ColumnStats.TryGetValue(pred.LeftCol, out var lInfo);
            rightStats.ColumnStats.TryGetValue(pred.RightCol, out var rInfo);
            if (lInfo is null || rInfo is null)
            {
                continue;
            }

            if (lInfo.IsUnique && rInfo.SourceTable is not null && lInfo.SourceTable != rInfo.SourceTable)
            {
                adjusted = Math.Min(adjusted, rightStats.RowCount);
            }
            else if (rInfo.IsUnique && lInfo.SourceTable is not null && lInfo.SourceTable != rInfo.SourceTable)
            {
                adjusted = Math.Min(adjusted, leftStats.RowCount);
            }
            else if (!options.DisableRedundantFilterJoinAdjustment
                && lInfo.SourceTable is not null
                && lInfo.SourceTable == rInfo.SourceTable
                && string.Equals(lInfo.ColumnName, rInfo.ColumnName, StringComparison.OrdinalIgnoreCase))
            {
                var minSide = Math.Min(leftStats.RowCount, rightStats.RowCount);
                var maxSide = Math.Max(leftStats.RowCount, rightStats.RowCount);
                if (maxSide > 0.0 && minSide < maxSide)
                {
                    adjusted = Math.Min(adjusted, minSide * Math.Max(1.0, minSide / Math.Max(1.0, lInfo.DistinctCount)));
                }
            }
        }

        return adjusted;
    }
}
