using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed partial class WalkHistogram
{
    private const double AssumeUniqueHeadroom = 1.1;

    public bool IsEmpty => Steps.Length == 0 && MinDensity == 0.0 && MinDistinct == 0.0;

    public static bool AssumeUnique(double totalRows, double totalDistinct, double totalDistinctUpper) =>
        totalDistinct == totalDistinctUpper
        && EngineHistogramJoinWalk.Clamp(totalDistinct * AssumeUniqueHeadroom) >= totalRows;

    public double CardDistinctMunged(double probability)
    {
        if (probability >= 1.0)
        {
            return TotalDistinct;
        }

        var sampleRows = EngineHistogramJoinWalk.Clamp(TotalRows * probability);
        var distinct = SampledDistinct(MinDensity, MinDistinct, sampleRows);
        distinct = EngineHistogramJoinWalk.Clamp(distinct + SampledDistinct(NullDensity, NullDistinct, sampleRows));
        foreach (var step in Steps)
        {
            var density = step.Distinct > 0.0 ? EngineHistogramJoinWalk.Clamp(step.Rows / step.Distinct) : 0.0;
            distinct = EngineHistogramJoinWalk.Clamp(distinct + SampledDistinct(density, step.Distinct, sampleRows));
        }

        if (TotalDistinct > 0.0 && distinct <= 0.0)
        {
            var averageDensity = EngineHistogramJoinWalk.Clamp(TotalRows / TotalDistinct);
            return SampledDistinct(averageDensity, TotalDistinct, sampleRows);
        }

        return distinct;
    }

    private double SampledDistinct(double density, double distinct, double sampleRows) =>
        EngineHistogramJoinWalk.Clamp(
            GroupByAndTopCardinalityEstimator.ProbSampleWithoutReplacement(TotalRows, density, sampleRows) * distinct);
}
