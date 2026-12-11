using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

public static class EngineJoinHistogramAligner
{
    private readonly record struct AlignedStep(
        object? LowKey,
        object? HighKey,
        double Rows,
        double DistinctCount,
        double EqualRows);

    public static double EstimateEquiJoinSelectivity(
        ColRefStatInfo leftInfo,
        double leftBaseRows,
        double leftFilteredRows,
        ColRefStatInfo rightInfo,
        double rightBaseRows,
        double rightFilteredRows,
        CardinalityModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(leftInfo);
        ArgumentNullException.ThrowIfNull(rightInfo);
        ArgumentNullException.ThrowIfNull(options);

        var lStat = leftInfo.LeadingStats;
        var rStat = rightInfo.LeadingStats;
        if (lStat is null || rStat is null)
        {
            var maxD = Math.Max(1.0, Math.Max(leftInfo.DistinctCount, rightInfo.DistinctCount));
            return CardinalityConstants.ClampSelectivity(1.0 / maxD);
        }

        var lSteps = EngineHistogramCalculator.GetNonNullSteps(lStat);
        var rSteps = EngineHistogramCalculator.GetNonNullSteps(rStat);
        if (lSteps.Count == 0 || rSteps.Count == 0)
        {
            var maxD = Math.Max(1.0, Math.Max(leftInfo.DistinctCount, rightInfo.DistinctCount));
            return CardinalityConstants.ClampSelectivity(1.0 / maxD);
        }

        var lTotal = Math.Max(1.0, EngineHistogramCalculator.TotalHistogramRows(lStat, leftBaseRows));
        var rTotal = Math.Max(1.0, EngineHistogramCalculator.TotalHistogramRows(rStat, rightBaseRows));
        var lScale = options.AssumeJoinPredicateDependsOnFilters
            ? Math.Clamp(leftFilteredRows / lTotal, 0.0, 1.0)
            : 1.0;
        var rScale = options.AssumeJoinPredicateDependsOnFilters
            ? Math.Clamp(rightFilteredRows / rTotal, 0.0, 1.0)
            : 1.0;
        var denomLeft = options.AssumeJoinPredicateDependsOnFilters ? leftFilteredRows : lTotal;
        var denomRight = options.AssumeJoinPredicateDependsOnFilters ? rightFilteredRows : rTotal;

        if (!options.UseFineHistogramJoinAlignment)
        {
            return EstimateCoarseAlignedSelectivity(
                lSteps, lScale, denomLeft,
                rSteps, rScale, denomRight);
        }

        return EstimateFineAlignedSelectivity(
            lSteps, lScale, denomLeft,
            rSteps, rScale, denomRight);
    }

    private static double EstimateCoarseAlignedSelectivity(
        List<CatalogHistogramStep> lSteps,
        double lScale,
        double leftDenomRows,
        List<CatalogHistogramStep> rSteps,
        double rScale,
        double rightDenomRows)
    {
        var minLow = EngineHistogramCalculator.CompareKeys(lSteps[0].RangeHighKey, rSteps[0].RangeHighKey) >= 0
            ? lSteps[0].RangeHighKey
            : rSteps[0].RangeHighKey;
        var maxHigh = EngineHistogramCalculator.CompareKeys(lSteps[^1].RangeHighKey, rSteps[^1].RangeHighKey) <= 0
            ? lSteps[^1].RangeHighKey
            : rSteps[^1].RangeHighKey;

        if (EngineHistogramCalculator.CompareKeys(minLow, maxHigh) > 0)
        {
            return 0.0;
        }

        var boundaries = CollectCoarseBoundaries(lSteps, rSteps, minLow, maxHigh);
        var totalJoinRows = 0.0;

        for (var i = 0; i < boundaries.Count - 1; i++)
        {
            var lo = boundaries[i];
            var hi = boundaries[i + 1];
            var lBucket = SummarizeBucket(lSteps, lo, hi, lScale);
            var rBucket = SummarizeBucket(rSteps, lo, hi, rScale);
            if (lBucket.Rows <= 0.0 || rBucket.Rows <= 0.0)
            {
                continue;
            }

            var maxD = Math.Max(1.0, Math.Max(lBucket.DistinctCount, rBucket.DistinctCount));
            var bucketJoin = (lBucket.Rows * rBucket.Rows) / maxD;
            totalJoinRows += bucketJoin;
        }

        var denom = Math.Max(1.0, leftDenomRows * rightDenomRows);
        return CardinalityConstants.ClampSelectivity(totalJoinRows / denom);
    }

    private static double EstimateFineAlignedSelectivity(
        List<CatalogHistogramStep> lSteps,
        double lScale,
        double leftFilteredRows,
        List<CatalogHistogramStep> rSteps,
        double rScale,
        double rightFilteredRows)
    {
        var boundaries = new List<object?>();
        foreach (var s in lSteps)
        {
            boundaries.Add(s.RangeHighKey);
        }

        foreach (var s in rSteps)
        {
            boundaries.Add(s.RangeHighKey);
        }

        boundaries.Sort(EngineHistogramCalculator.CompareKeys);
        var deduped = new List<object?>(boundaries.Count);
        foreach (var b in boundaries)
        {
            if (deduped.Count == 0 || EngineHistogramCalculator.CompareKeys(deduped[^1], b) != 0)
            {
                deduped.Add(b);
            }
        }

        var totalJoinRows = 0.0;
        object? prev = null;
        foreach (var cur in deduped)
        {
            var lBucket = SummarizeBucket(lSteps, prev, cur, lScale);
            var rBucket = SummarizeBucket(rSteps, prev, cur, rScale);
            if (lBucket.Rows > 0.0 && rBucket.Rows > 0.0)
            {
                var maxD = Math.Max(1.0, Math.Max(lBucket.DistinctCount, rBucket.DistinctCount));
                totalJoinRows += (lBucket.Rows * rBucket.Rows) / maxD;
            }

            prev = cur;
        }

        var denom = Math.Max(1.0, leftFilteredRows * rightFilteredRows);
        return CardinalityConstants.ClampSelectivity(totalJoinRows / denom);
    }

    private static List<object?> CollectCoarseBoundaries(
        List<CatalogHistogramStep> lSteps,
        List<CatalogHistogramStep> rSteps,
        object? minLow,
        object? maxHigh)
    {
        var points = new List<object?> { minLow, maxHigh };
        foreach (var s in lSteps)
        {
            if (EngineHistogramCalculator.CompareKeys(s.RangeHighKey, minLow) > 0
                && EngineHistogramCalculator.CompareKeys(s.RangeHighKey, maxHigh) < 0)
            {
                points.Add(s.RangeHighKey);
            }
        }

        foreach (var s in rSteps)
        {
            if (EngineHistogramCalculator.CompareKeys(s.RangeHighKey, minLow) > 0
                && EngineHistogramCalculator.CompareKeys(s.RangeHighKey, maxHigh) < 0)
            {
                points.Add(s.RangeHighKey);
            }
        }

        points.Sort(EngineHistogramCalculator.CompareKeys);
        var deduped = new List<object?>(points.Count);
        foreach (var p in points)
        {
            if (deduped.Count == 0 || EngineHistogramCalculator.CompareKeys(deduped[^1], p) != 0)
            {
                deduped.Add(p);
            }
        }

        return deduped;
    }

    private static AlignedStep SummarizeBucket(
        List<CatalogHistogramStep> steps,
        object? lowKey,
        object? highKey,
        double scale)
    {
        double rows = 0.0;
        double distinct = 0.0;
        double eqRows = 0.0;

        for (var i = 0; i < steps.Count; i++)
        {
            var s = steps[i];
            var cmpHigh = EngineHistogramCalculator.CompareKeys(s.RangeHighKey, highKey);
            var cmpLow = lowKey is null ? 1 : EngineHistogramCalculator.CompareKeys(s.RangeHighKey, lowKey);
            if (cmpLow > 0 && cmpHigh <= 0)
            {
                rows += (s.EqualRows + s.RangeRows) * scale;
                distinct += (s.DistinctRangeRows + (s.EqualRows > 0.0 ? 1.0 : 0.0)) * scale;
                if (cmpHigh == 0)
                {
                    eqRows += s.EqualRows * scale;
                }
            }
        }

        return new AlignedStep(lowKey, highKey, rows, Math.Max(rows > 0.0 ? 1.0 : 0.0, distinct), eqRows);
    }
}
