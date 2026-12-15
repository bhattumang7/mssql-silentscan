using SilentScan.Core.Catalog;
using SilentScan.Core.Common;

namespace SilentScan.Core.Optimizer.Cardinality;

public enum JoinKind
{
    Inner,
    LeftOuter,
    RightOuter,
    FullOuter,
    LeftSemi,
    RightSemi,
    LeftAntiSemi,
    RightAntiSemi,
}

public sealed record JoinInput(CatalogTable Table, double BaseRows, double FilteredRows, IFilterPredicate? FilterPredicate = null);

public sealed record JoinPredicate(
    string LeftColumnName,
    string RightColumnName,
    ComparisonOperator Operator = ComparisonOperator.Equal,
    string? LeftTableAlias = null,
    string? RightTableAlias = null,
    bool IsNullSafeEqual = false);

public static class JoinCardinalityEstimator
{
    public static double EstimateRows(
        JoinInput left,
        JoinInput right,
        IReadOnlyList<JoinPredicate> predicates,
        JoinKind joinKind,
        CardinalityModelOptions options,
        double residualSelectivity = 1.0)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(predicates);
        ArgumentNullException.ThrowIfNull(options);

        var clampedResidual = Math.Clamp(residualSelectivity, 0.0, 1.0);
        if (predicates.Count == 0)
        {
            return EstimateCrossOrEmptyPredicateJoin(left.FilteredRows, right.FilteredRows, joinKind, options, clampedResidual);
        }

        if (joinKind is JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.FullOuter)
        {
            return EstimateOuterJoin(left, right, predicates, joinKind, options, clampedResidual);
        }

        if (joinKind is JoinKind.LeftSemi or JoinKind.RightSemi or JoinKind.LeftAntiSemi or JoinKind.RightAntiSemi)
        {
            return EstimateFilteringJoin(left, right, predicates, joinKind, options, applyFloor: true, residualSelectivity: clampedResidual);
        }

        var selectivity = EstimateInnerSelectivity(left, right, predicates, options);
        var raw = left.FilteredRows * right.FilteredRows * selectivity * clampedResidual;
        return CardinalityConstants.ApplyRowFloor(raw, options.DisableOneRowFloor);
    }

    internal static double EstimateCrossOrEmptyPredicateJoin(
        double leftRows,
        double rightRows,
        JoinKind joinKind,
        CardinalityModelOptions options,
        double residualSelectivity = 1.0)
    {
        var raw = joinKind switch
        {
            JoinKind.LeftOuter => Math.Max(leftRows, leftRows * rightRows * residualSelectivity),
            JoinKind.RightOuter => Math.Max(rightRows, leftRows * rightRows * residualSelectivity),
            JoinKind.FullOuter => Math.Max(Math.Max(leftRows, rightRows), leftRows * rightRows * residualSelectivity),
            JoinKind.LeftSemi => leftRows * residualSelectivity,
            JoinKind.RightSemi => rightRows * residualSelectivity,
            JoinKind.LeftAntiSemi => rightRows > 0.0 ? leftRows * (1.0 - residualSelectivity) : leftRows,
            JoinKind.RightAntiSemi => leftRows > 0.0 ? rightRows * (1.0 - residualSelectivity) : rightRows,
            _ => leftRows * rightRows * residualSelectivity,
        };
        return CardinalityConstants.ApplyRowFloor(raw, options.DisableOneRowFloor);
    }

    private static double EstimateOuterJoin(
        JoinInput left,
        JoinInput right,
        IReadOnlyList<JoinPredicate> predicates,
        JoinKind joinKind,
        CardinalityModelOptions options,
        double residualSelectivity = 1.0)
    {
        var innerSel = EstimateInnerSelectivity(left, right, predicates, options);
        var innerRows = left.FilteredRows * right.FilteredRows * innerSel * residualSelectivity;

        double leftAntiRows = 0.0;
        if (joinKind is JoinKind.LeftOuter or JoinKind.FullOuter)
        {
            if (residualSelectivity < 1.0 || (options.Estimator == CardinalityEstimator.New && predicates.Count >= 2 && predicates.Any(p => p.Operator != ComparisonOperator.Equal)))
            {
                var leftSemiRows = EstimateFilteringJoin(left, right, predicates, JoinKind.LeftSemi, options, applyFloor: false, residualSelectivity: 1.0);
                var leftMatchProb = Math.Clamp((leftSemiRows / Math.Max(1.0, left.FilteredRows)) * residualSelectivity, 0.0, 1.0);
                leftAntiRows = left.FilteredRows * (1.0 - leftMatchProb);
            }
            else
            {
                leftAntiRows = EstimateFilteringJoin(left, right, predicates, JoinKind.LeftAntiSemi, options, applyFloor: false);
            }
        }

        double rightAntiRows = 0.0;
        if (joinKind is JoinKind.RightOuter or JoinKind.FullOuter)
        {
            if (residualSelectivity < 1.0 || (options.Estimator == CardinalityEstimator.New && predicates.Count >= 2 && predicates.Any(p => p.Operator != ComparisonOperator.Equal)))
            {
                var rightSemiRows = EstimateFilteringJoin(left, right, predicates, JoinKind.RightSemi, options, applyFloor: false, residualSelectivity: 1.0);
                var rightMatchProb = Math.Clamp((rightSemiRows / Math.Max(1.0, right.FilteredRows)) * residualSelectivity, 0.0, 1.0);
                rightAntiRows = right.FilteredRows * (1.0 - rightMatchProb);
            }
            else
            {
                rightAntiRows = EstimateFilteringJoin(left, right, predicates, JoinKind.RightAntiSemi, options, applyFloor: false);
            }
        }

        var combined = innerRows + leftAntiRows + rightAntiRows;
        var floor = joinKind switch
        {
            JoinKind.LeftOuter => left.FilteredRows,
            JoinKind.RightOuter => right.FilteredRows,
            _ => Math.Max(left.FilteredRows, right.FilteredRows),
        };
        combined = Math.Max(combined, floor);

        return CardinalityConstants.ApplyRowFloor(combined, options.DisableOneRowFloor);
    }

    private static double EstimateFilteringJoin(
        JoinInput left,
        JoinInput right,
        IReadOnlyList<JoinPredicate> predicates,
        JoinKind joinKind,
        CardinalityModelOptions options,
        bool applyFloor = true,
        double residualSelectivity = 1.0)
    {
        var isLeftExposed = joinKind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi;
        var isAnti = joinKind is JoinKind.LeftAntiSemi or JoinKind.RightAntiSemi;
        var exposed = isLeftExposed ? left : right;
        var other = isLeftExposed ? right : left;

        if (options.Estimator == CardinalityEstimator.New
            && predicates.Count >= 2
            && predicates.Any(p => p.Operator != ComparisonOperator.Equal))
        {
            if (isAnti)
            {
                return applyFloor
                    ? CardinalityConstants.ApplyRowFloor(exposed.FilteredRows, options.DisableOneRowFloor)
                    : Math.Max(0.0, exposed.FilteredRows);
            }

            var eqOnly = predicates.Where(p => p.Operator == ComparisonOperator.Equal).ToList();
            double semiSimpleSel;
            if (eqOnly.Count > 0 && (options.EffectiveCompatibilityLevel >= 130 || options.QueryOptimizerHotfixesEnabled))
            {
                var useSimple = UseSimpleContainment(options);
                var cExposed = Math.Max(1.0, useSimple ? exposed.FilteredRows : exposed.BaseRows);
                var cOther = Math.Max(1.0, useSimple ? other.FilteredRows : other.BaseRows);
                double dExposed;
                double dOther;
                if (eqOnly.Count == 1)
                {
                    var eq = eqOnly[0];
                    var exposedCol = isLeftExposed ? eq.LeftColumnName : eq.RightColumnName;
                    var otherCol = isLeftExposed ? eq.RightColumnName : eq.LeftColumnName;
                    var exposedStat = HistogramEvaluator.FindLeadingColumnStatistics(exposed.Table, exposedCol);
                    var otherStat = HistogramEvaluator.FindLeadingColumnStatistics(other.Table, otherCol);
                    dExposed = ResolveJoinColumnDistinct(exposed, exposedCol, exposedStat, useSimple, options.Estimator) ?? Math.Sqrt(cExposed);
                    dOther = ResolveJoinColumnDistinct(other, otherCol, otherStat, useSimple, options.Estimator) ?? Math.Sqrt(cOther);
                }
                else
                {
                    var exposedCols = eqOnly.Select(p => isLeftExposed ? p.LeftColumnName : p.RightColumnName).ToList();
                    var otherCols = eqOnly.Select(p => isLeftExposed ? p.RightColumnName : p.LeftColumnName).ToList();
                    dExposed = GroupByAndTopCardinalityEstimator.EstimateGroupBy(exposed.Table, exposedCols, exposed.BaseRows, cExposed, options);
                    dOther = GroupByAndTopCardinalityEstimator.EstimateGroupBy(other.Table, otherCols, other.BaseRows, cOther, options);
                }

                semiSimpleSel = CardinalityConstants.ClampSelectivity(Math.Min(dExposed, dOther) / Math.Max(1.0, dExposed));
                if (!useSimple && other.FilteredRows < other.BaseRows)
                {
                    if (other.FilteredRows <= 0.0)
                    {
                        semiSimpleSel = 0.0;
                    }
                    else
                    {
                        var dOtherFilt = GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(other.BaseRows, dOther, other.FilteredRows);
                        semiSimpleSel = CardinalityConstants.ClampSelectivity(semiSimpleSel * Math.Clamp(dOtherFilt / Math.Max(1.0, dOther), 0.0, 1.0));
                    }
                }
            }
            else
            {
                semiSimpleSel = 1.0;
            }

            var semiRaw = exposed.FilteredRows * (other.FilteredRows <= 0.0 ? 0.0 : CardinalityConstants.ClampSelectivity(semiSimpleSel));
            return applyFloor
                ? CardinalityConstants.ApplyRowFloor(semiRaw, options.DisableOneRowFloor)
                : Math.Max(0.0, semiRaw);
        }

        var effectiveSel = EstimateSemiJoinSelectivity(left, right, predicates, isLeftExposed, isAnti, options);
        double boundedSel;
        if (other.FilteredRows <= 0.0)
        {
            boundedSel = isAnti ? 1.0 : 0.0;
        }
        else if (isAnti)
        {
            var matchSel = Math.Clamp((1.0 - effectiveSel) * residualSelectivity, 0.0, 1.0);
            boundedSel = 1.0 - matchSel;
        }
        else
        {
            boundedSel = CardinalityConstants.ClampSelectivity(effectiveSel * residualSelectivity);
        }

        var raw = exposed.FilteredRows * boundedSel;
        return applyFloor
            ? CardinalityConstants.ApplyRowFloor(raw, options.DisableOneRowFloor)
            : Math.Max(0.0, raw);
    }

    private static double EstimateInnerSelectivity(
        JoinInput left,
        JoinInput right,
        IReadOnlyList<JoinPredicate> predicates,
        CardinalityModelOptions options)
    {
        if (predicates.Count == 1)
        {
            return EstimateSinglePredicateInnerSelectivity(left, right, predicates[0], options);
        }

        var eqPreds = predicates.Where(p => p.Operator == ComparisonOperator.Equal).ToList();
        var otherPreds = predicates.Where(p => p.Operator != ComparisonOperator.Equal).ToList();

        var selectivity = 1.0;
        if (eqPreds.Count > 1)
        {
            if (options.Estimator == CardinalityEstimator.Legacy)
            {
                var leftCols = eqPreds.Select(p => p.LeftColumnName).ToList();
                var rightCols = eqPreds.Select(p => p.RightColumnName).ToList();
                var leftMultiDensity = HistogramEvaluator.FindMultiColumnDensity(left.Table, leftCols);
                var rightMultiDensity = HistogramEvaluator.FindMultiColumnDensity(right.Table, rightCols);
                if (leftMultiDensity is > 0 || rightMultiDensity is > 0)
                {
                    var dL = leftMultiDensity is > 0
                        ? Math.Max(leftMultiDensity.Value, 1.0 / Math.Max(1.0, left.FilteredRows))
                        : 0.0;
                    var dR = rightMultiDensity is > 0
                        ? Math.Max(rightMultiDensity.Value, 1.0 / Math.Max(1.0, right.FilteredRows))
                        : 0.0;
                    var anyPositive = dL > 0.0 ? dL : dR;
                    var multiSel = dL > 0.0 && dR > 0.0 ? Math.Min(dL, dR) : anyPositive;
                    foreach (var eq in eqPreds)
                    {
                        multiSel = Math.Min(multiSel, EstimateSinglePredicateInnerSelectivity(left, right, eq, options));
                    }

                    selectivity *= CardinalityConstants.ClampSelectivity(multiSel);
                }
                else
                {
                    foreach (var eq in eqPreds)
                    {
                        selectivity *= EstimateSinglePredicateInnerSelectivity(left, right, eq, options);
                    }
                }
            }
            else
            {
                selectivity *= EstimateMultiColumnEquijoinSelectivity(left, right, eqPreds, options);
            }
        }
        else if (eqPreds.Count == 1)
        {
            selectivity *= EstimateSinglePredicateInnerSelectivity(left, right, eqPreds[0], options);
        }

        if (options.Estimator == CardinalityEstimator.New && predicates.Count >= 2 && otherPreds.Count > 0)
        {
            var useSimple = UseSimpleContainment(options);
            var cL = Math.Max(1.0, useSimple ? left.FilteredRows : left.BaseRows);
            var cR = Math.Max(1.0, useSimple ? right.FilteredRows : right.BaseRows);
            var simpleSel = Math.Max(cL, cR) / (cL * cR);
            if (eqPreds.Count == 0 || (options.EffectiveCompatibilityLevel < 130 && !options.QueryOptimizerHotfixesEnabled))
            {
                return CardinalityConstants.ClampSelectivity(simpleSel);
            }
            double dL;
            double dR;
            if (eqPreds.Count == 1)
            {
                var eq = eqPreds[0];
                var leftStat = HistogramEvaluator.FindLeadingColumnStatistics(left.Table, eq.LeftColumnName);
                var rightStat = HistogramEvaluator.FindLeadingColumnStatistics(right.Table, eq.RightColumnName);
                dL = ResolveJoinColumnDistinct(left, eq.LeftColumnName, leftStat, useSimple, options.Estimator) ?? Math.Sqrt(cL);
                dR = ResolveJoinColumnDistinct(right, eq.RightColumnName, rightStat, useSimple, options.Estimator) ?? Math.Sqrt(cR);
            }
            else
            {
                var leftCols = eqPreds.Select(p => p.LeftColumnName).ToList();
                var rightCols = eqPreds.Select(p => p.RightColumnName).ToList();
                dL = GroupByAndTopCardinalityEstimator.EstimateGroupBy(left.Table, leftCols, left.BaseRows, cL, options);
                dR = GroupByAndTopCardinalityEstimator.EstimateGroupBy(right.Table, rightCols, right.BaseRows, cR, options);
            }

            var distinctSel = 1.0 / Math.Max(1.0, Math.Max(dL, dR));
            return CardinalityConstants.ClampSelectivity(Math.Min(distinctSel, simpleSel));
        }

        foreach (var pred in otherPreds)
        {
            selectivity *= EstimateSinglePredicateInnerSelectivity(left, right, pred, options);
        }

        return CardinalityConstants.ClampSelectivity(selectivity);
    }

    private static double EstimateMultiColumnEquijoinSelectivity(
        JoinInput left,
        JoinInput right,
        IReadOnlyList<JoinPredicate> eqPreds,
        CardinalityModelOptions options)
    {
        var useSimple = UseSimpleContainment(options);
        var leftCols = eqPreds.Select(p => p.LeftColumnName).ToList();
        var rightCols = eqPreds.Select(p => p.RightColumnName).ToList();

        var leftRows = useSimple ? left.FilteredRows : left.BaseRows;
        var rightRows = useSimple ? right.FilteredRows : right.BaseRows;

        var leftDistinct = GroupByAndTopCardinalityEstimator.EstimateGroupBy(
            left.Table, leftCols, left.BaseRows, leftRows, options);
        var rightDistinct = GroupByAndTopCardinalityEstimator.EstimateGroupBy(
            right.Table, rightCols, right.BaseRows, rightRows, options);

        var sel = 1.0 / Math.Max(1.0, Math.Max(leftDistinct, rightDistinct));
        var minSingleSel = eqPreds.Min(p => EstimateSinglePredicateInnerSelectivity(left, right, p, options));
        return CardinalityConstants.ClampSelectivity(Math.Min(sel, minSingleSel));
    }

    private static double EstimateSinglePredicateInnerSelectivity(
        JoinInput left,
        JoinInput right,
        JoinPredicate predicate,
        CardinalityModelOptions options)
    {
        var useSimple = UseSimpleContainment(options);
        var leftStat = HistogramEvaluator.FindLeadingColumnStatistics(left.Table, predicate.LeftColumnName);
        var rightStat = HistogramEvaluator.FindLeadingColumnStatistics(right.Table, predicate.RightColumnName);

        if (predicate.Operator != ComparisonOperator.Equal)
        {
            if (leftStat is not null && rightStat is not null
                && leftStat.HistogramSteps.Count > 0 && rightStat.HistogramSteps.Count > 0)
            {
                if (predicate.Operator == ComparisonOperator.NotEqual)
                {
                    var nonNullL = 1.0 - HistogramEvaluator.NullProbability(leftStat, left.BaseRows);
                    var nonNullR = 1.0 - HistogramEvaluator.NullProbability(rightStat, right.BaseRows);
                    if (options.Estimator == CardinalityEstimator.Legacy)
                    {
                        return CardinalityConstants.ClampSelectivity(CardinalityConstants.SelectivityNotEqual * nonNullL * nonNullR);
                    }

                    var eqSel = EstimateHistogramEquijoinSelectivity(left, right, leftStat, rightStat, useSimple, options);
                    return CardinalityConstants.ClampSelectivity(nonNullL - eqSel);
                }

                return EstimateHistogramInequalityJoinSelectivity(left, right, leftStat, rightStat, predicate.Operator, options);
            }

            return predicate.Operator == ComparisonOperator.NotEqual
                ? CardinalityConstants.SelectivityNotEqual
                : CardinalityConstants.SelectivityGreaterThan;
        }

        if (leftStat is not null && rightStat is not null)
        {
            var eqSel = EstimateHistogramEquijoinSelectivity(left, right, leftStat, rightStat, useSimple, options, predicate.IsNullSafeEqual);
            eqSel = AdjustForOverPopulatedDimension(left, right, leftStat, rightStat, eqSel, useSimple, options);
            return AdjustForRedundantJoinKeyFilter(left, right, predicate, eqSel, useSimple, options);
        }

        var leftDistinct = ResolveJoinColumnDistinct(left, predicate.LeftColumnName, leftStat, useSimple, options.Estimator, predicate.IsNullSafeEqual);
        var rightDistinct = ResolveJoinColumnDistinct(right, predicate.RightColumnName, rightStat, useSimple, options.Estimator, predicate.IsNullSafeEqual);

        if (options.Estimator == CardinalityEstimator.New
            && ((leftStat is null && rightStat is not null && IsUniqueJoinColumn(left, predicate.LeftColumnName, predicate.IsNullSafeEqual))
                || (rightStat is null && leftStat is not null && IsUniqueJoinColumn(right, predicate.RightColumnName, predicate.IsNullSafeEqual))))
        {
            return CardinalityConstants.ClampSelectivity(1.0 / Math.Max(1.0, Math.Min(left.FilteredRows, right.FilteredRows)));
        }

        if (leftDistinct is { } dL && rightDistinct is { } dR)
        {
            var baseEqSel = 1.0 / Math.Max(1.0, Math.Max(dL, dR));
            if (predicate.IsNullSafeEqual)
            {
                baseEqSel += NullFraction(leftStat, left.BaseRows) * NullFraction(rightStat, right.BaseRows);
            }

            return CardinalityConstants.ClampSelectivity(baseEqSel);
        }

        var cL = Math.Max(1.0, useSimple ? left.FilteredRows : left.BaseRows);
        var cR = Math.Max(1.0, useSimple ? right.FilteredRows : right.BaseRows);
        if (options.Estimator == CardinalityEstimator.New)
        {
            var effL = leftDistinct ?? Math.Sqrt(cL);
            var effR = rightDistinct ?? Math.Sqrt(cR);
            return CardinalityConstants.ClampSelectivity(1.0 / Math.Max(1.0, Math.Max(effL, effR)));
        }

        if (leftDistinct is { } knownL)
        {
            return CardinalityConstants.ClampSelectivity(1.0 / Math.Max(1.0, knownL));
        }

        if (rightDistinct is { } knownR)
        {
            return CardinalityConstants.ClampSelectivity(1.0 / Math.Max(1.0, knownR));
        }

        return CardinalityConstants.SelectivityEqual;
    }

    private static double EstimateSemiJoinSelectivity(
        JoinInput left,
        JoinInput right,
        IReadOnlyList<JoinPredicate> predicates,
        bool isLeftExposed,
        bool isAnti,
        CardinalityModelOptions options)
    {
        var useSimple = UseSimpleContainment(options);
        var exposed = isLeftExposed ? left : right;
        var other = isLeftExposed ? right : left;

        var eqPreds = predicates.Where(p => p.Operator == ComparisonOperator.Equal).ToList();
        var otherPreds = predicates.Where(p => p.Operator != ComparisonOperator.Equal).ToList();

        var selectivity = 1.0;
        double? distinctCountFloorDExposed = null;
        if (eqPreds.Count > 1)
        {
            var exposedCols = eqPreds.Select(p => isLeftExposed ? p.LeftColumnName : p.RightColumnName).ToList();
            var otherCols = eqPreds.Select(p => isLeftExposed ? p.RightColumnName : p.LeftColumnName).ToList();
            var exposedRows = useSimple ? exposed.FilteredRows : exposed.BaseRows;
            var otherRows = useSimple ? other.FilteredRows : other.BaseRows;
            var dExposed = GroupByAndTopCardinalityEstimator.EstimateGroupBy(exposed.Table, exposedCols, exposed.BaseRows, exposedRows, options);
            var dOtherBase = GroupByAndTopCardinalityEstimator.EstimateGroupBy(other.Table, otherCols, other.BaseRows, otherRows, options);
            var multiSel = CardinalityConstants.ClampSelectivity(Math.Min(dExposed, dOtherBase) / Math.Max(1.0, dExposed));
            if (!useSimple && other.FilteredRows < other.BaseRows)
            {
                if (other.FilteredRows <= 0.0)
                {
                    multiSel = 0.0;
                }
                else
                {
                    var dOtherFilt = GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(other.BaseRows, dOtherBase, other.FilteredRows);
                    multiSel = CardinalityConstants.ClampSelectivity(multiSel * Math.Clamp(dOtherFilt / Math.Max(1.0, dOtherBase), 0.0, 1.0));
                }
            }

            if (options.Estimator == CardinalityEstimator.Legacy)
            {
                foreach (var eq in eqPreds)
                {
                    multiSel = Math.Min(multiSel, EstimateSingleSemiJoinEqualitySelectivity(exposed, other, eq, isLeftExposed, useSimple, options, isAnti, out _));
                }
            }
            else
            {
                distinctCountFloorDExposed = dExposed;
            }

            selectivity *= multiSel;
        }
        else if (eqPreds.Count == 1)
        {
            selectivity *= EstimateSingleSemiJoinEqualitySelectivity(exposed, other, eqPreds[0], isLeftExposed, useSimple, options, isAnti, out distinctCountFloorDExposed);
        }

        foreach (var pred in otherPreds)
        {
            selectivity *= EstimateSingleSemiJoinNonEqualitySelectivity(exposed, other, pred, isLeftExposed, options);
        }

        var boundedSemi = CardinalityConstants.ClampSelectivity(selectivity);
        if (!isAnti)
        {
            return boundedSemi;
        }

        if (distinctCountFloorDExposed is > 0.0 && otherPreds.Count == 0 && options.Estimator == CardinalityEstimator.New)
        {
            var dExp = distinctCountFloorDExposed.Value;
            var matchedDistinct = dExp * boundedSemi;
            var unmatchedDistinct = Math.Max(Math.Min(dExp, 1.0), dExp - matchedDistinct);
            return CardinalityConstants.ClampSelectivity(unmatchedDistinct / Math.Max(1.0, dExp));
        }

        return CardinalityConstants.ClampSelectivity(1.0 - boundedSemi);
    }

    private static double EstimateSingleSemiJoinNonEqualitySelectivity(
        JoinInput exposed,
        JoinInput other,
        JoinPredicate pred,
        bool isLeftExposed,
        CardinalityModelOptions options)
    {
        var exposedCol = isLeftExposed ? pred.LeftColumnName : pred.RightColumnName;
        var otherCol = isLeftExposed ? pred.RightColumnName : pred.LeftColumnName;
        var op = isLeftExposed ? pred.Operator : Ir.ScalarOp.FlipComparison(pred.Operator);

        var exposedStat = HistogramEvaluator.FindLeadingColumnStatistics(exposed.Table, exposedCol);
        var otherStat = HistogramEvaluator.FindLeadingColumnStatistics(other.Table, otherCol);
        if (exposedStat is not null && otherStat is not null
            && exposedStat.HistogramSteps.Count > 0 && otherStat.HistogramSteps.Count > 0)
        {
            var otherSteps = otherStat.HistogramSteps.Where(s => s.RangeHighKey is not null).ToList();
            if (otherSteps.Count > 0)
            {
                var exposedRows = Math.Max(1.0, exposed.BaseRows);
                var otherRows = Math.Max(1.0, other.BaseRows);
                if (op is ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual)
                {
                    return HistogramEvaluator.EvaluateRange(exposedStat, op, otherSteps[0].RangeHighKey, exposedRows, options);
                }

                if (op is ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual)
                {
                    return HistogramEvaluator.EvaluateRange(exposedStat, op, otherSteps[^1].RangeHighKey, exposedRows, options);
                }

                if (op == ComparisonOperator.NotEqual)
                {
                    var otherDistinct = HistogramEvaluator.DistinctCount(otherStat, otherRows);
                    if (otherDistinct <= 1.0 && otherSteps.Count == 1)
                    {
                        return HistogramEvaluator.EvaluateRange(exposedStat, ComparisonOperator.NotEqual, otherSteps[0].RangeHighKey, exposedRows, options);
                    }

                    return CardinalityConstants.ClampSelectivity(1.0 - HistogramEvaluator.NullProbability(exposedStat, exposedRows));
                }
            }
        }

        return op == ComparisonOperator.NotEqual
            ? CardinalityConstants.SelectivityNotEqual
            : CardinalityConstants.SelectivityGreaterThan;
    }

    private static double EstimateSingleSemiJoinEqualitySelectivity(
        JoinInput exposed,
        JoinInput other,
        JoinPredicate pred,
        bool isLeftExposed,
        bool useSimple,
        CardinalityModelOptions options,
        bool isAnti,
        out double? distinctCountDExposed)
    {
        distinctCountDExposed = null;
        var exposedCol = isLeftExposed ? pred.LeftColumnName : pred.RightColumnName;
        var otherCol = isLeftExposed ? pred.RightColumnName : pred.LeftColumnName;
        var exposedStat = HistogramEvaluator.FindLeadingColumnStatistics(exposed.Table, exposedCol);
        var otherStat = HistogramEvaluator.FindLeadingColumnStatistics(other.Table, otherCol);

        if (exposedStat is not null && otherStat is not null
            && exposedStat.HistogramSteps.Count > 0 && otherStat.HistogramSteps.Count > 0)
        {
            var histSel = EstimateHistogramSemiJoinSelectivity(exposed, other, exposedStat, otherStat, useSimple, options, pred.IsNullSafeEqual, isAnti);
            if (!useSimple && other.FilteredRows < other.BaseRows)
            {
                if (other.FilteredRows <= 0.0)
                {
                    return 0.0;
                }

                var dOtherBase = Math.Max(1.0, HistogramEvaluator.DistinctCount(otherStat, Math.Max(1.0, other.BaseRows)));
                var dOtherFilt = GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(other.BaseRows, dOtherBase, other.FilteredRows);
                return CardinalityConstants.ClampSelectivity(histSel * Math.Clamp(dOtherFilt / dOtherBase, 0.0, 1.0));
            }

            return histSel;
        }

        if (options.Estimator == CardinalityEstimator.New
            && ((exposedStat is null && otherStat is not null && IsUniqueJoinColumn(exposed, exposedCol, pred.IsNullSafeEqual))
                || (otherStat is null && exposedStat is not null && IsUniqueJoinColumn(other, otherCol, pred.IsNullSafeEqual))))
        {
            return CardinalityConstants.SelectivityEqual;
        }

        var resolvedExposed = ResolveJoinColumnDistinct(exposed, exposedCol, exposedStat, useSimple, options.Estimator, pred.IsNullSafeEqual);
        var resolvedOther = ResolveJoinColumnDistinct(other, otherCol, otherStat, useSimple, options.Estimator, pred.IsNullSafeEqual);
        if (options.Estimator == CardinalityEstimator.Legacy && (resolvedExposed is null || resolvedOther is null))
        {
            return CardinalityConstants.SelectivityEqual;
        }

        var cExposed = Math.Max(1.0, useSimple ? exposed.FilteredRows : exposed.BaseRows);
        var cOther = Math.Max(1.0, useSimple ? other.FilteredRows : other.BaseRows);
        var dExposed = resolvedExposed ?? Math.Sqrt(cExposed);
        var dOther = resolvedOther ?? Math.Sqrt(cOther);
        distinctCountDExposed = dExposed;

        var baseSel = CardinalityConstants.ClampSelectivity(Math.Min(dExposed, dOther) / Math.Max(1.0, dExposed));
        if (!useSimple && other.FilteredRows < other.BaseRows)
        {
            if (other.FilteredRows <= 0.0)
            {
                return 0.0;
            }

            var dOtherFilt = GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(other.BaseRows, dOther, other.FilteredRows);
            return CardinalityConstants.ClampSelectivity(baseSel * Math.Clamp(dOtherFilt / Math.Max(1.0, dOther), 0.0, 1.0));
        }

        return baseSel;
    }

    internal static double AscendingKeyDelta(CatalogStatisticsInfo stat, double currentRows)
    {
        var properties = stat.Properties;
        if (properties?.ModificationCounter is not { } modificationCounter || modificationCounter == 0)
        {
            return 0.0;
        }

        var unfilteredRows = properties.UnfilteredRows ?? properties.Rows ?? 0L;
        var delta = (modificationCounter + (currentRows - unfilteredRows)) * 0.5;
        return delta > 0.0 ? delta : 0.0;
    }

    private static bool AscendingKeyRangeGateOpen(CardinalityModelOptions options) =>
        options.EffectiveCompatibilityLevel >= 170 || options.QueryOptimizerHotfixesEnabled;

    private static (double Added, double Bound)? AscendingKeyExtent(CatalogStatisticsInfo stat, double currentRows)
    {
        var sampledRows = stat.Properties?.RowsSampled ?? stat.Properties?.Rows ?? 0L;
        var added = Math.Max(1.0, currentRows - sampledRows);
        var bound = Math.Max(currentRows, HistogramEvaluator.TotalHistogramRows(stat, currentRows));
        return bound > 0.0 ? (added, bound) : null;
    }

    internal static bool AscendingKeyApplies(
        CatalogStatisticsInfo firstStat,
        double firstBaseRows,
        CatalogStatisticsInfo secondStat,
        double secondBaseRows,
        CardinalityModelOptions options) =>
        options.Estimator == CardinalityEstimator.New
        && !options.DisableAscendingKeyLogic
        && (AscendingKeyDelta(firstStat, firstBaseRows) > 0.0 || AscendingKeyDelta(secondStat, secondBaseRows) > 0.0);

    internal static double AscendingKeySemiSelectivity(
        JoinInput exposed,
        JoinInput other,
        CatalogStatisticsInfo exposedStat,
        CatalogStatisticsInfo otherStat,
        CardinalityModelOptions options)
    {
        var dE = Math.Max(1.0, HistogramEvaluator.DistinctCount(exposedStat, exposed.BaseRows));
        var dO = Math.Max(1.0, HistogramEvaluator.DistinctCount(otherStat, other.BaseRows));
        var ascSel = Math.Min(dE, dO) / dE;
        if (AscendingKeyRangeGateOpen(options)
            && AscendingKeyExtent(exposedStat, exposed.BaseRows) is { } exposedExtent
            && AscendingKeyExtent(otherStat, other.BaseRows) is { } otherExtent)
        {
            ascSel *= Math.Max(exposedExtent.Added, otherExtent.Added) / exposedExtent.Bound;
        }

        return CardinalityConstants.ClampSelectivity(ascSel);
    }

    internal static double AscendingKeyEquiSelectivity(
        JoinInput left,
        JoinInput right,
        CatalogStatisticsInfo leftStat,
        CatalogStatisticsInfo rightStat,
        CardinalityModelOptions options)
    {
        var dL = Math.Max(1.0, HistogramEvaluator.DistinctCount(leftStat, left.BaseRows));
        var dR = Math.Max(1.0, HistogramEvaluator.DistinctCount(rightStat, right.BaseRows));
        var ascSel = 1.0 / Math.Max(dL, dR);
        if (AscendingKeyRangeGateOpen(options)
            && AscendingKeyExtent(leftStat, left.BaseRows) is { } leftExtent
            && AscendingKeyExtent(rightStat, right.BaseRows) is { } rightExtent)
        {
            ascSel = (rightExtent.Added * leftExtent.Added) / (rightExtent.Bound * leftExtent.Bound) * ascSel;
        }

        return CardinalityConstants.ClampSelectivity(ascSel);
    }

    internal static double EstimateHistogramSemiJoinSelectivity(
        JoinInput exposed,
        JoinInput other,
        CatalogStatisticsInfo exposedStat,
        CatalogStatisticsInfo otherStat,
        bool useSimpleContainment,
        CardinalityModelOptions options,
        bool isNullSafeEqual = false,
        bool isAnti = false)
    {
        var exposedTotal = Math.Max(1.0, HistogramEvaluator.TotalHistogramRows(exposedStat, exposed.BaseRows));
        var otherTotalBase = Math.Max(1.0, HistogramEvaluator.TotalHistogramRows(otherStat, other.BaseRows));
        var scaleExposed = exposed.BaseRows > 0 ? Math.Clamp(exposed.FilteredRows / exposed.BaseRows, 0.0, 1.0) : 1.0;
        var scaleOther = other.BaseRows > 0 ? Math.Clamp(other.FilteredRows / other.BaseRows, 0.0, 1.0) : 1.0;

        var exposedSteps = exposedStat.HistogramSteps.Where(s => s.RangeHighKey is not null).ToList();
        var otherSteps = otherStat.HistogramSteps.Where(s => s.RangeHighKey is not null).ToList();
        if (exposedSteps.Count == 0 || otherSteps.Count == 0)
        {
            return CardinalityConstants.SelectivityEqual;
        }

        var useFine = ShouldUseFineHistogramAlignment(exposedStat, exposedTotal, otherStat, otherTotalBase, options);
        var coarseAlignment = !useFine;
        var boundaries = useFine
            ? CollectMergedBoundaries(exposedSteps, otherSteps)
            : CollectCoarseOverlapBoundaries(exposedSteps, otherSteps);
        var matchedExposedRows = 0.0;
        object? prevBound = null;

        foreach (var bound in boundaries)
        {
            var isCoarseOverlapLower = coarseAlignment && prevBound is null;
            var eInt = SliceStep(exposedSteps, prevBound, bound, coarseAlignment, isCoarseOverlapLower);
            var oInt = SliceStep(otherSteps, prevBound, bound, coarseAlignment, isCoarseOverlapLower);

            if (eInt.RangeDistinct > 0 && oInt.RangeDistinct > 0)
            {
                var dE = useSimpleContainment
                    ? GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(eInt.RangeRows, eInt.RangeDistinct, eInt.RangeRows * scaleExposed, options.Estimator)
                    : eInt.RangeDistinct;
                var dO = useSimpleContainment
                    ? GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(oInt.RangeRows, oInt.RangeDistinct, oInt.RangeRows * scaleOther, options.Estimator)
                    : oInt.RangeDistinct;
                var rowsE = useSimpleContainment ? eInt.RangeRows * scaleExposed : eInt.RangeRows;
                if (dE > 0.0 && dO > 0.0)
                {
                    matchedExposedRows += (Math.Min(dE, dO) / dE) * rowsE;
                }
            }

            if (eInt.BoundaryEqualRows > 0)
            {
                if (oInt.BoundaryEqualRows > 0 || oInt.RangeDistinct >= 1.0)
                {
                    matchedExposedRows += useSimpleContainment ? eInt.BoundaryEqualRows * scaleExposed : eInt.BoundaryEqualRows;
                }
                else if (oInt.RangeDistinct > 0.0)
                {
                    var prob = Math.Min(1.0, oInt.RangeDistinct);
                    matchedExposedRows += (useSimpleContainment ? eInt.BoundaryEqualRows * scaleExposed : eInt.BoundaryEqualRows) * prob;
                }
            }

            prevBound = bound;
        }

        if (isNullSafeEqual)
        {
            var exposedNulls = NullRows(exposedStat);
            var otherNulls = NullRows(otherStat);
            if (exposedNulls > 0.0 && otherNulls > 0.0)
            {
                matchedExposedRows += useSimpleContainment ? exposedNulls * scaleExposed : exposedNulls;
            }
        }

        if (matchedExposedRows <= 0.0
            && !isAnti
            && AscendingKeyApplies(exposedStat, exposed.BaseRows, otherStat, other.BaseRows, options))
        {
            return AscendingKeySemiSelectivity(exposed, other, exposedStat, otherStat, options);
        }

        var denom = useSimpleContainment ? Math.Max(1.0, exposedTotal * scaleExposed) : exposedTotal;
        return CardinalityConstants.ClampSelectivity(matchedExposedRows / denom);
    }

    internal static double EstimateHistogramEquijoinSelectivity(
        JoinInput left,
        JoinInput right,
        CatalogStatisticsInfo leftStat,
        CatalogStatisticsInfo rightStat,
        bool useSimpleContainment,
        CardinalityModelOptions options,
        bool isNullSafeEqual = false)
    {
        var leftTotalBase = Math.Max(1.0, HistogramEvaluator.TotalHistogramRows(leftStat, left.BaseRows));
        var rightTotalBase = Math.Max(1.0, HistogramEvaluator.TotalHistogramRows(rightStat, right.BaseRows));

        var scaleL = left.BaseRows > 0 ? Math.Clamp(left.FilteredRows / left.BaseRows, 0.0, 1.0) : 1.0;
        var scaleR = right.BaseRows > 0 ? Math.Clamp(right.FilteredRows / right.BaseRows, 0.0, 1.0) : 1.0;

        var leftSteps = leftStat.HistogramSteps.Where(s => s.RangeHighKey is not null).ToList();
        var rightSteps = rightStat.HistogramSteps.Where(s => s.RangeHighKey is not null).ToList();
        if (leftSteps.Count == 0 || rightSteps.Count == 0)
        {
            return 1.0 / Math.Max(leftTotalBase, rightTotalBase);
        }

        var useFine = ShouldUseFineHistogramAlignment(leftStat, leftTotalBase, rightStat, rightTotalBase, options);
        var coarseAlignment = !useFine;
        var boundaries = useFine
            ? CollectMergedBoundaries(leftSteps, rightSteps)
            : CollectCoarseOverlapBoundaries(leftSteps, rightSteps);
        var joinedRows = 0.0;
        object? prevBound = null;

        foreach (var bound in boundaries)
        {
            var isCoarseOverlapLower = coarseAlignment && prevBound is null;
            var leftInterval = SliceStep(leftSteps, prevBound, bound, coarseAlignment, isCoarseOverlapLower);
            var rightInterval = SliceStep(rightSteps, prevBound, bound, coarseAlignment, isCoarseOverlapLower);

            if (leftInterval.RangeDistinct > 0 && rightInterval.RangeDistinct > 0)
            {
                joinedRows += ComputeIntervalJoinRows(leftInterval, rightInterval, scaleL, scaleR, useSimpleContainment, options.Estimator);
            }

            if (leftInterval.BoundaryEqualRows > 0 && rightInterval.BoundaryEqualRows > 0)
            {
                joinedRows += ComputeBoundaryJoinRows(
                    leftInterval.BoundaryEqualRows, rightInterval.BoundaryEqualRows, scaleL, scaleR, useSimpleContainment);
            }
            else if (leftInterval.BoundaryEqualRows > 0 && rightInterval.BoundaryEqualRows <= 0 && rightInterval.RangeDistinct > 0 && rightInterval.RangeRows > 0)
            {
                var rightAvg = rightInterval.RangeRows / Math.Max(1.0, rightInterval.RangeDistinct);
                joinedRows += ComputeBoundaryJoinRows(
                    leftInterval.BoundaryEqualRows, rightAvg, scaleL, scaleR, useSimpleContainment);
            }
            else if (rightInterval.BoundaryEqualRows > 0 && leftInterval.BoundaryEqualRows <= 0 && leftInterval.RangeDistinct > 0 && leftInterval.RangeRows > 0)
            {
                var leftAvg = leftInterval.RangeRows / Math.Max(1.0, leftInterval.RangeDistinct);
                joinedRows += ComputeBoundaryJoinRows(
                    leftAvg, rightInterval.BoundaryEqualRows, scaleL, scaleR, useSimpleContainment);
            }

            prevBound = bound;
        }

        if (isNullSafeEqual)
        {
            var leftNulls = NullRows(leftStat);
            var rightNulls = NullRows(rightStat);
            if (leftNulls > 0.0 && rightNulls > 0.0)
            {
                joinedRows += ComputeBoundaryJoinRows(leftNulls, rightNulls, scaleL, scaleR, useSimpleContainment);
            }
        }

        if (joinedRows <= 0.0 && AscendingKeyApplies(leftStat, left.BaseRows, rightStat, right.BaseRows, options))
        {
            return AscendingKeyEquiSelectivity(left, right, leftStat, rightStat, options);
        }

        var denom = useSimpleContainment
            ? Math.Max(1.0, leftTotalBase * scaleL) * Math.Max(1.0, rightTotalBase * scaleR)
            : leftTotalBase * rightTotalBase;

        return CardinalityConstants.ClampSelectivity(joinedRows / denom);
    }

    private static double AdjustForOverPopulatedDimension(
        JoinInput left,
        JoinInput right,
        CatalogStatisticsInfo leftStat,
        CatalogStatisticsInfo rightStat,
        double sel,
        bool useSimpleContainment,
        CardinalityModelOptions options)
    {
        if (options.Estimator != CardinalityEstimator.New || useSimpleContainment || sel <= 0.0)
        {
            return sel;
        }

        var adjusted = TryAdjustSingleOverPopulatedSide(left, right, leftStat, rightStat, sel, options.Estimator);
        if (adjusted is { } leftAdj)
        {
            return leftAdj;
        }

        return TryAdjustSingleOverPopulatedSide(right, left, rightStat, leftStat, sel, options.Estimator) ?? sel;
    }

    private static double? TryAdjustSingleOverPopulatedSide(
        JoinInput dimSide,
        JoinInput otherSide,
        CatalogStatisticsInfo dimStat,
        CatalogStatisticsInfo otherStat,
        double sel,
        CardinalityEstimator estimator)
    {
        if (dimSide.FilteredRows >= dimSide.BaseRows || dimSide.FilteredRows <= 0.0)
        {
            return null;
        }

        var dimTotal = HistogramEvaluator.TotalHistogramRows(dimStat, dimSide.BaseRows);
        var dimBaseDistinct = HistogramEvaluator.DistinctCount(dimStat, Math.Max(1.0, dimSide.BaseRows));
        if (dimTotal <= 0.0 || !IsAssumeUniqueStat(dimStat, dimTotal, dimBaseDistinct))
        {
            return null;
        }

        var otherDistinct = Math.Max(1.0, HistogramEvaluator.DistinctCount(otherStat, Math.Max(1.0, otherSide.BaseRows)));
        if (dimBaseDistinct <= otherDistinct)
        {
            return null;
        }

        var dimFilteredDistinct = GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(
            dimSide.BaseRows, dimBaseDistinct, dimSide.FilteredRows, estimator);
        if (dimFilteredDistinct > otherDistinct)
        {
            return null;
        }

        var scaled = sel * (dimBaseDistinct / otherDistinct);
        var cap = Math.Min(1.0, 1.0 / Math.Max(1.0, dimSide.FilteredRows));
        return CardinalityConstants.ClampSelectivity(Math.Min(scaled, cap));
    }

    internal static bool IsAssumeUniqueStat(CatalogStatisticsInfo stat, double totalRows, double distinctCount)
    {
        if (distinctCount <= 0.0 || totalRows <= 0.0)
        {
            return false;
        }

        return (NullRows(stat) <= 0.0 && totalRows <= distinctCount * 1.1)
            || distinctCount >= totalRows * 0.999;
    }

    internal static bool ShouldUseFineHistogramAlignment(
        CatalogStatisticsInfo leftStat,
        double leftTotalRows,
        CatalogStatisticsInfo rightStat,
        double rightTotalRows,
        CardinalityModelOptions options) =>
        options.UseFineHistogramJoinAlignment
        || (options.Estimator == CardinalityEstimator.New
            && HasHeavyHitterStep(leftStat, leftTotalRows)
            && HasHeavyHitterStep(rightStat, rightTotalRows));

    internal static bool HasHeavyHitterStep(CatalogStatisticsInfo stat, double totalRows)
    {
        if (totalRows <= 0.0 || stat.HistogramSteps.Count == 0)
        {
            return false;
        }

        var threshold = totalRows / 3.0;
        foreach (var step in stat.HistogramSteps)
        {
            if (step.RangeHighKey is null)
            {
                continue;
            }

            if (step.EqualRows >= threshold)
            {
                return true;
            }

            if (step.DistinctRangeRows > 0.0 && (step.EqualRows / step.DistinctRangeRows) >= threshold)
            {
                return true;
            }
        }

        return false;
    }

    private static double NullRows(CatalogStatisticsInfo stat)
    {
        var nullStep = stat.HistogramSteps.FirstOrDefault(s => s.RangeHighKey is null);
        return nullStep?.EqualRows ?? 0.0;
    }

    private static double NullFraction(CatalogStatisticsInfo? stat, double baseRows)
    {
        if (stat is null || baseRows <= 0.0)
        {
            return 0.0;
        }

        var total = Math.Max(1.0, HistogramEvaluator.TotalHistogramRows(stat, baseRows));
        return Math.Clamp(NullRows(stat) / total, 0.0, 1.0);
    }

    private static double AdjustForRedundantJoinKeyFilter(
        JoinInput left,
        JoinInput right,
        JoinPredicate predicate,
        double sel,
        bool useSimpleContainment,
        CardinalityModelOptions options)
    {
        if (useSimpleContainment
            || sel <= 0.0
            || left.FilterPredicate is null
            || right.FilterPredicate is null)
        {
            return sel;
        }

        var isSelfJoinSameCol = string.Equals(left.Table.QualifiedName, right.Table.QualifiedName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(predicate.LeftColumnName, predicate.RightColumnName, StringComparison.OrdinalIgnoreCase);

        var leftKeyPred = ExtractColumnFilter(left.FilterPredicate, predicate.LeftColumnName);
        var rightKeyPred = ExtractColumnFilter(right.FilterPredicate, predicate.RightColumnName);
        if (leftKeyPred is not null && rightKeyPred is not null)
        {
            var leftKeySel = FilterCardinalityEstimator.EstimateSelectivity(left.Table, leftKeyPred, options);
            var rightKeySel = FilterCardinalityEstimator.EstimateSelectivity(right.Table, rightKeyPred, options);
            if (isSelfJoinSameCol && !options.DisableRedundantFilterJoinAdjustment)
            {
                var selfFactor = leftKeySel * rightKeySel;
                if (selfFactor is > 0.0 and < 1.0)
                {
                    return CardinalityConstants.ClampSelectivity(sel / selfFactor);
                }
            }

            var redundantFactor = Math.Max(leftKeySel, rightKeySel);
            if (redundantFactor is > 0.0 and < 1.0)
            {
                return CardinalityConstants.ClampSelectivity(sel / redundantFactor);
            }

            return sel;
        }

        if (isSelfJoinSameCol
            && !options.DisableRedundantFilterJoinAdjustment
            && left.FilterPredicate.Equals(right.FilterPredicate))
        {
            var sharedFilterSel = FilterCardinalityEstimator.EstimateSelectivity(left.Table, left.FilterPredicate, options);
            if (sharedFilterSel is > 0.0 and < 1.0)
            {
                return CardinalityConstants.ClampSelectivity(sel / sharedFilterSel);
            }
        }

        return sel;
    }

    private static IFilterPredicate? ExtractColumnFilter(IFilterPredicate predicate, string columnName)
    {
        if (predicate is AndFilterPredicate andPred)
        {
            var matched = new List<IFilterPredicate>();
            foreach (var child in andPred.Children)
            {
                if (ExtractColumnFilter(child, columnName) is { } sub)
                {
                    matched.Add(sub);
                }
            }

            return matched.Count switch
            {
                0 => null,
                1 => matched[0],
                _ => new AndFilterPredicate(matched),
            };
        }

        return PredicateTargetsColumn(predicate, columnName) ? predicate : null;
    }

    private static bool PredicateTargetsColumn(IFilterPredicate predicate, string columnName) => predicate switch
    {
        ColumnComparisonPredicate cmp => string.Equals(cmp.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        ColumnBetweenPredicate btw => string.Equals(btw.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        ColumnInListPredicate inList => string.Equals(inList.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        ColumnLikePredicate like => string.Equals(like.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        ColumnNullPredicate nullPred => string.Equals(nullPred.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    private static double ComputeIntervalJoinRows(
        (double RangeRows, double RangeDistinct, double BoundaryEqualRows) leftInterval,
        (double RangeRows, double RangeDistinct, double BoundaryEqualRows) rightInterval,
        double scaleL,
        double scaleR,
        bool useSimpleContainment,
        CardinalityEstimator estimator)
    {
        if (useSimpleContainment)
        {
            var rowsLFilt = leftInterval.RangeRows * scaleL;
            var rowsRFilt = rightInterval.RangeRows * scaleR;
            var dLFilt = GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(leftInterval.RangeRows, leftInterval.RangeDistinct, rowsLFilt, estimator);
            var dRFilt = GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(rightInterval.RangeRows, rightInterval.RangeDistinct, rowsRFilt, estimator);
            if (dLFilt <= 0.0 || dRFilt <= 0.0)
            {
                return 0.0;
            }

            var avgLFilt = rowsLFilt / dLFilt;
            var avgRFilt = rowsRFilt / dRFilt;
            return Math.Min(dLFilt, dRFilt) * avgLFilt * avgRFilt;
        }

        var avgL = leftInterval.RangeRows / leftInterval.RangeDistinct;
        var avgR = rightInterval.RangeRows / rightInterval.RangeDistinct;
        var matched = Math.Min(leftInterval.RangeDistinct, rightInterval.RangeDistinct);
        return matched * avgL * avgR;
    }

    private static double ComputeBoundaryJoinRows(
        double leftEqRows,
        double rightEqRows,
        double scaleL,
        double scaleR,
        bool useSimpleContainment)
    {
        if (!useSimpleContainment)
        {
            return leftEqRows * rightEqRows;
        }

        return leftEqRows * scaleL * rightEqRows * scaleR;
    }

    private static List<object> CollectMergedBoundaries(
        List<CatalogHistogramStep> leftSteps,
        List<CatalogHistogramStep> rightSteps)
    {
        var all = new List<object>(leftSteps.Count + rightSteps.Count);
        all.AddRange(leftSteps.Select(s => s.RangeHighKey!));
        all.AddRange(rightSteps.Select(s => s.RangeHighKey!));
        all.Sort(HistogramEvaluator.CompareKeys);

        var distinct = new List<object>(all.Count);
        foreach (var item in all)
        {
            if (distinct.Count == 0 || HistogramEvaluator.CompareKeys(distinct[^1], item) != 0)
            {
                distinct.Add(item);
            }
        }

        return distinct;
    }

    private static List<object> CollectCoarseOverlapBoundaries(
        List<CatalogHistogramStep> leftSteps,
        List<CatalogHistogramStep> rightSteps)
    {
        if (leftSteps.Count == 0 || rightSteps.Count == 0)
        {
            return [];
        }

        var leftMin = leftSteps[0].RangeHighKey!;
        var leftMax = leftSteps[^1].RangeHighKey!;
        var rightMin = rightSteps[0].RangeHighKey!;
        var rightMax = rightSteps[^1].RangeHighKey!;

        var minOverlap = HistogramEvaluator.CompareKeys(leftMin, rightMin) >= 0 ? leftMin : rightMin;
        var maxOverlap = HistogramEvaluator.CompareKeys(leftMax, rightMax) <= 0 ? leftMax : rightMax;
        var cmp = HistogramEvaluator.CompareKeys(minOverlap, maxOverlap);
        if (cmp > 0)
        {
            return [];
        }

        return cmp == 0 ? [minOverlap] : [minOverlap, maxOverlap];
    }

    private static (double RangeRows, double RangeDistinct, double BoundaryEqualRows) SliceStep(
        List<CatalogHistogramStep> steps,
        object? prevBound,
        object bound,
        bool coarseAlignment = false,
        bool isCoarseOverlapLower = false)
    {
        var boundaryEq = 0.0;
        var rangeRows = 0.0;
        var rangeDistinct = 0.0;

        if (isCoarseOverlapLower)
        {
            object? low = null;
            foreach (var step in steps)
            {
                var high = step.RangeHighKey!;
                var cmp = HistogramEvaluator.CompareKeys(bound, high);
                if (cmp == 0)
                {
                    boundaryEq = step.EqualRows;
                    break;
                }

                if (cmp < 0)
                {
                    if (low is not null && step.DistinctRangeRows > 0.0 && step.RangeRows > 0.0)
                    {
                        boundaryEq = step.AverageRangeRows > 0.0
                            ? step.AverageRangeRows
                            : step.RangeRows / Math.Max(1.0, step.DistinctRangeRows);
                    }

                    break;
                }

                low = high;
            }

            return (0.0, 0.0, boundaryEq);
        }

        object? stepLow = null;
        foreach (var step in steps)
        {
            var stepHigh = step.RangeHighKey!;
            var cmpHighToBound = HistogramEvaluator.CompareKeys(stepHigh, bound);
            var emitStandaloneBoundary = !coarseAlignment;
            if (cmpHighToBound == 0 && emitStandaloneBoundary)
            {
                boundaryEq = step.EqualRows;
            }

            if (prevBound is not null && HistogramEvaluator.CompareKeys(stepHigh, prevBound) <= 0)
            {
                stepLow = stepHigh;
                continue;
            }

            if (stepLow is not null && HistogramEvaluator.CompareKeys(stepLow, bound) >= 0)
            {
                break;
            }

            var frac = ComputeOverlapFraction(stepLow, stepHigh, prevBound, bound);
            rangeRows += step.RangeRows * frac;
            rangeDistinct += step.DistinctRangeRows * frac;

            if ((cmpHighToBound < 0 || (cmpHighToBound == 0 && !emitStandaloneBoundary)) && step.EqualRows > 0.0)
            {
                rangeRows += step.EqualRows;
                rangeDistinct += 1.0;
            }

            stepLow = stepHigh;
        }

        return (rangeRows, rangeDistinct, boundaryEq);
    }

    private static double ComputeOverlapFraction(
        object? stepLow,
        object stepHigh,
        object? sliceLow,
        object sliceHigh)
    {
        double fLow;
        if (sliceLow is null || (stepLow is not null && HistogramEvaluator.CompareKeys(sliceLow, stepLow) <= 0))
        {
            fLow = 0.0;
        }
        else
        {
            fLow = stepLow is null ? 0.5 : HistogramEvaluator.InterpolateFraction(sliceLow, stepLow, stepHigh);
        }

        double fHigh;
        if (HistogramEvaluator.CompareKeys(sliceHigh, stepHigh) >= 0)
        {
            fHigh = 1.0;
        }
        else
        {
            fHigh = stepLow is null ? 0.5 : HistogramEvaluator.InterpolateFraction(sliceHigh, stepLow, stepHigh);
        }

        return Math.Max(0.0, fHigh - fLow);
    }

    private static bool IsUniqueJoinColumn(JoinInput input, string columnName, bool isNullSafeEqual = false) =>
        input.Table.Indexes.Any(i =>
            i.IsUnique && !i.IsDisabled
            && i.KeyColumns.Count == 1
            && string.Equals(i.KeyColumns[0], columnName, StringComparison.OrdinalIgnoreCase)
            && IsFilteredIndexSatisfiedForJoin(i, input, columnName, isNullSafeEqual));

    private static bool IsFilteredIndexSatisfiedForJoin(CatalogIndex index, JoinInput input, string columnName, bool isNullSafeEqual)
    {
        if (!index.IsFiltered)
        {
            return true;
        }

        var notNullPred = new ColumnNullPredicate(columnName, IsNotNull: true);
        if (!isNullSafeEqual && FilterPredicateSubsumption.MatchesFilterDefinition(notNullPred, index.FilterDefinition, input.Table))
        {
            return true;
        }

        if (input.FilterPredicate is not null)
        {
            var combined = isNullSafeEqual
                ? input.FilterPredicate
                : new AndFilterPredicate([input.FilterPredicate, notNullPred]);
            return FilterPredicateSubsumption.MatchesFilterDefinition(combined, index.FilterDefinition, input.Table);
        }

        return false;
    }

    private static double? ResolveJoinColumnDistinct(
        JoinInput input,
        string columnName,
        CatalogStatisticsInfo? stat,
        bool useSimpleContainment,
        CardinalityEstimator estimator,
        bool isNullSafeEqual = false)
    {
        double? baseDistinct = null;
        if (stat is not null)
        {
            baseDistinct = HistogramEvaluator.DistinctCount(stat, Math.Max(1.0, input.BaseRows));
        }
        else if (IsUniqueJoinColumn(input, columnName, isNullSafeEqual))
        {
            baseDistinct = Math.Max(1.0, input.BaseRows);
        }

        if (baseDistinct is not { } d)
        {
            return null;
        }

        if (useSimpleContainment && input.FilteredRows < input.BaseRows)
        {
            return GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(input.BaseRows, d, input.FilteredRows, estimator);
        }

        return d;
    }

    internal static bool UseSimpleContainment(CardinalityModelOptions options) =>
        options.Estimator == CardinalityEstimator.Legacy || options.AssumeJoinPredicateDependsOnFilters;

    private static double EstimateHistogramInequalityJoinSelectivity(
        JoinInput left,
        JoinInput right,
        CatalogStatisticsInfo leftStat,
        CatalogStatisticsInfo rightStat,
        ComparisonOperator op,
        CardinalityModelOptions options)
    {
        var swap = op is ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual;
        var inclusive = op is ComparisonOperator.LessThanOrEqual or ComparisonOperator.GreaterThanOrEqual;
        var lInput = swap ? right : left;
        var rInput = swap ? left : right;
        var lStat = swap ? rightStat : leftStat;
        var rStat = swap ? leftStat : rightStat;

        var leftTotal = Math.Max(1.0, HistogramEvaluator.TotalHistogramRows(lStat, lInput.BaseRows));
        var rightTotal = Math.Max(1.0, HistogramEvaluator.TotalHistogramRows(rStat, rInput.BaseRows));
        var leftSteps = lStat.HistogramSteps.Where(s => s.RangeHighKey is not null).ToList();
        var rightSteps = rStat.HistogramSteps.Where(s => s.RangeHighKey is not null).ToList();
        if (leftSteps.Count == 0 || rightSteps.Count == 0)
        {
            return CardinalityConstants.SelectivityGreaterThan;
        }

        var coarseAlignment = !options.UseFineHistogramJoinAlignment;
        var boundaries = options.UseFineHistogramJoinAlignment
            ? CollectMergedBoundaries(leftSteps, rightSteps)
            : CollectCoarseOverlapBoundaries(leftSteps, rightSteps);
        var matchedPairs = 0.0;
        var cumLeftRows = 0.0;
        object? prevBound = null;

        foreach (var bound in boundaries)
        {
            var lSlice = SliceStep(leftSteps, prevBound, bound, coarseAlignment);
            var rSlice = SliceStep(rightSteps, prevBound, bound, coarseAlignment);

            matchedPairs += cumLeftRows * rSlice.RangeRows;
            if (lSlice.RangeRows > 0.0 && rSlice.RangeRows > 0.0)
            {
                matchedPairs += 0.5 * lSlice.RangeRows * rSlice.RangeRows;
            }

            cumLeftRows += lSlice.RangeRows;

            matchedPairs += cumLeftRows * rSlice.BoundaryEqualRows;
            if (inclusive)
            {
                matchedPairs += lSlice.BoundaryEqualRows * rSlice.BoundaryEqualRows;
            }

            cumLeftRows += lSlice.BoundaryEqualRows;
            prevBound = bound;
        }

        return CardinalityConstants.ClampSelectivity(matchedPairs / (leftTotal * rightTotal));
    }
}
