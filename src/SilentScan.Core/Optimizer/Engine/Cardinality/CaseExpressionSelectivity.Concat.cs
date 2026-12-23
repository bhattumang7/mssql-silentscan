using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static partial class CaseExpressionSelectivity
{
    private sealed record Leaves(ScalarOp Result, List<ScalarOp> Path, double Fraction);

    private static bool TryConcatenated(
        EngineStatsState stats,
        ScalarOp predicate,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        var (expression, unknownValue) = predicate switch
        {
            ScaComp { IsNullSafe: false, Operator: ComparisonOperator.Equal, Right: ScaParam } comparison => (comparison.Left, true),
            ScaComp { IsNullSafe: false, Operator: ComparisonOperator.Equal, Left: ScaParam } comparison => (comparison.Right, true),
            ScaComp { IsNullSafe: false, Right: ScaConst { IsNull: false } } comparison => (comparison.Left, false),
            ScaComp { IsNullSafe: false, Left: ScaConst { IsNull: false } } comparison => (comparison.Right, false),
            ScaInList list when list.Values.All(static value => value is ScaConst { IsNull: false }) => (list.Column, false),
            ScaLike { Escape: null, Pattern: ScaConst { Value: string } } like => (like.Column, false),
            _ => (null, false),
        };

        if (expression is null || !IsConditional(expression) || IsIsNull(expression))
        {
            return false;
        }

        var type = ComparedType(expression, colRefs);
        var sortId = type is { Category: SqlTypeCategory.Char or SqlTypeCategory.VarChar }
            ? EngineSqlSortOrder.SortKeyIdOf(type.Collation)
            : null;
        if (!unknownValue && sortId is null)
        {
            return false;
        }

        var context = new Context(stats, colRefs, options, new Predicate(static column => column, static _ => false, false));
        try
        {
            var leaves = new List<Leaves>();
            CollectLeaves(context, expression, [], 1.0, leaves);
            if (ConcatenatedHistogram(context, leaves, sortId) is not { TotalRows: > 0.0 } histogram)
            {
                return false;
            }

            var computed = unknownValue
                ? UnknownValueSelectivity(histogram)
                : OnHistogram(histogram, predicate, type!, sortId!.Value, options);
            if (computed is not { } value)
            {
                return false;
            }

            selectivity = CardinalityConstants.ClampSelectivity(value);
            return true;
        }
        catch (UnmodeledEstimateException)
        {
            return false;
        }
    }

    private static bool TryConcatenatedReplacement(
        EngineStatsState stats,
        ScalarOp predicate,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        ScalarOp expression;
        List<(ComparisonOperator Operator, object Value)> terms;
        var negated = false;
        switch (predicate)
        {
            case ScaComp { IsNullSafe: false, Right: ScaConst { IsNull: false, Value: { } value } } comparison:
                expression = comparison.Left;
                terms = [(comparison.Operator, value)];
                break;
            case ScaComp { IsNullSafe: false, Left: ScaConst { IsNull: false, Value: { } value } } comparison:
                expression = comparison.Right;
                terms = [(ScalarOp.FlipComparison(comparison.Operator), value)];
                break;
            case ScaInList list when list.Values.All(static item => item is ScaConst { IsNull: false, Value: not null }):
                expression = list.Column;
                terms = [.. list.Values.Select(static item => (ComparisonOperator.Equal, ((ScaConst)item).Value!))];
                negated = list.IsNot;
                break;
            default:
                return false;
        }

        if (expression is not ScaIntrinsic { Arguments: [ScaColRef, ScaConst { IsNull: false }] } function
            || !IsIsNull(function)
            || !terms.TrueForAll(static term => term.Value is byte or short or int or long or decimal))
        {
            return false;
        }

        if (terms is [(ComparisonOperator.NotEqual, var excluded)])
        {
            terms = [(ComparisonOperator.Equal, excluded)];
            negated = true;
        }

        var elements = new List<IntervalElement>();
        foreach (var (operation, value) in terms)
        {
            int? code = operation switch
            {
                ComparisonOperator.Equal => EngineHistogramIntervalFilter.Equal,
                ComparisonOperator.LessThan => EngineHistogramIntervalFilter.LessThan,
                ComparisonOperator.LessThanOrEqual => EngineHistogramIntervalFilter.LessThanOrEqual,
                ComparisonOperator.GreaterThan => EngineHistogramIntervalFilter.GreaterThan,
                ComparisonOperator.GreaterThanOrEqual => EngineHistogramIntervalFilter.GreaterThanOrEqual,
                _ => null,
            };
            if (code is not { } known)
            {
                return false;
            }

            elements.Add(new IntervalElement(value, known));
        }

        var context = new Context(stats, colRefs, options, new Predicate(static column => column, static _ => false, false));
        try
        {
            var leaves = new List<Leaves>();
            CollectLeaves(context, expression, [], 1.0, leaves);
            if (ConcatenatedHistogram(context, leaves, null) is not { TotalRows: > 0.0 } histogram)
            {
                return false;
            }

            var matched = FilteredShare(histogram, elements, options);
            var nonNull = (histogram.TotalRows - histogram.NullRows) / histogram.TotalRows;
            selectivity = CardinalityConstants.ClampSelectivity(negated ? nonNull - matched : matched);
            return true;
        }
        catch (UnmodeledEstimateException)
        {
            return false;
        }
    }

    private static void CollectLeaves(Context context, ScalarOp expression, List<ScalarOp> path, double scale, List<Leaves> leaves)
    {
        var reached = new List<ScalarOp>(path);
        foreach (var (fraction, when, result) in Arms(context, AsConditional(context, expression)))
        {
            List<ScalarOp> here = when is null ? [.. reached] : [.. reached, when];
            var share = scale * fraction;
            if (share > CardEpsilon)
            {
                if (IsConditional(result))
                {
                    CollectLeaves(context, result, here, share, leaves);
                }
                else
                {
                    leaves.Add(new Leaves(result, here, share));
                }
            }

            if (when is not null)
            {
                reached.Add(Negate(when));
            }
        }
    }

    private static WalkHistogram? ConcatenatedHistogram(Context context, List<Leaves> leaves, int? sortId)
    {
        var columns = new Dictionary<ColRefId, WalkHistogram>();
        foreach (var leaf in leaves)
        {
            if (leaf.Result is ScaColRef column && !columns.ContainsKey(column.ColRef))
            {
                var columnType = context.ColRefs.All[column.ColRef.Value].Type;
                if (!context.Stats.ColumnStats.TryGetValue(column.ColRef, out var info)
                    || info.LeadingStats is not { } statistics
                    || (sortId is not null && (columnType is null || EngineSqlSortOrder.SortKeyIdOf(columnType.Collation) != sortId))
                    || WalkHistogram.Build(statistics, columnType) is not { } built)
                {
                    return null;
                }

                columns[column.ColRef] = built;
            }
        }

        if (columns.Count == 0)
        {
            return null;
        }

        var shape = columns.Values.First();
        var inputs = new List<ConcatInput>();
        foreach (var leaf in leaves)
        {
            var histogram = leaf.Result switch
            {
                ScaColRef column => ColumnLeaf(columns[column.ColRef], column.ColRef, leaf),
                ScaConst constant => ConstantLeaf(constant, leaf.Fraction * shape.TotalRows, shape, sortId),
                _ => null,
            };
            if (histogram is null)
            {
                return null;
            }

            inputs.Add(new ConcatInput(histogram, 1.0));
        }

        return EngineHistogramConcat.Concat(inputs, 1.0, context.Options.EffectiveCompatibilityLevel);
    }

    private static WalkHistogram? ColumnLeaf(WalkHistogram full, ColRefId column, Leaves leaf)
    {
        var own = leaf.Path.Where(condition => condition.UsedColRefs().ToList().Contains(column)).ToList();
        if (own.Exists(static condition => condition is not ScaIsNull { IsNotNull: true, Child: ScaColRef }))
        {
            return null;
        }

        var source = own.Count == 0 ? full : full.WithoutNulls();
        if (source.TotalRows <= 0.0)
        {
            return null;
        }

        var probability = leaf.Fraction * full.TotalRows / source.TotalRows;
        return probability >= 1.0 ? source : source.Munged(probability);
    }

    private static WalkHistogram? ConstantLeaf(ScaConst constant, double rows, WalkHistogram shape, int? sortId)
    {
        if (constant.IsNull || constant.Value is null)
        {
            return new WalkHistogram(shape.MinKey, 0.0, 0.0, 0.0, [], rows, 1.0, 1.0, shape.Kind, shape.Discrete);
        }

        object? key = constant.Value switch
        {
            string text when sortId is { } id => new SqlSortString(text, id),
            byte or short or int or long or decimal when sortId is null && shape.Kind == WalkKeyKind.Numeric => constant.Value,
            _ => null,
        };
        return key is null
            ? null
            : new WalkHistogram(new WalkKey(key, 0), rows, 1.0, 1.0, [], 0.0, 0.0, 0.0, shape.Kind, shape.Discrete);
    }

    private static double? UnknownValueSelectivity(WalkHistogram histogram)
    {
        var distinct = histogram.TotalDistinct - histogram.NullDistinct;
        return distinct > 0.0 ? (histogram.TotalRows - histogram.NullRows) / distinct / histogram.TotalRows : null;
    }

    private static double? OnHistogram(
        WalkHistogram histogram,
        ScalarOp predicate,
        SqlType type,
        int sortId,
        CardinalityModelOptions options)
    {
        var nonNull = (histogram.TotalRows - histogram.NullRows) / histogram.TotalRows;
        switch (predicate)
        {
            case ScaComp comparison:
            {
                var (constant, operation) = comparison.Right is ScaConst right
                    ? (right, comparison.Operator)
                    : ((ScaConst)comparison.Left, ScalarOp.FlipComparison(comparison.Operator));
                if (constant.Value is not string text)
                {
                    return null;
                }

                if (operation == ComparisonOperator.NotEqual)
                {
                    return nonNull - Filtered(histogram, [(text, EngineHistogramIntervalFilter.Equal)], type, sortId, options);
                }

                int? code = operation switch
                {
                    ComparisonOperator.Equal => EngineHistogramIntervalFilter.Equal,
                    ComparisonOperator.LessThan => EngineHistogramIntervalFilter.LessThan,
                    ComparisonOperator.LessThanOrEqual => EngineHistogramIntervalFilter.LessThanOrEqual,
                    ComparisonOperator.GreaterThan => EngineHistogramIntervalFilter.GreaterThan,
                    ComparisonOperator.GreaterThanOrEqual => EngineHistogramIntervalFilter.GreaterThanOrEqual,
                    _ => null,
                };
                return code is { } known ? Filtered(histogram, [(text, known)], type, sortId, options) : null;
            }

            case ScaInList list:
            {
                var elements = new List<(string Text, int Code)>();
                foreach (var value in list.Values)
                {
                    if (value is not ScaConst { Value: string text })
                    {
                        return null;
                    }

                    elements.Add((text, EngineHistogramIntervalFilter.Equal));
                }

                var matched = Filtered(histogram, elements, type, sortId, options);
                return list.IsNot ? nonNull - matched : matched;
            }

            case ScaLike { Pattern: ScaConst { Value: string pattern } } like:
            {
                var matched = LikeOnHistogram(histogram, pattern, type, sortId, options);
                return matched is { } share ? LikeEstimation.Negate(share, like.IsNot, 1.0 - nonNull) : null;
            }

            default:
                return null;
        }
    }

    private static double? LikeOnHistogram(
        WalkHistogram histogram,
        string pattern,
        SqlType type,
        int sortId,
        CardinalityModelOptions options)
    {
        var wildcard = pattern.AsSpan().IndexOfAny('%', '_', '[');
        if (wildcard < 0)
        {
            return Filtered(histogram, [(pattern, EngineHistogramIntervalFilter.Equal)], type, sortId, options);
        }

        if (pattern.All(static character => character == '%'))
        {
            return (histogram.TotalRows - histogram.NullRows) / histogram.TotalRows;
        }

        if (wildcard == 0)
        {
            return CardinalityConstants.SelectivityLike;
        }

        if (!LikeRangeBounds.TryCompute(pattern, null, sortId, out var bounds) || (bounds.Low is null && bounds.High is null))
        {
            return null;
        }

        var elements = new List<IntervalElement>();
        if (bounds.Low is { } low)
        {
            elements.Add(new IntervalElement(SqlSortString.FromBytes(low, sortId), EngineHistogramIntervalFilter.GreaterThanOrEqual));
        }

        if (bounds.High is { } high)
        {
            elements.Add(new IntervalElement(SqlSortString.FromBytes(high, sortId), EngineHistogramIntervalFilter.LessThan));
        }

        var interval = FilteredShare(histogram, elements, options);
        return wildcard == pattern.Length - 1 && pattern[wildcard] == '%'
            ? interval
            : interval * CardinalityConstants.SelectivityLike;
    }

    private static double Filtered(
        WalkHistogram histogram,
        List<(string Text, int Code)> elements,
        SqlType type,
        int sortId,
        CardinalityModelOptions options)
    {
        if (elements.Exists(element => type is { Length: { } length, IsMax: false } && element.Text.Length > length))
        {
            throw new UnmodeledEstimateException("A literal longer than the CASE result is not modelled on the concatenated histogram.");
        }

        return FilteredShare(
            histogram,
            [.. elements.Select(element => new IntervalElement(new SqlSortString(element.Text, sortId), element.Code))],
            options);
    }

    private static double FilteredShare(WalkHistogram histogram, List<IntervalElement> elements, CardinalityModelOptions options) =>
        EngineHistogramIntervalFilter.TryFilter(histogram, elements, false, options.IntervalTranslationLevel, out var filtered) && filtered is not null
            ? EngineHistogramJoinWalk.Clamp((filtered.TotalRows - filtered.NullRows) / histogram.TotalRows)
            : throw new UnmodeledEstimateException("A predicate over a CASE expression could not be applied to the concatenated histogram.");
}
