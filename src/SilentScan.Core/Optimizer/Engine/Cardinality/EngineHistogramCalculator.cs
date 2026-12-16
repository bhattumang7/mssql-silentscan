using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;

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
        if (low is string || high is string)
        {
            return EvaluateStringInterval(stat, low, lowInclusive, high, highInclusive, tableRows, options, columnType);
        }

        return HistogramEvaluator.EvaluateInterval(stat, low, lowInclusive, high, highInclusive, tableRows, options);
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
        if (columnType is null || options.Estimator == CardinalityEstimator.Legacy)
        {
            throw new UnmodeledEstimateException("A range or prefix predicate on a string column is not modelled in the histogram estimate.");
        }

        var histogram = WalkHistogram.Build(stat, columnType);
        var sortId = EngineSqlSortOrder.SortIdOf(columnType.Collation);
        if (histogram is null || histogram.Kind != WalkKeyKind.SortOrderString || sortId is not { } id)
        {
            throw new UnmodeledEstimateException("A range or prefix predicate on a string column whose collation has no modelled sort order is not modelled in the histogram estimate.");
        }

        if (columnType.IsMax
            || columnType.Length is not { } declaredLength
            || (low is string lowBound && lowBound.Length > declaredLength)
            || (high is string highBound && highBound.Length > declaredLength))
        {
            throw new UnmodeledEstimateException("A range predicate on a string column against a value longer than the column is not modelled in the histogram estimate.");
        }

        var elements = new List<IntervalElement>();
        if (low is string lowText)
        {
            elements.Add(new IntervalElement(new SqlSortString(lowText, id), lowInclusive ? EngineHistogramIntervalFilter.GreaterThanOrEqual : EngineHistogramIntervalFilter.GreaterThan));
        }

        if (high is string highText)
        {
            elements.Add(new IntervalElement(new SqlSortString(highText, id), highInclusive ? EngineHistogramIntervalFilter.LessThanOrEqual : EngineHistogramIntervalFilter.LessThan));
        }

        if (elements.Count == 0
            || !EngineHistogramIntervalFilter.TryFilter(histogram, elements, options.EffectiveCompatibilityLevel, out var filtered)
            || filtered is null
            || filtered.TotalRows <= 0.0
            || tableRows <= 0.0
            || Math.Abs(histogram.TotalRows - tableRows) > 0.5)
        {
            throw new UnmodeledEstimateException("A range or prefix predicate on a string column outside the histogram or on a modified table is not modelled in the histogram estimate.");
        }

        return CardinalityConstants.ClampSelectivity(filtered.TotalRows / tableRows);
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
