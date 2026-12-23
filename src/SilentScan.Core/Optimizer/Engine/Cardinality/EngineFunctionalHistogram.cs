using System.Globalization;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static class EngineFunctionalHistogram
{
    private readonly record struct Monotone(ColRefId Column, bool Increasing, bool Injective);

    private readonly record struct Argument(ScalarOp Expression, SqlType ColumnType, Monotone Shape);

    public static bool TrySelectivity(
        EngineStatsState stats,
        ScalarOp expression,
        IReadOnlyList<(ComparisonOperator Operator, object? Value)> bounds,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        if (BoundedModulus(expression) is { } modulus)
        {
            return options.Estimator == CardinalityEstimator.New
                && ScalarTypeBinder.InferType(expression, colRefs) is { } moduloType
                && IsInteger(moduloType)
                && TryFilterSelectivity(BoundedHistogram(modulus), bounds, moduloType, options, out selectivity);
        }

        if (expression is not ScaArithmetic
            || (options.Estimator == CardinalityEstimator.Legacy && MultipliesByZero(expression))
            || DescribeMonotone(expression, colRefs) is not { } shape
            || !stats.ColumnStats.TryGetValue(shape.Column, out var info)
            || info.LeadingStats is not { } statistics
            || colRefs.All[shape.Column.Value].Type is not { } columnType
            || ScalarTypeBinder.InferType(expression, colRefs) is not { } resultType
            || !IsSupportedResult(resultType)
            || (!shape.Increasing && IsInteger(resultType) && StretchesKeys(expression) && bounds.Any(static bound => bound.Operator != ComparisonOperator.Equal))
            || WalkHistogram.Build(statistics, columnType) is not { } source)
        {
            return false;
        }

        return Build(source, new Argument(expression, columnType, shape), resultType, colRefs) is { } mapped
            && TryFilterSelectivity(mapped, bounds, resultType, options, out selectivity);
    }

    private static bool MultipliesByZero(ScalarOp expression) =>
        expression is ScaArithmetic arithmetic
        && ((arithmetic.Operator == "Multiply" && (IsZero(arithmetic.Left) || IsZero(arithmetic.Right)))
            || MultipliesByZero(arithmetic.Left)
            || MultipliesByZero(arithmetic.Right));

    private static bool StretchesKeys(ScalarOp expression) =>
        expression is ScaArithmetic arithmetic
        && ((arithmetic.Operator == "Multiply" && (IsStretch(arithmetic.Left) || IsStretch(arithmetic.Right)))
            || StretchesKeys(arithmetic.Left)
            || StretchesKeys(arithmetic.Right));

    private static bool IsStretch(ScalarOp expression) =>
        expression is ScaConst { IsNull: false } constant && ToNumber(constant.Value) is > 1m or < -1m;

    private static bool IsZero(ScalarOp expression) =>
        expression is ScaConst { IsNull: false } constant && ToNumber(constant.Value) == 0m;

    private static int? BoundedModulus(ScalarOp expression) =>
        expression is ScaArithmetic { Operator: "Modulo", Right: ScaConst { IsNull: false } divisor }
        && ToNumber(divisor.Value) is > 0 and { } number
            ? (int)Math.Min(number, int.MaxValue)
            : null;

    private static WalkHistogram BoundedHistogram(int count)
    {
        var steps = new List<WalkStep>(2);
        if (count > 2)
        {
            var between = (double)count - 2.0;
            steps.Add(new WalkStep(new WalkKey((long)count - 2, 0), between, between, between));
        }

        if (count > 1)
        {
            steps.Add(new WalkStep(new WalkKey((long)count - 1, 0), 1.0, 1.0, 1.0));
        }

        return new WalkHistogram(new WalkKey(0L, 0), 1.0, 1.0, 1.0, [.. steps], 0.0, 0.0, 0.0, WalkKeyKind.Numeric, true);
    }

    private static bool TryFilterSelectivity(
        WalkHistogram mapped,
        IReadOnlyList<(ComparisonOperator Operator, object? Value)> bounds,
        SqlType resultType,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        var elements = new List<IntervalElement>(bounds.Count);
        foreach (var (op, value) in bounds)
        {
            var code = op switch
            {
                ComparisonOperator.Equal => EngineHistogramIntervalFilter.Equal,
                ComparisonOperator.LessThan => EngineHistogramIntervalFilter.LessThan,
                ComparisonOperator.LessThanOrEqual => EngineHistogramIntervalFilter.LessThanOrEqual,
                ComparisonOperator.GreaterThan => EngineHistogramIntervalFilter.GreaterThan,
                ComparisonOperator.GreaterThanOrEqual => EngineHistogramIntervalFilter.GreaterThanOrEqual,
                _ => -1,
            };
            if (code < 0 || ToKey(value, resultType) is not { } key)
            {
                return false;
            }

            elements.Add(new IntervalElement(key.Value, code));
        }

        if (mapped.TotalRows <= 0.0
            || !EngineHistogramIntervalFilter.TryFilter(mapped, elements, false, options.IntervalTranslationLevel, out var filtered)
            || filtered is null)
        {
            return false;
        }

        selectivity = CardinalityConstants.ClampSelectivity(EngineHistogramJoinWalk.Clamp(filtered.TotalRows / mapped.TotalRows));
        return true;
    }

    private static Monotone? DescribeMonotone(ScalarOp expression, ColRefTable colRefs)
    {
        if (expression is ScaColRef column)
        {
            return new Monotone(column.ColRef, true, true);
        }

        if (expression is not ScaArithmetic arithmetic)
        {
            return null;
        }

        var variableIsLeft = arithmetic.Right is ScaConst;
        var (variable, constant) = variableIsLeft ? (arithmetic.Left, arithmetic.Right) : (arithmetic.Right, arithmetic.Left);
        if (constant is not ScaConst { IsNull: false } literal
            || ToNumber(literal.Value) is not { } number
            || DescribeMonotone(variable, colRefs) is not { } inner
            || ScalarTypeBinder.InferType(arithmetic, colRefs) is not { } resultType
            || FMonotone(arithmetic.Operator, variableIsLeft, Math.Sign(number), IsInteger(resultType)) is not { } outer)
        {
            return null;
        }

        return new Monotone(inner.Column, inner.Increasing == outer.Increasing, inner.Injective && outer.Injective);
    }

    private static (bool Increasing, bool Injective)? FMonotone(string operation, bool variableIsLeft, int constantSign, bool integerResult) =>
        operation switch
        {
            "Add" => (true, true),
            "Subtract" => (variableIsLeft, true),
            "Multiply" => (constantSign >= 0, constantSign != 0),
            "Divide" when variableIsLeft && constantSign != 0 && !integerResult => (constantSign > 0, true),
            _ => null,
        };

    private static WalkHistogram? Build(WalkHistogram source, Argument argument, SqlType resultType, ColRefTable colRefs)
    {
        var builder = new Builder(source, argument, resultType, colRefs);
        var built = argument.Shape.Increasing ? FromIncreasingFunction(builder) : FromDecreasingFunction(builder);
        return built && builder.Enqueue(null, 0.0, 0.0, 0.0) ? builder.Histogram() : null;
    }

    private static bool FromIncreasingFunction(Builder builder)
    {
        var source = builder.Source;
        if (builder.Apply(source.MinKey) is not { } minimum
            || !builder.Enqueue(minimum, source.MinDistinct, source.MinDistinctUpper, source.MinDensity * source.MinDistinct))
        {
            return false;
        }

        foreach (var step in source.Steps)
        {
            if (builder.Apply(step.Key) is not { } key || !builder.Enqueue(key, step.Distinct, step.DistinctUpper, step.Rows))
            {
                return false;
            }
        }

        return true;
    }

    private static bool FromDecreasingFunction(Builder builder)
    {
        var source = builder.Source;
        var last = source.Steps.Length - 1;
        for (var i = last; i >= 0; i--)
        {
            var step = source.Steps[i];
            var (distinct, upper, rows) = (step.Distinct, step.DistinctUpper, step.Rows);
            if (i == last)
            {
                var pointDistinct = Math.Min(distinct, 1.0);
                var pointUpper = Math.Min(upper, 1.0);
                var portion = EngineHistogramJoinWalk.Clamp(pointDistinct * (distinct > 0.0 ? rows / distinct : 0.0));
                if (builder.Apply(step.Key) is not { } point || !builder.Enqueue(point, pointDistinct, pointUpper, portion))
                {
                    return false;
                }

                distinct -= pointDistinct;
                upper -= pointUpper;
                rows = Math.Max(0.0, rows - portion);
            }

            if (builder.Successor(source.Boundary(i)) is not { } successor
                || builder.Apply(successor) is not { } key
                || !builder.Enqueue(key, distinct, upper, rows))
            {
                return false;
            }
        }

        return builder.Apply(source.MinKey) is { } minimum
            && builder.Enqueue(minimum, source.MinDistinct, source.MinDistinctUpper, source.MinDensity * source.MinDistinct);
    }

    private static bool IsInteger(SqlType type) =>
        type.Category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt;

    private static bool IsSupportedResult(SqlType type) =>
        IsInteger(type) || (type.Category == SqlTypeCategory.Decimal && type.Scale is > 0);

    private static decimal? ToNumber(object? value) =>
        value is byte or short or int or long or decimal ? Convert.ToDecimal(value, CultureInfo.InvariantCulture) : null;

    private static WalkKey? ToKey(object? value, SqlType type)
    {
        if (ToNumber(value) is not { } number)
        {
            return null;
        }

        if (!IsInteger(type))
        {
            return new WalkKey(number, 0);
        }

        if (number != decimal.Truncate(number) || number is < long.MinValue or > long.MaxValue)
        {
            return null;
        }

        return new WalkKey((long)number, 0);
    }

    private static decimal? Evaluate(ScalarOp expression, decimal columnValue, ColRefTable colRefs)
    {
        if (expression is ScaColRef)
        {
            return columnValue;
        }

        if (expression is ScaConst constant)
        {
            return ToNumber(constant.Value);
        }

        if (expression is not ScaArithmetic arithmetic
            || Evaluate(arithmetic.Left, columnValue, colRefs) is not { } left
            || Evaluate(arithmetic.Right, columnValue, colRefs) is not { } right
            || ScalarTypeBinder.InferType(arithmetic, colRefs) is not { } type
            || !IsSupportedResult(type))
        {
            return null;
        }

        try
        {
            var raw = arithmetic.Operator switch
            {
                "Add" => left + right,
                "Subtract" => left - right,
                "Multiply" => left * right,
                _ => left / right,
            };
            return Fit(raw, type);
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    private static decimal? Fit(decimal value, SqlType type)
    {
        switch (type.Category)
        {
            case SqlTypeCategory.TinyInt:
                return Within(decimal.Truncate(value), byte.MinValue, byte.MaxValue);
            case SqlTypeCategory.SmallInt:
                return Within(decimal.Truncate(value), short.MinValue, short.MaxValue);
            case SqlTypeCategory.Int:
                return Within(decimal.Truncate(value), int.MinValue, int.MaxValue);
            case SqlTypeCategory.BigInt:
                return Within(decimal.Truncate(value), long.MinValue, long.MaxValue);
            default:
                return Math.Round(value, Math.Min(type.Scale ?? 0, 28), MidpointRounding.AwayFromZero);
        }
    }

    private static decimal? Within(decimal value, decimal minimum, decimal maximum) =>
        value >= minimum && value <= maximum ? value : null;

    private sealed class Builder(WalkHistogram source, Argument argument, SqlType resultType, ColRefTable colRefs)
    {
        private readonly List<WalkStep> _steps = [];
        private readonly SqlType _resultType = resultType;
        private (WalkKey Key, double Density, double Distinct, double Upper)? _minimum;
        private WalkKey? _pending;
        private double _distinct;
        private double _upper;
        private double _rows;

        public WalkHistogram Source { get; } = source;

        private bool IntegerResult => IsInteger(_resultType);

        public WalkKey? Apply(WalkKey key)
        {
            if (ToNumber(key.Value) is not { } number
                || Evaluate(argument.Expression, number, colRefs) is not { } result
                || ToKey(result, _resultType) is not { } mapped)
            {
                return null;
            }

            var epsilon = 0;
            if (argument.Shape.Injective)
            {
                epsilon = argument.Shape.Increasing ? key.Epsilon : -key.Epsilon;
            }

            return mapped with { Epsilon = epsilon };
        }

        public WalkKey? Successor(WalkKey key) =>
            Neighbor(key, 1, IsInteger(argument.ColumnType) || argument.ColumnType is { Category: SqlTypeCategory.Decimal, Scale: null or 0 });

        public bool Enqueue(WalkKey? next, double distinct, double upper, double rows)
        {
            if (next is { } incoming && _pending is { } current)
            {
                var compared = current.CompareTo(incoming);
                if (compared > 0)
                {
                    return false;
                }

                if (compared == 0)
                {
                    return Merge(current, distinct, upper, rows);
                }
            }

            var previous = _pending;
            var (oldDistinct, oldUpper, oldRows) = (_distinct, _upper, _rows);
            var width = upper;
            if (IntegerResult && next is { } newKey && previous is { } oldKey
                && ToNumber(newKey.Value) is { } newNumber && ToNumber(oldKey.Value) is { } oldNumber)
            {
                width = (double)(newNumber - oldNumber);
            }

            _pending = next;
            _distinct = Math.Min(distinct, width);
            _upper = Math.Min(upper, width);
            _rows = rows;
            if (previous is { } flushed)
            {
                Emit(flushed, oldRows, oldDistinct, oldUpper);
            }

            return true;
        }

        private bool Merge(WalkKey current, double distinct, double upper, double rows)
        {
            var pointUpper = Math.Min(_upper, 1.0);
            var pointDistinct = _upper > 1.0 ? EngineHistogramJoinWalk.Clamp(_distinct / _upper) : Math.Min(_distinct, 1.0);
            var pointRows = EngineHistogramJoinWalk.Clamp((_distinct > 0.0 ? _rows / _distinct : 0.0) * pointDistinct);
            (WalkKey Key, double Rows, double Distinct, double Upper)? below = null;
            if (_upper > pointUpper)
            {
                if (Neighbor(current, -1, IntegerResult) is not { } predecessor)
                {
                    return false;
                }

                var last = _steps.Count > 0 ? _steps[^1].Key : _minimum?.Key;
                if (last is null || last.Value.CompareTo(predecessor) < 0)
                {
                    below = (predecessor, _rows - pointRows, _distinct - pointDistinct, _upper - pointUpper);
                }
                else
                {
                    pointDistinct = Math.Min(_distinct, 1.0);
                    pointRows = _rows;
                }
            }

            _upper = CardUtilSql12.ProbOr(Math.Min(upper, 1.0), pointUpper);
            _distinct = CardUtilSql12.ProbOr(Math.Min(distinct, 1.0), pointDistinct);
            _rows = pointRows + rows;
            if (below is { } emitted)
            {
                Emit(emitted.Key, emitted.Rows, emitted.Distinct, emitted.Upper);
            }

            return true;
        }

        private static WalkKey? Neighbor(WalkKey key, int direction, bool discrete)
        {
            if (!discrete)
            {
                return new WalkKey(key.Value, key.Epsilon + direction);
            }

            if (ToNumber(key.Value) is not { } number)
            {
                return null;
            }

            var moved = number + direction;
            return key.Value is decimal
                ? new WalkKey(moved, 0)
                : new WalkKey((long)moved, 0);
        }

        private void Emit(WalkKey key, double rows, double distinct, double upper)
        {
            if (_minimum is null)
            {
                _minimum = (key, distinct > 0.0 ? EngineHistogramJoinWalk.Clamp(rows / distinct) : 1.0, distinct, upper);
                return;
            }

            _steps.Add(new WalkStep(key, rows, distinct, upper > 0.0 ? upper : distinct));
        }

        public WalkHistogram? Histogram() =>
            _minimum is { } minimum
                ? new WalkHistogram(
                    minimum.Key,
                    minimum.Density,
                    minimum.Distinct,
                    minimum.Upper,
                    [.. _steps],
                    Source.NullDensity,
                    Source.NullDistinct,
                    Source.NullDistinctUpper,
                    WalkKeyKind.Numeric,
                    IntegerResult)
                : null;
    }
}
