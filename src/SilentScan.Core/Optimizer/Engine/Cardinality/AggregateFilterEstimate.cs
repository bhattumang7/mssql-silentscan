using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed record AggregateInput(double InputRows, double Groups, EngineStatsState Input);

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
            _ => false,
        };
    }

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
            return op == ComparisonOperator.Equal && TryUnknownEquality(stats, source, side, colRefs, options, out selectivity);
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
                    || histogram.BetweenRows(low, high) is not { } rows)
                {
                    return false;
                }

                selectivity = LegacyShare(rows, histogram);
                return true;
            default:
                return false;
        }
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
            || histogram.ComparisonRowsAgainst(op, value) is not { } rows)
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
        var histogram = LegacyAggregateHistogram.Create(request, input);
        return histogram is null || source.Groups <= 0.0 ? histogram : histogram.AveragesScaled(histogram.TotalRows / source.Groups);
    }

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
            || !AggregateHistogram.IsSupportedKind(kind)
            || AggregateKeyType.From(ScalarTypeBinder.InferType(aggregate, colRefs)) is not { } type)
        {
            return null;
        }

        WalkHistogram? input = null;
        var integralArgument = true;
        if (aggregate.Argument is ScaColRef argument
            && source.Input.ColumnStats.TryGetValue(argument.ColRef, out var info))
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
