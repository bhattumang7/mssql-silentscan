using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static class LegacyFunctionHistogram
{
    private const double GapTolerance = 1e-9;

    public static ColRefId? MappedColumn(ScaIntrinsic function, ColRefTable colRefs)
    {
        switch (function.FunctionName.ToUpperInvariant())
        {
            case "LEFT" when function.Arguments.Count == 2 && IntConstant(function.Arguments[1], colRefs) is >= 0:
                return StringColumn(function.Arguments[0], colRefs);
            case "SUBSTRING" when function.Arguments.Count == 3
                && IntConstant(function.Arguments[1], colRefs) is <= 1
                && IntConstant(function.Arguments[2], colRefs) is >= 0:
                return StringColumn(function.Arguments[0], colRefs);
            case "YEAR" when function.Arguments.Count == 1:
                return DateColumn(function.Arguments[0], colRefs);
            case "DATEPART" when function.Arguments.Count == 2
                && function.Arguments[0] is ScaConst { Value: string keyword } && DatePartKeywords.ValueOf(keyword) == 0:
                return DateColumn(function.Arguments[1], colRefs);
            default:
                return null;
        }
    }

    public static bool Refuses(ScaIntrinsic function, ColRefTable colRefs) =>
        function.FunctionName.Equals("SUBSTRING", StringComparison.OrdinalIgnoreCase)
        && function.Arguments.Count == 3
        && StringColumn(function.Arguments[0], colRefs) is not null
        && MappedColumn(function, colRefs) is null;

    public static CatalogStatisticsInfo? Apply(
        CatalogStatisticsInfo statistic,
        ScaIntrinsic function,
        SqlType resultType,
        double selectedRows,
        ColRefTable colRefs)
    {
        var isYear = !resultType.IsStringFamily;
        var totalRows = statistic.HistogramSteps.Sum(static step => step.RangeRows + step.EqualRows);
        var mapped = new List<CatalogHistogramStep>(statistic.HistogramSteps.Count);
        object? lastOrder = null;
        foreach (var step in statistic.HistogramSteps)
        {
            if (step.RangeHighKey is null)
            {
                mapped.Add(step);
                continue;
            }

            if (IntrinsicEvaluator.Evaluate(function, step.RangeHighKey, colRefs) is not { } key
                || EngineFunctionalHistogram.OrderValue(key, resultType) is not { } order)
            {
                return null;
            }

            if (lastOrder is not null && HistogramEvaluator.CompareKeys(lastOrder, order) == 0)
            {
                var last = mapped[^1];
                mapped[^1] = last with { EqualRows = last.EqualRows + step.RangeRows + step.EqualRows };
                continue;
            }

            var appended = step with { RangeHighKey = key, RangeHighKeyText = Convert.ToString(key, System.Globalization.CultureInfo.InvariantCulture) };
            if (isYear && lastOrder is not null && step.RangeRows > 0.0 && selectedRows > 0.0 && totalRows > 0.0)
            {
                appended = SpreadAcrossYears(mapped, appended, Convert.ToDouble(order, System.Globalization.CultureInfo.InvariantCulture) - Convert.ToDouble(lastOrder, System.Globalization.CultureInfo.InvariantCulture) - 1.0, selectedRows / totalRows);
            }

            mapped.Add(appended);
            lastOrder = order;
        }

        return statistic with { HistogramStepsRaw = mapped, UniqueColumnRebuild = false };
    }

    private static CatalogHistogramStep SpreadAcrossYears(
        List<CatalogHistogramStep> mapped,
        CatalogHistogramStep step,
        double gap,
        double fraction)
    {
        if (Math.Abs(gap) <= GapTolerance)
        {
            var half = step.RangeRows / 2.0;
            var previous = mapped[^1];
            mapped[^1] = previous with { EqualRows = previous.EqualRows + half };
            return step with { EqualRows = step.EqualRows + half, RangeRows = 0.0, DistinctRangeRows = 1.0, AverageRangeRows = 0.0 };
        }

        var rows = step.RangeRows * fraction;
        var perValue = step.DistinctRangeRows > 0.0 ? Math.Min(rows / step.DistinctRangeRows, gap) : gap;
        var distinct = rows / perValue;
        return step with { DistinctRangeRows = distinct, AverageRangeRows = step.RangeRows / distinct };
    }

    private static long? IntConstant(ScalarOp argument, ColRefTable colRefs) =>
        ScalarTypeBinder.InferType(argument, colRefs) is { Category: SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int }
        && IntrinsicEvaluator.ToNumber(IntrinsicEvaluator.Constant(argument, colRefs)) is { } number
            ? (long)number
            : null;

    private static ColRefId? StringColumn(ScalarOp argument, ColRefTable colRefs) =>
        argument is ScaColRef column && colRefs.Get(column.ColRef).Type is { IsStringFamily: true, IsMax: false }
            ? column.ColRef
            : null;

    private static ColRefId? DateColumn(ScalarOp argument, ColRefTable colRefs) =>
        argument is ScaColRef column
        && colRefs.Get(column.ColRef).Type is
        {
            Category: SqlTypeCategory.Date or SqlTypeCategory.DateTime or SqlTypeCategory.DateTime2
                or SqlTypeCategory.SmallDateTime or SqlTypeCategory.DateTimeOffset,
        }
            ? column.ColRef
            : null;
}
