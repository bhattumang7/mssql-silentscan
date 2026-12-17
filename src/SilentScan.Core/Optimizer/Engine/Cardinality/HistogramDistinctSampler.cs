using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

public static class HistogramDistinctSampler
{
    public static bool TryDistinctAtSelectivity(
        CatalogStatisticsInfo stat,
        double expectedHistogramRows,
        double selectivity,
        out double distinct)
    {
        distinct = 0.0;
        var steps = stat.HistogramSteps;
        if (steps.Count == 0 || selectivity <= 0.0 || selectivity >= 1.0)
        {
            return false;
        }

        var rows = 0.0;
        foreach (var step in steps)
        {
            rows += step.RangeRows + step.EqualRows;
        }

        if (rows <= 0.0 || Math.Abs(rows - expectedHistogramRows) > 1e-6 * Math.Max(rows, expectedHistogramRows))
        {
            return false;
        }

        var sample = rows * selectivity;
        var total = 0.0;
        foreach (var step in steps)
        {
            if (step.EqualRows > 0.0)
            {
                total += GroupByAndTopCardinalityEstimator.ProbSampleWithoutReplacement(rows, step.EqualRows, sample);
            }

            if (step.DistinctRangeRows > 0.0 && step.RangeRows > 0.0)
            {
                var groupSize = step.RangeRows / step.DistinctRangeRows;
                total += step.DistinctRangeRows * GroupByAndTopCardinalityEstimator.ProbSampleWithoutReplacement(rows, groupSize, sample);
            }
        }

        if (total <= 0.0)
        {
            return false;
        }

        distinct = total;
        return true;
    }
}
