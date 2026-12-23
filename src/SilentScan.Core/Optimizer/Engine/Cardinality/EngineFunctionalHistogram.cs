using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static partial class EngineFunctionalHistogram
{
    private readonly record struct Monotone(ColRefId Column, bool Increasing, bool Injective, bool Discrete);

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
                && TryFilterSelectivity(BoundedHistogram(0, modulus), bounds, moduloType, options, out selectivity);
        }

        if (options.Estimator == CardinalityEstimator.Legacy
            && expression is ScaIntrinsic intrinsic
            && TryLegacyFunctionSelectivity(stats, intrinsic, bounds, colRefs, options, out selectivity))
        {
            return true;
        }

        if (expression is not (ScaArithmetic or ScaIntrinsic)
            || (options.Estimator == CardinalityEstimator.Legacy
                && (MultipliesByZero(expression) || !LegacyMaps(expression) || DividesIntegers(expression, colRefs)))
            || DescribeMonotone(expression, colRefs) is not { } shape
            || !stats.ColumnStats.TryGetValue(shape.Column, out var info)
            || info.LeadingStats is not { } statistics
            || colRefs.All[shape.Column.Value].Type is not { } columnType
            || ScalarTypeBinder.InferType(expression, colRefs) is not { } resultType
            || (expression is ScaArithmetic && !IsSupportedArithmeticResult(resultType))
            || (IsText(columnType) && ModelledSortId(columnType) is null))
        {
            return false;
        }

        if (IsText(resultType) && IsText(columnType))
        {
            resultType = resultType with { Collation = columnType.Collation };
        }

        var excluding = bounds is [(ComparisonOperator.NotEqual, _)];
        var applied = excluding ? [(ComparisonOperator.Equal, bounds[0].Value)] : bounds;
        try
        {
            if (WalkHistogram.Build(statistics, columnType) is not { } source)
            {
                return false;
            }

            var argument = new Argument(expression, columnType, shape);
            if (options.Estimator != CardinalityEstimator.New
                || IsText(columnType)
                || source.Kind != WalkKeyKind.Numeric
                || !TrySourceSelectivity(stats, new ColumnHistogram(source, columnType, statistics), new ComparisonLeaf(expression, bounds), colRefs, options, out selectivity))
            {
                if ((!shape.Increasing && IsInteger(resultType) && StretchesKeys(expression) && bounds.Any(static bound => bound.Operator != ComparisonOperator.Equal))
                    || Build(source, argument, resultType, colRefs) is not { } mapped
                    || !TryFilterSelectivity(mapped, applied, resultType, options, out selectivity))
                {
                    return false;
                }

                if (excluding)
                {
                    selectivity = CardinalityConstants.ClampSelectivity(((mapped.TotalRows - mapped.NullRows) / mapped.TotalRows) - selectivity);
                }
            }

            return true;
        }
        catch (UnmodeledEstimateException) when (expression is ScaIntrinsic)
        {
            selectivity = 0.0;
            return false;
        }
    }

    private static bool TryLegacyFunctionSelectivity(
        EngineStatsState stats,
        ScaIntrinsic function,
        IReadOnlyList<(ComparisonOperator Operator, object? Value)> bounds,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        if (LegacyFunctionHistogram.MappedColumn(function, colRefs) is not { } column
            || !stats.ColumnStats.TryGetValue(column, out var info)
            || info.LeadingStats is not { } statistics
            || colRefs.All[column.Value].Type is not { } columnType
            || ScalarTypeBinder.InferType(function, colRefs) is not { } resultType
            || (IsText(columnType) && ModelledSortId(columnType) is null))
        {
            return false;
        }

        if (IsText(resultType) && IsText(columnType))
        {
            resultType = resultType with { Collation = columnType.Collation };
        }

        var excluding = bounds is [(ComparisonOperator.NotEqual, _)];
        var applied = excluding ? [(ComparisonOperator.Equal, bounds[0].Value)] : bounds;
        try
        {
            if (LegacyFunctionHistogram.Apply(statistics, function, resultType, stats.BaseRowCount, colRefs) is not { } transformed
                || WalkHistogram.Build(transformed, resultType) is not { } mapped
                || !TryFilterSelectivity(mapped, applied, resultType, options, out selectivity))
            {
                return false;
            }

            if (excluding)
            {
                selectivity = CardinalityConstants.ClampSelectivity(((mapped.TotalRows - mapped.NullRows) / mapped.TotalRows) - selectivity);
            }

            return true;
        }
        catch (UnmodeledEstimateException)
        {
            selectivity = 0.0;
            return false;
        }
    }

    public static ColRefId? LegacyDroppedHistogramColumn(ScalarOp expression, ColRefTable colRefs) =>
        LegacyArithmeticHistogram(expression, colRefs) is { Dropped: true } found ? found.Column : null;

    private static (ColRefId Column, bool Dropped)? LegacyArithmeticHistogram(ScalarOp expression, ColRefTable colRefs)
    {
        if (expression is ScaColRef column)
        {
            return (column.ColRef, false);
        }

        if (expression is not ScaArithmetic { Operator: "Add" or "Subtract" or "Multiply" or "Divide" } arithmetic)
        {
            return null;
        }

        var constantIsLeft = arithmetic.Left.UsedColRefs().IsEmpty;
        var constantIsRight = arithmetic.Right.UsedColRefs().IsEmpty;
        if (constantIsLeft == constantIsRight)
        {
            return null;
        }

        var (variable, constant) = constantIsRight ? (arithmetic.Left, arithmetic.Right) : (arithmetic.Right, arithmetic.Left);
        if (LegacyArithmeticHistogram(variable, colRefs) is not { } inner)
        {
            return null;
        }

        var negates = arithmetic.IsUnary;
        var refused = !negates
            && (RefusesArithmeticConstant(constant, colRefs) || (constantIsLeft && arithmetic.Operator == "Divide"));
        return (inner.Column, inner.Dropped || refused);
    }

    private static bool RefusesArithmeticConstant(ScalarOp constant, ColRefTable colRefs) =>
        ScalarTypeBinder.InferType(constant, colRefs)?.Category is SqlTypeCategory.Binary or SqlTypeCategory.VarBinary
            or SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar
            or SqlTypeCategory.UniqueIdentifier or SqlTypeCategory.Timestamp or SqlTypeCategory.Image
            or SqlTypeCategory.Text or SqlTypeCategory.NText or SqlTypeCategory.SqlVariant;

    private static bool LegacyMaps(ScalarOp expression) => expression switch
    {
        ScaArithmetic arithmetic => LegacyMaps(arithmetic.Left) && LegacyMaps(arithmetic.Right),
        ScaIntrinsic function => function.FunctionName.ToUpperInvariant() is "YEAR" or "DATEPART" or "LEFT" or "SUBSTRING"
            && function.Arguments.All(static argument => argument is ScaColRef || argument.UsedColRefs().IsEmpty),
        _ => true,
    };

    public static bool IsMonotone(ScalarOp expression, ColRefTable colRefs) => DescribeMonotone(expression, colRefs) is not null;

    private static bool MultipliesByZero(ScalarOp expression) =>
        expression is ScaArithmetic arithmetic
        && ((arithmetic.Operator == "Multiply" && (IsZero(arithmetic.Left) || IsZero(arithmetic.Right)))
            || MultipliesByZero(arithmetic.Left)
            || MultipliesByZero(arithmetic.Right));

    private static bool DividesIntegers(ScalarOp expression, ColRefTable colRefs) =>
        expression is ScaArithmetic arithmetic
        && ((arithmetic.Operator == "Divide" && ScalarTypeBinder.InferType(arithmetic, colRefs) is { } type && IsInteger(type))
            || DividesIntegers(arithmetic.Left, colRefs)
            || DividesIntegers(arithmetic.Right, colRefs));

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

    public static bool TryRangeSelectivity(
        long low,
        long high,
        IReadOnlyList<(ComparisonOperator Operator, object? Value)> bounds,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        return TryFilterSelectivity(BoundedHistogram(low, high - low + 1), bounds, new SqlType(SqlTypeCategory.Int), options, out selectivity);
    }

    private static WalkHistogram BoundedHistogram(long low, long count)
    {
        var steps = new List<WalkStep>(2);
        if (count > 2)
        {
            var between = count - 2.0;
            steps.Add(new WalkStep(new WalkKey(low + count - 2, 0), between, between, between));
        }

        if (count > 1)
        {
            steps.Add(new WalkStep(new WalkKey(low + count - 1, 0), 1.0, 1.0, 1.0));
        }

        return new WalkHistogram(new WalkKey(low, 0), 1.0, 1.0, 1.0, [.. steps], 0.0, 0.0, 0.0, WalkKeyKind.Numeric, true);
    }

    private static List<IntervalElement>? Elements(IReadOnlyList<(ComparisonOperator Operator, object? Value)> bounds, SqlType resultType, bool converts = false)
    {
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
                ComparisonOperator.NotEqual when bounds.Count == 1 => EngineHistogramIntervalFilter.NotEqual,
                _ => -1,
            };
            var compared = value;
            if (converts && code >= 0 && value is not null && Converted(value, code, resultType) is { } converted)
            {
                (compared, code) = converted;
            }

            if (code < 0 || ToKey(compared, resultType) is not { } key)
            {
                return null;
            }

            elements.Add(new IntervalElement(key.Value, code));
        }

        return elements;
    }

    private static WalkKey? Mapped(WalkKey key, Argument argument, SqlType resultType, ColRefTable colRefs)
    {
        if (IntrinsicEvaluator.Evaluate(argument.Expression, key.Value, colRefs) is not { } result
            || ToKey(result, resultType) is not { } mapped)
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

    private static bool TryFilterSelectivity(
        WalkHistogram mapped,
        IReadOnlyList<(ComparisonOperator Operator, object? Value)> bounds,
        SqlType resultType,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        if (Elements(bounds, resultType) is not { } elements
            || mapped.TotalRows <= 0.0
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
            return new Monotone(column.ColRef, true, true, false);
        }

        if (expression is ScaIntrinsic function)
        {
            if (IntrinsicStatsInfo.Monotone(function, colRefs) is not { } shape || DescribeMonotone(shape.Variable, colRefs) is not { } argument)
            {
                return null;
            }

            var converted = function.FunctionName.Equals("POWER", StringComparison.OrdinalIgnoreCase)
                && ScalarTypeBinder.InferType(function, colRefs) is { Category: not (SqlTypeCategory.Float or SqlTypeCategory.Real) } narrowed
                    ? narrowed
                    : null;
            return new Monotone(
                argument.Column,
                argument.Increasing == shape.Increasing,
                converted is null && argument.Injective && shape.Injective,
                converted is null ? shape.Discrete : HasIntegralKeys(converted));
        }

        if (expression is not ScaArithmetic arithmetic)
        {
            return null;
        }

        var variableIsLeft = arithmetic.Right.UsedColRefs().IsEmpty;
        var (variable, constant) = variableIsLeft ? (arithmetic.Left, arithmetic.Right) : (arithmetic.Right, arithmetic.Left);
        if (ToNumber(IntrinsicEvaluator.Constant(constant, colRefs)) is not { } number
            || DescribeMonotone(variable, colRefs) is not { } inner
            || ScalarTypeBinder.InferType(arithmetic, colRefs) is not { } resultType
            || FMonotone(arithmetic.Operator, variableIsLeft, Math.Sign(number), IsInteger(resultType)) is not { } outer)
        {
            return null;
        }

        return new Monotone(inner.Column, inner.Increasing == outer.Increasing, inner.Injective && outer.Injective, IsInteger(resultType));
    }

    private static (bool Increasing, bool Injective)? FMonotone(string operation, bool variableIsLeft, int constantSign, bool integerResult) =>
        operation switch
        {
            "Add" => (true, true),
            "Subtract" => (variableIsLeft, true),
            "Multiply" => (constantSign >= 0, constantSign != 0),
            "Divide" when variableIsLeft && constantSign != 0 => (constantSign > 0, !integerResult),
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

    private static bool IsInteger(SqlType type) => IntrinsicEvaluator.IsInteger(type);

    private static bool IsSupportedArithmeticResult(SqlType type) =>
        IsInteger(type) || (type.Category == SqlTypeCategory.Decimal && type.Scale is > 0);

    private static bool IsText(SqlType type) =>
        type.Category is SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar;

    private static int? ModelledSortId(SqlType type) =>
        !type.IsMax
        && type.Category is SqlTypeCategory.Char or SqlTypeCategory.VarChar
        && EngineSqlSortOrder.SortKeyIdOf(type.Collation) is { } sortId
        && EngineSqlSortOrder.IsModelledKeyOrder(sortId)
            ? sortId
            : null;

    private static decimal? ToNumber(object? value) => IntrinsicEvaluator.ToNumber(value);

    private static bool HasIntegralKeys(SqlType type) =>
        IsInteger(type) || type.Category == SqlTypeCategory.Date || (type.Category == SqlTypeCategory.Decimal && type.Scale is null or 0);

    private static WalkKeyKind KindOf(SqlType type) => IsText(type) ? WalkKeyKind.SortOrderString : WalkKeyKind.Numeric;

    internal static object? OrderValue(object? value, SqlType type) => ToKey(value, type)?.Value;

    private static WalkKey? ToKey(object? value, SqlType type)
    {
        if (value is null)
        {
            return null;
        }

        switch (type.Category)
        {
            case SqlTypeCategory.Char or SqlTypeCategory.VarChar:
                if (value is SqlSortString sorted)
                {
                    return new WalkKey(sorted, 0);
                }

                return value is string text && ModelledSortId(type) is { } sortId
                    ? new WalkKey(new SqlSortString(text, sortId), 0)
                    : null;
            case SqlTypeCategory.Date or SqlTypeCategory.Time or SqlTypeCategory.DateTime or SqlTypeCategory.DateTime2 or SqlTypeCategory.SmallDateTime:
                return TemporalKey(value is string written ? Converted(written, type) : value, type);
            case SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt
                or SqlTypeCategory.Decimal or SqlTypeCategory.Float or SqlTypeCategory.Real or SqlTypeCategory.Money or SqlTypeCategory.SmallMoney:
                if (ToNumber(value) is not { } number)
                {
                    return null;
                }

                if (!HasIntegralKeys(type))
                {
                    return new WalkKey(number, 0);
                }

                return number != decimal.Truncate(number) || number is < long.MinValue or > long.MaxValue
                    ? null
                    : new WalkKey((long)number, 0);
            default:
                return null;
        }
    }

    private static object? Converted(string text, SqlType type) =>
        ComparisonConstantConversion.ToColumnType(new ScaConst(text, new SqlType(SqlTypeCategory.VarChar), false), type) is ScaConst constant
            ? constant.Value
            : null;

    private static WalkKey? TemporalKey(object? value, SqlType type)
    {
        var ticks = value switch
        {
            DateTime date => date.Ticks,
            TimeSpan time => time.Ticks,
            _ => (long?)null,
        };
        if (ticks is not { } counted)
        {
            return null;
        }

        if (type.Category != SqlTypeCategory.Date)
        {
            return new WalkKey((decimal)counted, 0);
        }

        return counted % TimeSpan.TicksPerDay == 0 ? new WalkKey(counted / TimeSpan.TicksPerDay, 0) : null;
    }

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

        public WalkKey? Apply(WalkKey key) => Mapped(key, argument, _resultType, colRefs);

        public WalkKey? Successor(WalkKey key) =>
            Neighbor(key, 1, HasIntegralKeys(argument.ColumnType));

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
            if (argument.Shape.Discrete && next is { } newKey && previous is { } oldKey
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
                if (Neighbor(current, -1, argument.Shape.Discrete || HasIntegralKeys(_resultType)) is not { } predecessor)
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

            if (key.Value is DateTime date)
            {
                return new WalkKey(date.AddDays(direction), 0);
            }

            if (ToNumber(key.Value) is not { } number)
            {
                return null;
            }

            var moved = number + direction;
            return key.Value is decimal or double or float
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
                    KindOf(_resultType),
                    HasIntegralKeys(_resultType))
                : null;
    }
}
