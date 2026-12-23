using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static partial class CaseExpressionSelectivity
{
    private enum UnionState
    {
        Built,
        NoHistogram,
        NotModelled,
    }

    private readonly record struct ArmUnion(UnionState State, LegacyHistogramWalk? Histogram = null, ColRefId Carrier = default);

    private static bool TryLegacyHistogram(
        EngineStatsState stats,
        ScalarOp predicate,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        var expression = predicate switch
        {
            ScaComp { IsNullSafe: false } comparison => IsConditional(comparison.Left) ? comparison.Left : comparison.Right,
            ScaIsNull test => test.Child,
            ScaInList list when list.Values.All(static value => value is ScaConst { IsNull: false }) => list.Column,
            ScaLike { Pattern: ScaConst { Value: string } } like => like.Column,
            _ => null,
        };

        if (expression is null || !IsConditional(expression) || IsIsNull(expression))
        {
            return false;
        }

        var context = new Context(stats, colRefs, options, new Predicate(static column => column, static _ => false, false));
        try
        {
            var union = UnionOfArms(context, expression);
            var computed = union.State switch
            {
                UnionState.Built => OnUnion(context, predicate, expression, union),
                UnionState.NoHistogram => WithoutHistogram(context, predicate, expression),
                _ => null,
            };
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

    private static ArmUnion UnionOfArms(Context context, ScalarOp expression)
    {
        var node = AsConditional(context, expression);
        if (node.Branches.Count > 0 && IsConditional(node.Branches[0].Then))
        {
            return new ArmUnion(UnionState.NoHistogram);
        }

        var arms = Arms(context, node);
        var columns = arms
            .Select(static arm => ArmColumn(arm.Result))
            .OfType<ColRefId>()
            .ToList();
        if (columns.Count == 0)
        {
            return new ArmUnion(UnionState.NotModelled);
        }

        var carrier = columns[Math.Max(0, columns.FindIndex(column => context.ColRefs.All[column.Value].IsNullable))];
        var carrierType = context.ColRefs.All[carrier.Value].Type;
        int? sortId = carrierType is { IsStringFamily: true } ? EngineSqlSortOrder.SortKeyIdOf(carrierType.Collation) : null;
        if (carrierType is { IsStringFamily: true } && sortId is null)
        {
            return new ArmUnion(UnionState.NotModelled);
        }

        var inputRows = context.Stats.BaseRowCount;
        LegacyHistogramWalk? union = null;
        foreach (var (fraction, _, result) in arms)
        {
            if (IsConditional(result))
            {
                if (union is null)
                {
                    return new ArmUnion(UnionState.NoHistogram);
                }

                continue;
            }

            if (fraction <= CardEpsilon)
            {
                continue;
            }

            if (ArmHistogram(context, result, fraction * inputRows, carrierType, sortId) is not { } histogram
                || (union is not null && !union.SharesOrderWith(histogram)))
            {
                return new ArmUnion(UnionState.NotModelled);
            }

            union = union is null ? histogram : union.Union(histogram);
        }

        return union is null || union.TotalRows <= 0.0
            ? new ArmUnion(UnionState.NoHistogram)
            : new ArmUnion(UnionState.Built, union, carrier);
    }

    private static ColRefId? ArmColumn(ScalarOp result) => result switch
    {
        ScaColRef column => column.ColRef,
        ScaArithmetic { Left: ScaColRef column, Right: ScaConst } => column.ColRef,
        ScaArithmetic { Left: ScaConst, Right: ScaColRef column } => column.ColRef,
        _ => null,
    };

    private static LegacyHistogramWalk? ArmHistogram(Context context, ScalarOp result, double rows, SqlType? resultType, int? sortId)
    {
        switch (result)
        {
            case ScaConst constant:
                return constant.IsNull || constant.Value is null
                    ? LegacyHistogramWalk.NullConstant(rows)
                    : LegacyHistogramWalk.Constant(Typed(constant, resultType).Value!, rows, sortId);
            case ScaColRef column:
                return ColumnHistogram(context, column.ColRef, sortId)?.Normalized(rows);
            case ScaArithmetic arithmetic when Offset(context, arithmetic) is { } offset:
                return ColumnHistogram(context, offset.Column, sortId)?.Shifted(offset.Delta)?.Normalized(rows);
            default:
                return null;
        }
    }

    private static (ColRefId Column, long Delta)? Offset(Context context, ScaArithmetic arithmetic)
    {
        var (column, constant) = arithmetic switch
        {
            { Operator: "Add" or "Subtract", Left: ScaColRef left, Right: ScaConst right } => (left, right),
            { Operator: "Add", Left: ScaConst left, Right: ScaColRef right } => (right, left),
            _ => (null, null),
        };

        if (column is null
            || constant is not { IsNull: false, Value: byte or short or int or long }
            || context.ColRefs.All[column.ColRef.Value].Type?.Category is not (SqlTypeCategory.TinyInt
                or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt))
        {
            return null;
        }

        var amount = Convert.ToInt64(constant.Value, System.Globalization.CultureInfo.InvariantCulture);
        return (column.ColRef, arithmetic.Operator == "Subtract" ? -amount : amount);
    }

    private static LegacyHistogramWalk? ColumnHistogram(Context context, ColRefId column, int? sortId)
    {
        var type = context.ColRefs.All[column.Value].Type;
        if (!context.Stats.ColumnStats.TryGetValue(column, out var info)
            || info.LeadingStats is not { } statistics
            || (type is { IsStringFamily: true }) != (sortId is not null)
            || (sortId is not null && EngineSqlSortOrder.SortKeyIdOf(type!.Collation) != sortId))
        {
            return null;
        }

        var loaded = sortId is { } order
            ? LegacyHistogramWalk.LoadText(statistics, context.Stats.BaseRowCount, order)
            : LegacyHistogramWalk.Load(statistics, context.Stats.BaseRowCount);
        return loaded?.Histogram;
    }

    private static double? OnUnion(Context context, ScalarOp predicate, ScalarOp expression, ArmUnion union)
    {
        var histogram = union.Histogram!;
        var nullShare = histogram.NullRows / histogram.TotalRows;
        if (predicate is ScaIsNull test)
        {
            return test.IsNotNull ? 1.0 - nullShare : nullShare;
        }

        if (predicate is ScaComp comparison && OtherSide(comparison) is ScaParam or ScaColRef)
        {
            var other = OtherSide(comparison) is ScaColRef reference
                && context.Stats.ColumnStats.TryGetValue(reference.ColRef, out var info)
                    ? 1.0 - info.NullFraction
                    : 1.0;
            return Unmatched(comparison.Operator, CardinalityConstants.SelectivityEqual) * (1.0 - nullShare) * other;
        }

        var column = new ScaColRef(union.Carrier);
        var type = ComparedType(expression, context.ColRefs);
        var name = context.Stats.ColumnStats[union.Carrier].ColumnName ?? "case";
        var rows = (long)Math.Max(1.0, Math.Round(histogram.TotalRows));
        var steps = histogram.ToSteps();
        var statistic = new CatalogStatisticsInfo(
            "case",
            false,
            false,
            KeyColumnsRaw: [name],
            Properties: new CatalogStatisticsProperties(rows, rows, steps.Count, rows, 0),
            HistogramStepsRaw: steps,
            DensityVectorRaw: [new CatalogDensityVectorEntry([name], 0.0, 0.0)]);
        var scoped = context.Stats.ScopedToHistogram(union.Carrier, statistic);

        double OnCarrier(ScalarOp condition) =>
            SingleTableCeCalculator.EstimateSelectivity(scoped, condition, context.ColRefs, context.Options);

        switch (predicate)
        {
            case ScaComp { Right: ScaConst { IsNull: false } right } left:
                return OnCarrier(new ScaComp(left.Operator, column, Typed(right, type), false));
            case ScaComp { Left: ScaConst { IsNull: false } leftConstant } flipped:
                return OnCarrier(new ScaComp(ScalarOp.FlipComparison(flipped.Operator), column, Typed(leftConstant, type), false));
            case ScaInList list:
                return OnCarrier(new ScaInList(
                    column,
                    EquatableList.From<ScalarOp>(list.Values.Select(value => Typed((ScaConst)value, type))),
                    list.IsNot));
            case ScaLike { Pattern: ScaConst { Value: string pattern } } like:
                var info = scoped.ColumnStats[union.Carrier];
                return LikeEstimation.Estimate(
                    new LikeEstimation.Predicate(pattern, like.IsNot, like.Escape),
                    info.LeadingStats,
                    new LikeEstimation.Column(type, nullShare, scoped.BaseRowCount, null) { HasSummary = false },
                    context.Options,
                    literal => OnCarrier(new ScaComp(ComparisonOperator.Equal, column, new ScaConst(literal, type, false), false)));
            default:
                return null;
        }
    }

    private static ScalarOp OtherSide(ScaComp comparison) => IsConditional(comparison.Left) ? comparison.Right : comparison.Left;

    private static double Unmatched(ComparisonOperator operation, double equality) => operation switch
    {
        ComparisonOperator.Equal => equality,
        ComparisonOperator.NotEqual => 1.0 - equality,
        _ => throw new UnmodeledEstimateException("A range comparison of a CASE expression with an unknown value is not modelled."),
    };

    private static double? WithoutHistogram(Context context, ScalarOp predicate, ScalarOp expression)
    {
        if (predicate is not ScaComp comparison || !ReferenceEquals(IsConditional(comparison.Left) ? comparison.Left : comparison.Right, expression))
        {
            return null;
        }

        var equality = OtherSide(comparison) is ScaConst
            ? FilterCardinalityEstimator.LegacyGuessedEqualitySelectivity(1, context.Stats.BaseRowCount)
            : CardinalityConstants.SelectivityEqual;
        return Unmatched(comparison.Operator, equality);
    }
}
