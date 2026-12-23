using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static class LegacyColumnComparison
{
    private const double GuessedEquality = 0.1;

    internal enum SelectivityScope
    {
        Inner,
        LeftExposed,
        RightExposed,
    }

    public static bool Applies(EquatableList<JoinColPredicate> predicates, CardinalityModelOptions options) =>
        options.Estimator == CardinalityEstimator.Legacy
        && predicates.Any(static p => p.Operator != ComparisonOperator.Equal)
        && predicates.Select(static p => p.LeftCol).Distinct().Count() == predicates.Count
        && predicates.Select(static p => p.RightCol).Distinct().Count() == predicates.Count;

    public static bool ReplaceInnerSelectivities(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        EquatableList<JoinColPredicate> predicates,
        List<double> selectivities,
        CardinalityModelOptions options)
    {
        if (!Applies(predicates, options))
        {
            return false;
        }

        var compared = predicates
            .Select(p => p.Operator == ComparisonOperator.Equal ? 1.0 : Selectivity(leftStats, rightStats, p, SelectivityScope.Inner))
            .ToList();
        if (compared.Contains(null))
        {
            return false;
        }

        for (var i = 0; i < predicates.Count; i++)
        {
            if (predicates[i].Operator != ComparisonOperator.Equal)
            {
                selectivities[i] = compared[i].GetValueOrDefault();
            }
        }

        return true;
    }

    public static double? SemiSelectivity(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        EquatableList<JoinColPredicate> predicates,
        bool isLeftExposed,
        CardinalityModelOptions options)
    {
        if (!Applies(predicates, options))
        {
            return null;
        }

        var scope = isLeftExposed ? SelectivityScope.LeftExposed : SelectivityScope.RightExposed;
        var product = 1.0;
        foreach (var predicate in predicates)
        {
            var selectivity = predicate.Operator == ComparisonOperator.Equal
                ? JoinCeCalculator.LegacySemiSelectivity(
                    isLeftExposed ? leftStats : rightStats,
                    isLeftExposed ? rightStats : leftStats,
                    predicate,
                    isLeftExposed,
                    options)
                : Selectivity(leftStats, rightStats, predicate, scope);
            if (selectivity is not { } matched)
            {
                return null;
            }

            product *= Math.Clamp(matched, 0.0, 1.0);
        }

        return product;
    }

    private static double? Selectivity(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        JoinColPredicate predicate,
        SelectivityScope scope)
    {
        if (!leftStats.ColumnStats.TryGetValue(predicate.LeftCol, out var leftInfo)
            || !rightStats.ColumnStats.TryGetValue(predicate.RightCol, out var rightInfo)
            || leftInfo.LeadingStats is not { HistogramSteps.Count: > 0 } leftStatistic
            || rightInfo.LeadingStats is not { HistogramSteps.Count: > 0 } rightStatistic
            || leftStats.RowCount <= 0.0
            || rightStats.RowCount <= 0.0)
        {
            return null;
        }

        var notEqual = predicate.Operator == ComparisonOperator.NotEqual;
        if ((predicate.IsNullSafeEqual && !notEqual)
            || JoinCeCalculator.LegacySide(leftStats, leftInfo) is not { } leftSide
            || JoinCeCalculator.LegacySide(rightStats, rightInfo) is not { } rightSide
            || !leftSide.Histogram.HasNumericKeys
            || !rightSide.Histogram.HasNumericKeys)
        {
            return null;
        }

        if (notEqual)
        {
            var nonNull = predicate.IsNullSafeEqual
                ? 1.0
                : Math.Max(0.0, 1.0 - leftInfo.NullFraction) * Math.Max(0.0, 1.0 - rightInfo.NullFraction);
            var equality = GuessedKeyEquality(
                (Math.Max(1.0, leftStats.RowCount), JoinCeCalculator.RowsPerValue(leftInfo, leftStatistic, leftStats.BaseRowCount)),
                (Math.Max(1.0, rightStats.RowCount), JoinCeCalculator.RowsPerValue(rightInfo, rightStatistic, rightStats.BaseRowCount)),
                scope);
            return (1.0 - equality) * nonNull;
        }

        if (!LegacyKeyDensity.IsRobust(leftStats.RowCount, leftSide.Histogram.StepCount)
            || !LegacyKeyDensity.IsRobust(rightStats.RowCount, rightSide.Histogram.StepCount))
        {
            return null;
        }

        var left = JoinCeCalculator.ReducedByOtherColumns(leftStats, leftInfo, leftSide);
        var right = JoinCeCalculator.ReducedByOtherColumns(rightStats, rightInfo, rightSide);
        var leftScale = left.ColumnRows / leftStats.RowCount;
        var rightScale = right.ColumnRows / rightStats.RowCount;
        var selectivity = scope switch
        {
            SelectivityScope.LeftExposed => LegacyHistogramWalk.ComparisonSemiRows(
                left.Histogram, leftScale, right.Histogram, rightScale, predicate.Operator) / left.ColumnRows,
            SelectivityScope.RightExposed => LegacyHistogramWalk.ComparisonSemiRows(
                right.Histogram, rightScale, left.Histogram, leftScale, predicate.Operator) / right.ColumnRows,
            _ => LegacyHistogramWalk.ComparisonRows(
                left.Histogram, leftScale, right.Histogram, rightScale, predicate.Operator) / (left.ColumnRows * right.ColumnRows),
        };
        return Math.Min(1.0, selectivity);
    }

    private static double GuessedKeyEquality(
        (double Rows, double RowsPerValue) left,
        (double Rows, double RowsPerValue) right,
        SelectivityScope scope)
    {
        var smallerDistinct = Math.Min(left.Rows / left.RowsPerValue, right.Rows / right.RowsPerValue);
        var ratio = scope switch
        {
            SelectivityScope.LeftExposed => left.RowsPerValue * smallerDistinct / left.Rows,
            SelectivityScope.RightExposed => right.RowsPerValue * smallerDistinct / right.Rows,
            _ => right.Rows * (right.RowsPerValue * left.RowsPerValue * smallerDistinct / left.Rows),
        };
        return Math.Min(GuessedEquality, Math.Min(1.0, ratio));
    }
}
