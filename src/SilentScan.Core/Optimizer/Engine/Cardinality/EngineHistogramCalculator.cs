using SilentScan.Core.Catalog;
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
        CardinalityModelOptions options)
    {
        if (low is string || high is string)
        {
            throw new UnmodeledEstimateException("A range or prefix predicate on a string column is not modelled in the histogram estimate.");
        }

        return HistogramEvaluator.EvaluateInterval(stat, low, lowInclusive, high, highInclusive, tableRows, options);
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
