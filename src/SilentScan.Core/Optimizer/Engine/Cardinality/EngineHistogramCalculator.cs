using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

public static class EngineHistogramCalculator
{
    public static double EvaluateEquality(
        CatalogStatisticsInfo stat,
        object? value,
        double tableRows,
        CardinalityModelOptions options) =>
        HistogramEvaluator.EvaluateEquality(stat, value, tableRows, options);

    public static double EvaluateInterval(
        CatalogStatisticsInfo stat,
        object? low,
        bool lowInclusive,
        object? high,
        bool highInclusive,
        double tableRows,
        CardinalityModelOptions options,
        TypeInference.SqlType? columnType = null)
    {
        if (columnType is { Category: TypeInference.SqlTypeCategory.Date or TypeInference.SqlTypeCategory.DateTime
                or TypeInference.SqlTypeCategory.DateTime2 or TypeInference.SqlTypeCategory.SmallDateTime
                or TypeInference.SqlTypeCategory.DateTimeOffset or TypeInference.SqlTypeCategory.Time })
        {
            low = low is string lowValue ? TemporalConstant.TryCreate(columnType, lowValue) ?? low : low;
            high = high is string highValue ? TemporalConstant.TryCreate(columnType, highValue) ?? high : high;
        }

        if (low is string || high is string)
        {
            return EvaluateStringInterval(stat, low, lowInclusive, high, highInclusive, tableRows, options, columnType);
        }

        if (stat.UniqueColumnRebuild
            && options.Estimator == CardinalityEstimator.New
            && TryRebuiltInterval(stat, low, lowInclusive, high, highInclusive, options, columnType) is { } rebuilt)
        {
            return rebuilt;
        }

        return HistogramEvaluator.EvaluateInterval(stat, low, lowInclusive, high, highInclusive, tableRows, options, columnType);
    }

    private static double? TryRebuiltInterval(
        CatalogStatisticsInfo stat,
        object? low,
        bool lowInclusive,
        object? high,
        bool highInclusive,
        CardinalityModelOptions options,
        TypeInference.SqlType? columnType)
    {
        var elements = new List<IntervalElement>();
        if (low is not null)
        {
            elements.Add(new IntervalElement(low, lowInclusive ? EngineHistogramIntervalFilter.GreaterThanOrEqual : EngineHistogramIntervalFilter.GreaterThan));
        }

        if (high is not null)
        {
            elements.Add(new IntervalElement(high, highInclusive ? EngineHistogramIntervalFilter.LessThanOrEqual : EngineHistogramIntervalFilter.LessThan));
        }

        if (elements.Count == 0
            || WalkHistogram.Build(stat, columnType) is not { } histogram
            || !EngineHistogramIntervalFilter.TryFilter(histogram, elements, false, options.IntervalTranslationLevel, out var filtered)
            || filtered is not { TotalRows: > 0.0 })
        {
            return null;
        }

        return CardinalityConstants.ClampSelectivity(EngineHistogramJoinWalk.Clamp(filtered.TotalRows / histogram.TotalRows));
    }

    private static double? LegacyStringInterval(
        CatalogStatisticsInfo stat,
        (string? Value, bool Inclusive) low,
        (string? Value, bool Inclusive) high,
        TypeInference.SqlType? columnType)
    {
        var total = stat.HistogramSteps.Sum(static step => step.RangeRows + step.EqualRows);
        if (columnType is not { Category: TypeInference.SqlTypeCategory.Char or TypeInference.SqlTypeCategory.VarChar }
            || EngineSqlSortOrder.SortKeyIdOf(columnType.Collation) is not { } sortId
            || LegacyHistogramWalk.LoadText(stat, total, sortId) is not { } loaded)
        {
            return null;
        }

        try
        {
            var restricted = loaded.Histogram.RestrictText(low.Value, low.Inclusive, high.Value, high.Inclusive, sortId);
            return CardinalityConstants.ClampSelectivity(restricted.KeyedRows / total);
        }
        catch (UnmodeledEstimateException)
        {
            return null;
        }
    }

    private static double EvaluateStringInterval(
        CatalogStatisticsInfo stat,
        object? low,
        bool lowInclusive,
        object? high,
        bool highInclusive,
        double tableRows,
        CardinalityModelOptions options,
        TypeInference.SqlType? columnType)
    {
        if (options.Estimator == CardinalityEstimator.Legacy)
        {
            return LegacyStringInterval(stat, (low as string, lowInclusive), (high as string, highInclusive), columnType)
                ?? HistogramEvaluator.RangeGuess(low, lowInclusive, high, highInclusive);
        }

        var (histogram, id, declaredLength) = StringHistogram(stat, options, columnType);

        if (low is string lowLiteral)
        {
            (low, lowInclusive) = ConvertBoundToColumnLength(lowLiteral, declaredLength, id, isLowerBound: true, lowInclusive);
        }

        if (high is string highLiteral)
        {
            (high, highInclusive) = ConvertBoundToColumnLength(highLiteral, declaredLength, id, isLowerBound: false, highInclusive);
        }

        return FilterStringKeys(
            histogram,
            low is string lowText ? new SqlSortString(lowText, id) : null,
            lowInclusive,
            high is string highText ? new SqlSortString(highText, id) : null,
            highInclusive,
            tableRows,
            options);
    }

    internal static double EvaluateByteInterval(
        CatalogStatisticsInfo stat,
        LikeRangeBounds.Bounds bounds,
        double tableRows,
        CardinalityModelOptions options,
        TypeInference.SqlType columnType)
    {
        var (histogram, id, declaredLength) = StringHistogram(stat, options, columnType);
        var lowInclusive = true;
        var highInclusive = false;
        SqlSortString? low = null;
        if (bounds.Low is { } lowBytes)
        {
            low = ConvertBytesToColumnLength(lowBytes, declaredLength, id, isLowerBound: true, ref lowInclusive);
        }

        SqlSortString? high = null;
        if (bounds.High is { } highBytes)
        {
            high = ConvertBytesToColumnLength(highBytes, declaredLength, id, isLowerBound: false, ref highInclusive);
        }

        return FilterStringKeys(histogram, low, lowInclusive, high, highInclusive, tableRows, options);
    }

    internal static double EvaluateWideInterval(
        CatalogStatisticsInfo stat,
        LikeRangeBounds.WideBounds bounds,
        int sortId,
        double tableRows,
        CardinalityModelOptions options,
        TypeInference.SqlType columnType)
    {
        if (options.Estimator == CardinalityEstimator.Legacy || options.StringSummaryRangeEstimation)
        {
            throw new UnmodeledEstimateException("A prefix predicate on a Unicode string column is not modelled in the histogram estimate under this estimator or trace flag.");
        }

        if (WalkHistogram.Build(stat, columnType, wideBinaryKeys: true) is not { Kind: WalkKeyKind.SortOrderString } histogram
            || columnType.IsMax
            || columnType.Length is not { } declaredLength)
        {
            throw new UnmodeledEstimateException("A prefix predicate on this Unicode string column is not modelled in the histogram estimate.");
        }

        var lowInclusive = true;
        var highInclusive = false;
        SqlSortString? low = null;
        if (bounds.Low is { } lowText)
        {
            low = ConvertWideToColumnLength(lowText, declaredLength, sortId, isLowerBound: true, ref lowInclusive);
        }

        SqlSortString? high = null;
        if (bounds.High is { } highText)
        {
            high = ConvertWideToColumnLength(highText, declaredLength, sortId, isLowerBound: false, ref highInclusive);
        }

        return FilterStringKeys(histogram, low, lowInclusive, high, highInclusive, tableRows, options);
    }

    private static SqlSortString ConvertWideToColumnLength(string text, int columnLength, int sortId, bool isLowerBound, ref bool inclusive)
    {
        var whole = new SqlSortString(text, sortId);
        if (text.Length <= columnLength)
        {
            return whole;
        }

        var cut = new SqlSortString(text[..columnLength], sortId);
        var comparison = cut.CompareTo(whole);
        if (comparison != 0)
        {
            inclusive = isLowerBound ? comparison > 0 : comparison < 0;
        }

        return cut;
    }

    private static (WalkHistogram Histogram, int SortId, int DeclaredLength) StringHistogram(
        CatalogStatisticsInfo stat,
        CardinalityModelOptions options,
        TypeInference.SqlType? columnType)
    {
        if (columnType is null || options.Estimator == CardinalityEstimator.Legacy)
        {
            throw new UnmodeledEstimateException("A range or prefix predicate on a string column is not modelled in the histogram estimate.");
        }

        if (options.StringSummaryRangeEstimation)
        {
            throw new UnmodeledEstimateException("A range predicate on a string column is estimated from the statistics string summary under the trace flag that enables it, which is not modelled for ranges.");
        }

        var histogram = WalkHistogram.Build(stat, columnType);
        var sortId = EngineSqlSortOrder.SortKeyIdOf(columnType.Collation);
        if (histogram is null || histogram.Kind != WalkKeyKind.SortOrderString || sortId is not { } id)
        {
            throw new UnmodeledEstimateException("A range or prefix predicate on a string column whose collation has no modelled sort order is not modelled in the histogram estimate.");
        }

        if (columnType.IsMax || columnType.Length is not { } declaredLength)
        {
            throw new UnmodeledEstimateException("A range predicate on a length-unbounded string column is not modelled in the histogram estimate.");
        }

        return (histogram, id, declaredLength);
    }

    private static double FilterStringKeys(
        WalkHistogram histogram,
        SqlSortString? low,
        bool lowInclusive,
        SqlSortString? high,
        bool highInclusive,
        double tableRows,
        CardinalityModelOptions options)
    {
        var elements = new List<IntervalElement>();
        if (low is { } lowKey)
        {
            elements.Add(new IntervalElement(lowKey, lowInclusive ? EngineHistogramIntervalFilter.GreaterThanOrEqual : EngineHistogramIntervalFilter.GreaterThan));
        }

        if (high is { } highKey)
        {
            elements.Add(new IntervalElement(highKey, highInclusive ? EngineHistogramIntervalFilter.LessThanOrEqual : EngineHistogramIntervalFilter.LessThan));
        }

        if (elements.Count == 0
            || !EngineHistogramIntervalFilter.TryFilter(histogram, elements, false, options.IntervalTranslationLevel, out var filtered)
            || filtered is null
            || filtered.TotalRows < 0.0
            || tableRows <= 0.0
            || Math.Abs(histogram.TotalRows - tableRows) > 0.5)
        {
            throw new UnmodeledEstimateException("A range or prefix predicate on a string column outside the histogram or on a modified table is not modelled in the histogram estimate.");
        }

        var histogramRows = histogram.TotalRows - histogram.NullRows;
        var filteredRows = filtered.TotalRows - filtered.NullRows;
        if (histogramRows <= 0.0)
        {
            throw new UnmodeledEstimateException("A range or prefix predicate on a string column whose histogram has no non-null rows is not modelled in the histogram estimate.");
        }

        return CardinalityConstants.ClampSelectivity(EngineHistogramJoinWalk.Clamp(filteredRows / histogramRows) * (histogramRows / tableRows));
    }

    private static SqlSortString ConvertBytesToColumnLength(byte[] bytes, int columnLength, int sortId, bool isLowerBound, ref bool inclusive)
    {
        var whole = SqlSortString.FromBytes(bytes, sortId);
        if (bytes.Length <= columnLength)
        {
            return whole;
        }

        var cut = SqlSortString.FromBytes(bytes[..columnLength], sortId);
        var comparison = cut.CompareTo(whole);
        if (comparison != 0)
        {
            inclusive = isLowerBound ? comparison > 0 : comparison < 0;
        }

        return cut;
    }

    private static (string Text, bool Inclusive) ConvertBoundToColumnLength(string literal, int columnLength, int sortId, bool isLowerBound, bool inclusive)
    {
        if (literal.Length <= columnLength)
        {
            return (literal, inclusive);
        }

        var converted = literal[..columnLength];
        var comparison = new SqlSortString(converted, sortId).CompareTo(new SqlSortString(literal, sortId));
        if (comparison == 0)
        {
            return (converted, inclusive);
        }

        var convertedBelowLiteral = comparison < 0;
        return isLowerBound
            ? (converted, !convertedBelowLiteral)
            : (converted, convertedBelowLiteral);
    }

    public static double EvaluateNullCheck(CatalogStatisticsInfo stat, bool isNotNull, double tableRows)
    {
        var nullProb = HistogramEvaluator.NullProbability(stat, tableRows);
        return isNotNull ? CardinalityConstants.ClampSelectivity(1.0 - nullProb) : nullProb;
    }

    public static double TotalHistogramRows(CatalogStatisticsInfo stat, double fallbackTableRows) =>
        HistogramEvaluator.TotalHistogramRows(stat, fallbackTableRows);

    public static List<CatalogHistogramStep> GetNonNullSteps(CatalogStatisticsInfo stat)
    {
        ArgumentNullException.ThrowIfNull(stat);
        var list = new List<CatalogHistogramStep>(stat.HistogramSteps.Count);
        foreach (var step in stat.HistogramSteps.Where(step => step.RangeHighKey is not null))
        {
            list.Add(step);
        }

        return list;
    }

    public static int CompareKeys(object? left, object? right) =>
        HistogramEvaluator.CompareKeys(left, right);
}
