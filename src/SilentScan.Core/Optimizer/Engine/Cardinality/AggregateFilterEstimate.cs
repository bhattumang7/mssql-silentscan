using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed record AggregateInput(double InputRows, double Groups, EngineStatsState Input, IReadOnlyList<ColRefId> Keys);

internal static class AggregateFilterEstimate
{
    private const int DensityGuessCompatibility = 150;
    private const int WideBoundsCompatibility = 160;

    public static bool TrySelectivity(
        EngineStatsState stats,
        ScalarOp predicate,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        if (stats.AggregateInput is not { } source)
        {
            return false;
        }

        if (options.Estimator == CardinalityEstimator.Legacy)
        {
            return TryLegacy(stats, source, predicate, colRefs, out selectivity);
        }

        if (options.Estimator != CardinalityEstimator.New)
        {
            return false;
        }

        return predicate switch
        {
            ScaComp { Operator: ComparisonOperator.Equal, Left: ScaIntrinsic function, Right: ScaConst { IsNull: false } or ScaParam } =>
                TryKeyEquality(source, function, out selectivity),
            ScaComp { Operator: ComparisonOperator.Equal, Left: ScaConst { IsNull: false } or ScaParam, Right: ScaIntrinsic function } =>
                TryKeyEquality(source, function, out selectivity),
            ScaLike { Column: ScaColRef column, Pattern: ScaConst { Value: string pattern } } like =>
                TryKeyPattern(stats, source, column.ColRef, new LikeEstimation.Predicate(pattern, like.IsNot, like.Escape), colRefs, options, out selectivity),
            ScaComp { Right: ScaConst or ScaParam } comparison =>
                TryCompare(stats, source, comparison.Left, comparison.Operator, comparison.Right, colRefs, options, out selectivity),
            ScaComp { Left: ScaConst or ScaParam } comparison =>
                TryCompare(stats, source, comparison.Right, ScalarOp.FlipComparison(comparison.Operator), comparison.Left, colRefs, options, out selectivity),
            ScaBetween { IsNot: false, Low: ScaConst { IsNull: false, Value: { } low }, High: ScaConst { IsNull: false, Value: { } high } } between =>
                TryInterval(
                    stats,
                    source,
                    between.Column,
                    [(EngineHistogramIntervalFilter.GreaterThanOrEqual, low), (EngineHistogramIntervalFilter.LessThanOrEqual, high)],
                    colRefs,
                    options,
                    out selectivity),
            ScaBetween { IsNot: false, Low: ScaParam or ScaConst { IsNull: false }, High: ScaParam or ScaConst { IsNull: false } } between =>
                TryBounds(stats, source, between, colRefs, options, out selectivity),
            ScaInList list => TryList(stats, source, list, colRefs, options, out selectivity),
            ScaComp { Left: not (ScaConst or ScaParam or ScaSubquery), Right: not (ScaConst or ScaParam or ScaSubquery) } comparison =>
                TryColumnPair(stats, comparison, colRefs, out selectivity),
            _ => false,
        };
    }

    public static bool IsAggregate(EngineStatsState stats, ScalarOp side, ColRefTable colRefs) =>
        stats.AggregateInput is not null && Aggregate(stats, side, colRefs) is not null;

    public static bool TryIntervalUnion(
        EngineStatsState stats,
        ScalarOp side,
        IReadOnlyList<FilterCardinalityEstimator.ScalarInterval> intervals,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        if (options.Estimator != CardinalityEstimator.New
            || stats.AggregateInput is not { } source
            || !IsAggregate(stats, side, colRefs)
            || intervals.Count == 0
            || intervals.Any(static interval =>
                (interval.Low is null && interval.High is null) || interval.Low is string || interval.High is string))
        {
            return false;
        }

        var elements = new List<(int Code, object Value)>(intervals.Count * 2);
        foreach (var interval in intervals)
        {
            if (interval.Low is { } low && interval.High is { } high)
            {
                var order = HistogramEvaluator.CompareKeys(low, high);
                if (order > 0 || (order == 0 && !(interval.LowInclusive && interval.HighInclusive)))
                {
                    continue;
                }

                if (order == 0)
                {
                    elements.Add((EngineHistogramIntervalFilter.Equal, low));
                    continue;
                }
            }

            if (interval.Low is { } from)
            {
                elements.Add((interval.LowInclusive ? EngineHistogramIntervalFilter.GreaterThanOrEqual : EngineHistogramIntervalFilter.GreaterThan, from));
            }

            if (interval.High is { } to)
            {
                elements.Add((interval.HighInclusive ? EngineHistogramIntervalFilter.LessThanOrEqual : EngineHistogramIntervalFilter.LessThan, to));
            }
        }

        return elements.Count == 0
            || TryInterval(stats, source, side, [.. elements], colRefs, options, out selectivity);
    }

    private static bool TryList(
        EngineStatsState stats,
        AggregateInput source,
        ScaInList list,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        var values = new List<object>(list.Values.Count);
        foreach (var item in list.Values)
        {
            if (item is not ScaConst { IsNull: false, Value: { } value } || value is string)
            {
                return false;
            }

            values.Add(value);
        }

        values.Sort(static (left, right) => HistogramEvaluator.CompareKeys(left, right));
        var elements = new List<(int Code, object Value)>(values.Count * 2);
        for (var i = 0; i < values.Count; i++)
        {
            if (i > 0 && HistogramEvaluator.CompareKeys(values[i - 1], values[i]) == 0)
            {
                continue;
            }

            if (list.IsNot)
            {
                elements.Add((EngineHistogramIntervalFilter.LessThan, values[i]));
                elements.Add((EngineHistogramIntervalFilter.GreaterThan, values[i]));
            }
            else
            {
                elements.Add((EngineHistogramIntervalFilter.Equal, values[i]));
            }
        }

        return elements.Count > 0 && TryInterval(stats, source, list.Column, [.. elements], colRefs, options, out selectivity);
    }

    private static bool TryKeyEquality(AggregateInput source, ScaIntrinsic function, out double selectivity)
    {
        selectivity = 0.0;
        if (source.Keys is not [var key] || source.Groups <= 0.0)
        {
            return false;
        }

        var used = function.UsedColRefs().ToList();
        if (used.Count != 1 || used[0] != key)
        {
            return false;
        }

        selectivity = CardinalityConstants.ClampSelectivity(1.0 / source.Groups);
        return true;
    }

    private static bool TryKeyPattern(
        EngineStatsState stats,
        AggregateInput source,
        ColRefId column,
        LikeEstimation.Predicate predicate,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        if (!source.Keys.Contains(column)
            || source.Groups <= 0.0
            || (!predicate.Pattern.Contains('%') && !predicate.Pattern.Contains('_'))
            || !stats.ColumnStats.TryGetValue(column, out var info))
        {
            return false;
        }

        var grouped = info.LeadingStats is { } statistics ? OneRowPerValue(statistics) : null;
        var described = new LikeEstimation.Column(
            colRefs.Get(column).Type,
            info.NullFraction > 0.0 ? CardinalityConstants.ClampSelectivity(1.0 / source.Groups) : 0.0,
            source.Groups,
            source.Keys.Count == 1 ? source.Groups : null)
        {
            HasSummary = false,
        };
        try
        {
            selectivity = LikeEstimation.Estimate(predicate, grouped, described, options, static _ => 0.0);
        }
        catch (UnmodeledEstimateException)
        {
            return false;
        }

        return true;
    }

    private static CatalogStatisticsInfo OneRowPerValue(CatalogStatisticsInfo statistics)
    {
        var steps = statistics.HistogramSteps
            .Select(static step => step with
            {
                EqualRows = step.EqualRows > 0.0 ? 1.0 : 0.0,
                RangeRows = step.DistinctRangeRows,
                AverageRangeRows = step.DistinctRangeRows > 0.0 ? 1.0 : step.AverageRangeRows,
            })
            .ToList();
        var rows = (long)Math.Round(steps.Sum(static step => step.EqualRows + step.RangeRows));
        return statistics with
        {
            HistogramStepsRaw = steps,
            Properties = statistics.Properties is { } properties
                ? properties with { Rows = rows, RowsSampled = rows, UnfilteredRows = rows }
                : null,
            StatsStreamRaw = null,
        };
    }

    private static bool TryBounds(
        EngineStatsState stats,
        AggregateInput source,
        ScaBetween between,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        if (!TryCompare(stats, source, between.Column, ComparisonOperator.GreaterThanOrEqual, between.Low, colRefs, options, out var above)
            || !TryCompare(stats, source, between.Column, ComparisonOperator.LessThanOrEqual, between.High, colRefs, options, out var below))
        {
            return false;
        }

        selectivity = FilterCardinalityEstimator.CombineAnd([above, below], options);
        return true;
    }

    private static bool TryColumnPair(
        EngineStatsState stats,
        ScaComp comparison,
        ColRefTable colRefs,
        out double selectivity)
    {
        selectivity = 0.0;
        if (!IsColumnPair(stats, comparison, colRefs))
        {
            return false;
        }

        if (comparison.Left.Equals(comparison.Right))
        {
            selectivity = IsInclusive(comparison.Operator) ? 1.0 : 0.0;
            return true;
        }

        if (EngineHistogramJoinWalk.CmpCode(comparison.Operator) is not { } code)
        {
            return false;
        }

        selectivity = CardUtilSql12.ProbGuessFromCmp(code);
        return true;
    }

    private static bool IsColumnPair(EngineStatsState stats, ScaComp comparison, ColRefTable colRefs)
    {
        var left = Aggregate(stats, comparison.Left, colRefs) is not null;
        var right = Aggregate(stats, comparison.Right, colRefs) is not null;
        return (left || right)
            && (left || IsGroupingKey(stats, comparison.Left))
            && (right || IsGroupingKey(stats, comparison.Right));
    }

    private static bool IsGroupingKey(EngineStatsState stats, ScalarOp side) =>
        side is ScaColRef reference && stats.ColumnStats.ContainsKey(reference.ColRef);

    private static bool IsInclusive(ComparisonOperator op) =>
        op is ComparisonOperator.Equal or ComparisonOperator.LessThanOrEqual or ComparisonOperator.GreaterThanOrEqual;

    private static bool TryCompare(
        EngineStatsState stats,
        AggregateInput source,
        ScalarOp side,
        ComparisonOperator op,
        ScalarOp bound,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        if (bound is ScaParam)
        {
            if (op == ComparisonOperator.Equal)
            {
                return TryUnknownEquality(stats, source, side, colRefs, options, out selectivity);
            }

            if (Aggregate(stats, side, colRefs) is null || EngineHistogramJoinWalk.CmpCode(op) is not { } code)
            {
                return false;
            }

            selectivity = CardUtilSql12.ProbGuessFromCmp(code);
            return true;
        }

        if (bound is not ScaConst { IsNull: false, Value: { } value })
        {
            return false;
        }

        (int Code, object Value)[]? elements = op switch
        {
            ComparisonOperator.Equal => [(EngineHistogramIntervalFilter.Equal, value)],
            ComparisonOperator.LessThan => [(EngineHistogramIntervalFilter.LessThan, value)],
            ComparisonOperator.LessThanOrEqual => [(EngineHistogramIntervalFilter.LessThanOrEqual, value)],
            ComparisonOperator.GreaterThan => [(EngineHistogramIntervalFilter.GreaterThan, value)],
            ComparisonOperator.GreaterThanOrEqual => [(EngineHistogramIntervalFilter.GreaterThanOrEqual, value)],
            ComparisonOperator.NotEqual => [(EngineHistogramIntervalFilter.LessThan, value), (EngineHistogramIntervalFilter.GreaterThan, value)],
            _ => null,
        };
        return elements is not null && TryInterval(stats, source, side, elements, colRefs, options, out selectivity);
    }

    private static bool TryInterval(
        EngineStatsState stats,
        AggregateInput source,
        ScalarOp side,
        (int Code, object Value)[] bounds,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        if (Histogram(stats, source, side, colRefs, options) is not { } built)
        {
            return false;
        }

        var (histogram, type) = built;
        var elements = new List<IntervalElement>(bounds.Length);
        foreach (var (code, value) in bounds)
        {
            if (type.Convert(value) is not { } key)
            {
                return false;
            }

            elements.Add(new IntervalElement(key, code));
        }

        if (!EngineHistogramIntervalFilter.TryFilter(histogram, elements, false, options.EffectiveCompatibilityLevel, out var filtered)
            || filtered is null)
        {
            return false;
        }

        selectivity = histogram.TotalRows > 0.0
            ? CardinalityConstants.ClampSelectivity(filtered.TotalRows / histogram.TotalRows)
            : 0.0;
        return true;
    }

    private static bool TryUnknownEquality(
        EngineStatsState stats,
        AggregateInput source,
        ScalarOp side,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        if (Histogram(stats, source, side, colRefs, options) is not { } built)
        {
            return false;
        }

        var histogram = built.Histogram;

        if (options.EffectiveCompatibilityLevel < DensityGuessCompatibility && !options.QueryOptimizerHotfixesEnabled)
        {
            selectivity = histogram.TotalDistinctUpper > 0.0
                ? CardinalityConstants.ClampSelectivity(1.0 / histogram.TotalDistinctUpper)
                : 0.0;
            return true;
        }

        var distinct = Math.Min(
            EngineHistogramJoinWalk.Clamp(histogram.TotalDistinctUpper - histogram.NullDistinctUpper),
            histogram.TotalRows);
        selectivity = distinct > 0.0 && histogram.TotalRows > 0.0
            ? CardinalityConstants.ClampSelectivity((histogram.TotalRows - histogram.NullRows) / distinct / histogram.TotalRows)
            : 0.0;
        return true;
    }

    private static bool TryLegacy(
        EngineStatsState stats,
        AggregateInput source,
        ScalarOp predicate,
        ColRefTable colRefs,
        out double selectivity)
    {
        selectivity = 0.0;
        switch (predicate)
        {
            case ScaComp { Right: ScaConst { IsNull: false, Value: { } value } } comparison:
                return TryLegacyComparison(stats, source, comparison.Left, comparison.Operator, value, colRefs, out selectivity);
            case ScaComp { Left: ScaConst { IsNull: false, Value: { } value } } comparison:
                return TryLegacyComparison(stats, source, comparison.Right, ScalarOp.FlipComparison(comparison.Operator), value, colRefs, out selectivity);
            case ScaBetween { IsNot: false, Low: ScaConst { IsNull: false, Value: { } low }, High: ScaConst { IsNull: false, Value: { } high } } between:
                if (LegacyHistogram(stats, source, between.Column, colRefs) is not { } histogram
                    || histogram.BetweenRows(low, high, FloorScale(histogram, source)) is not { } rows)
                {
                    return false;
                }

                selectivity = LegacyShare(rows, histogram);
                return true;
            case ScaComp { Right: ScaParam, IsNullSafe: false } comparison:
                return TryLegacyUnknown(stats, source, comparison.Left, comparison.Operator, colRefs, out selectivity);
            case ScaComp { Left: ScaParam, IsNullSafe: false } comparison:
                return TryLegacyUnknown(stats, source, comparison.Right, ScalarOp.FlipComparison(comparison.Operator), colRefs, out selectivity);
            case ScaBetween { IsNot: false, Low: ScaParam, High: ScaParam } between:
                if (!TryLegacyUnknown(stats, source, between.Column, ComparisonOperator.GreaterThanOrEqual, colRefs, out var above)
                    || !TryLegacyUnknown(stats, source, between.Column, ComparisonOperator.LessThanOrEqual, colRefs, out var below))
                {
                    return false;
                }

                selectivity = CardinalityConstants.ClampSelectivity(above * below);
                return true;
            case ScaComp { Left: not (ScaConst or ScaParam or ScaSubquery), Right: not (ScaConst or ScaParam or ScaSubquery) } comparison:
                return TryLegacyColumnPair(stats, source, comparison, colRefs, out selectivity);
            default:
                return false;
        }
    }

    private static bool TryLegacyUnknown(
        EngineStatsState stats,
        AggregateInput source,
        ScalarOp side,
        ComparisonOperator op,
        ColRefTable colRefs,
        out double selectivity)
    {
        selectivity = 0.0;
        if (Aggregate(stats, side, colRefs) is null)
        {
            return false;
        }

        if (source.Groups == 0.0)
        {
            return true;
        }

        var nonNull = LegacyNonNullShare(stats, source, side, colRefs);
        if (LegacyUnknownShare(op, nonNull, source.Groups) is not { } value)
        {
            return false;
        }

        selectivity = value;
        return true;
    }

    internal static double? LegacyUnknownShare(ComparisonOperator op, double nonNull, double card)
    {
        var guess = 1.0 / Math.Pow(Math.Max(1.0, nonNull * card), 0.25);
        double? share = op switch
        {
            ComparisonOperator.Equal => guess,
            ComparisonOperator.NotEqual => 1.0 - guess,
            ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual
                or ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual => CardinalityConstants.SelectivityGreaterThan,
            _ => null,
        };
        return share is { } value ? CardinalityConstants.ClampSelectivity(value * nonNull) : null;
    }

    private static bool TryLegacyColumnPair(
        EngineStatsState stats,
        AggregateInput source,
        ScaComp comparison,
        ColRefTable colRefs,
        out double selectivity)
    {
        selectivity = 0.0;
        if (!IsColumnPair(stats, comparison, colRefs))
        {
            return false;
        }

        if (source.Groups == 0.0)
        {
            return true;
        }

        var op = comparison.Operator;
        var nonNull = comparison.IsNullSafe ? 1.0 : LegacyNonNullShare(stats, source, comparison.Left, colRefs);
        if (comparison.Left.Equals(comparison.Right))
        {
            selectivity = IsInclusive(op) ? CardinalityConstants.ClampSelectivity(nonNull) : 0.0;
            return true;
        }

        if (!comparison.IsNullSafe)
        {
            nonNull *= LegacyNonNullShare(stats, source, comparison.Right, colRefs);
        }

        var share = op switch
        {
            ComparisonOperator.Equal => CardinalityConstants.SelectivityEqual,
            ComparisonOperator.NotEqual => 1.0 - CardinalityConstants.SelectivityEqual,
            _ => CardinalityConstants.SelectivityGreaterThan,
        };
        selectivity = CardinalityConstants.ClampSelectivity(share * nonNull);
        return true;
    }

    private static double LegacyNonNullShare(
        EngineStatsState stats,
        AggregateInput source,
        ScalarOp side,
        ColRefTable colRefs)
    {
        if (side is ScaColRef key
            && stats.ColumnStats.ContainsKey(key.ColRef)
            && source.Input.ColumnStats.TryGetValue(key.ColRef, out var info))
        {
            return JoinCeCalculator.LegacySide(source.Input, info) is { Histogram.NullRows: > 0.0 } && source.Groups > 0.0
                ? Math.Max(0.0, source.Groups - 1.0) / source.Groups
                : 1.0;
        }

        return LegacyHistogram(stats, source, side, colRefs) is { TotalRows: > 0.0 } histogram
            ? (histogram.TotalRows - histogram.NullRows) / histogram.TotalRows
            : 1.0;
    }

    private static bool TryLegacyComparison(
        EngineStatsState stats,
        AggregateInput source,
        ScalarOp side,
        ComparisonOperator op,
        object value,
        ColRefTable colRefs,
        out double selectivity)
    {
        selectivity = 0.0;
        if (LegacyHistogram(stats, source, side, colRefs) is not { } histogram
            || histogram.ComparisonRowsAgainst(op, value, FloorScale(histogram, source)) is not { } rows)
        {
            return false;
        }

        selectivity = LegacyShare(rows, histogram);
        return true;
    }

    private static double LegacyShare(double rows, LegacyHistogramWalk histogram) =>
        histogram.TotalRows > 0.0 ? CardinalityConstants.ClampSelectivity(rows / histogram.TotalRows) : 0.0;

    private static LegacyHistogramWalk? LegacyHistogram(
        EngineStatsState stats,
        AggregateInput source,
        ScalarOp side,
        ColRefTable colRefs)
    {
        if (Aggregate(stats, side, colRefs) is not { } aggregate
            || AggregateKinds.Of(aggregate.AggregateName) is not { } kind)
        {
            return null;
        }

        LegacyHistogramWalk? input = null;
        var integralInput = false;
        if (aggregate.Argument is ScaColRef argument
            && source.Input.ColumnStats.TryGetValue(argument.ColRef, out var info)
            && JoinCeCalculator.LegacySide(source.Input, info) is { } loaded)
        {
            input = JoinCeCalculator.ReducedByOtherColumns(source.Input, info, loaded).Histogram;
            integralInput = ScalarTypeBinder.InferType(aggregate.Argument, colRefs)?.Category is
                SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt;
        }

        var request = new LegacyAggregateRequest(kind, aggregate.IsDistinct, source.InputRows, source.Groups, integralInput);
        return LegacyAggregateHistogram.Create(request, input);
    }

    private static double FloorScale(LegacyHistogramWalk histogram, AggregateInput source) =>
        source.Groups == 0.0 ? 0.0 : histogram.TotalRows / source.Groups;

    private static ScaAggFunc? Aggregate(EngineStatsState stats, ScalarOp side, ColRefTable colRefs)
    {
        var aggregate = side switch
        {
            ScaAggFunc direct => direct,
            ScaColRef reference when !stats.ColumnStats.ContainsKey(reference.ColRef)
                && reference.ColRef.Value >= 0 && reference.ColRef.Value < colRefs.Count
                && colRefs.Get(reference.ColRef).DefiningExpression is ScaAggFunc defined => defined,
            _ => null,
        };
        return aggregate is { Call.Window: not null } ? null : aggregate;
    }

    private static (WalkHistogram Histogram, AggregateKeyType Type)? Histogram(
        EngineStatsState stats,
        AggregateInput source,
        ScalarOp side,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        var aggregate = Aggregate(stats, side, colRefs);
        if (aggregate is null
            || AggregateKinds.Of(aggregate.AggregateName) is not { } kind
            || AggregateKeyType.From(ScalarTypeBinder.InferType(aggregate, colRefs)) is not { } type)
        {
            return null;
        }

        WalkHistogram? input = null;
        var integralArgument = true;
        if (aggregate.Argument is ScaColRef argument
            && source.Input.ColumnStats.TryGetValue(argument.ColRef, out var info)
            && (!AggregateHistogram.NeedsArgumentHistogram(kind) || AggregateKeyType.From(ScalarTypeBinder.InferType(argument, colRefs)) is not null))
        {
            input = JoinCeCalculator.JoinInputHistogram(info, source.Input, argument.ColRef, false, options.IntervalTranslationLevel);
            integralArgument = ScalarTypeBinder.InferType(aggregate.Argument, colRefs)?.Category is
                SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt;
        }

        if (input is null && AggregateHistogram.NeedsArgumentHistogram(kind))
        {
            return null;
        }

        var request = new AggregateRequest(
            kind,
            aggregate.IsDistinct,
            source.InputRows,
            source.Groups,
            type,
            !AggregateHistogram.NeedsArgumentHistogram(kind) || integralArgument,
            options.EffectiveCompatibilityLevel >= WideBoundsCompatibility);
        return AggregateHistogram.Create(request, input) is { } histogram ? (histogram, type) : null;
    }
}
