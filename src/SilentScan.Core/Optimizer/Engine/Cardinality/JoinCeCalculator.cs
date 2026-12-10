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
            estRows = EstimateCrossJoinRows(leftRows, rightRows, join.Kind, residualSel, options);
        }
        else
        {
            estRows = EstimatePredicateJoinRows(leftStats, rightStats, join, residualSel, options);
        }

        var outStats = leftStats.CombineForJoin(rightStats, estRows, join.Kind);
        return (estRows, outStats);
    }

    private static double EstimateCrossJoinRows(
        double leftRows,
        double rightRows,
        JoinKind kind,
        double residualSel,
        CardinalityModelOptions options)
    {
        var raw = kind switch
        {
            JoinKind.LeftOuter => Math.Max(leftRows, leftRows * rightRows * residualSel),
            JoinKind.RightOuter => Math.Max(rightRows, leftRows * rightRows * residualSel),
            JoinKind.FullOuter => Math.Max(Math.Max(leftRows, rightRows), leftRows * rightRows * residualSel),
            JoinKind.LeftSemi => leftRows * residualSel,
            JoinKind.RightSemi => rightRows * residualSel,
            JoinKind.LeftAntiSemi => rightRows > 0.0 ? leftRows * (1.0 - residualSel) : leftRows,
            JoinKind.RightAntiSemi => leftRows > 0.0 ? rightRows * (1.0 - residualSel) : rightRows,
            _ => leftRows * rightRows * residualSel,
        };
        return CardinalityConstants.ApplyRowFloor(raw, options.DisableOneRowFloor);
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
            var sorted = predSelectivities.OrderBy(s => s).ToList();
            innerSel = sorted[0];
            var exp = 0.5;
            for (var i = 1; i < sorted.Count && i < 4; i++)
            {
                innerSel *= Math.Pow(sorted[i], exp);
                exp *= 0.5;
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

        var raw = join.Kind switch
        {
            JoinKind.LeftOuter => Math.Max(leftRows, innerRows),
            JoinKind.RightOuter => Math.Max(rightRows, innerRows),
            JoinKind.FullOuter => Math.Max(Math.Max(leftRows, rightRows), innerRows),
            JoinKind.LeftSemi => Math.Min(leftRows, Math.Max(1.0, innerRows)),
            JoinKind.RightSemi => Math.Min(rightRows, Math.Max(1.0, innerRows)),
            JoinKind.LeftAntiSemi => Math.Max(0.0, leftRows - Math.Min(leftRows, innerRows)),
            JoinKind.RightAntiSemi => Math.Max(0.0, rightRows - Math.Min(rightRows, innerRows)),
            _ => innerRows,
        };

        return CardinalityConstants.ApplyRowFloor(raw, options.DisableOneRowFloor);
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
