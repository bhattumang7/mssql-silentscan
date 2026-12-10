using System.Globalization;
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
        CardinalityModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(stat);
        if (value is null)
        {
            return 0.0;
        }

        var total = TotalHistogramRows(stat, tableRows);
        var steps = GetNonNullSteps(stat);
        if (steps.Count == 0 || total <= 0.0)
        {
            return CardinalityConstants.SelectivityEqual;
        }

        if (CompareKeys(value, steps[0].RangeHighKey) < 0
            || CompareKeys(value, steps[^1].RangeHighKey) > 0)
        {
            return EvaluateOutOfRangeEquality(stat, tableRows, total, options);
        }

        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var cmp = CompareKeys(value, step.RangeHighKey);
            if (cmp == 0)
            {
                return CardinalityConstants.ClampSelectivity(step.EqualRows / total);
            }

            if (cmp < 0)
            {
                var avgRows = step.DistinctRangeRows > 0.0 ? step.AverageRangeRows : 0.0;
                return CardinalityConstants.ClampSelectivity(avgRows / total);
            }
        }

        return 0.0;
    }

    public static double EvaluateInterval(
        CatalogStatisticsInfo stat,
        object? low,
        bool lowInclusive,
        object? high,
        bool highInclusive,
        double tableRows,
        CardinalityModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(stat);

        var total = TotalHistogramRows(stat, tableRows);
        var steps = GetNonNullSteps(stat);
        if (steps.Count == 0 || total <= 0.0)
        {
            return CardinalityConstants.SelectivityGreaterThan;
        }

        if (low is not null && CompareKeys(low, steps[^1].RangeHighKey) > 0)
        {
            return EvaluateOutOfRangeRange(stat, tableRows, total, options);
        }

        if (high is not null && CompareKeys(high, steps[0].RangeHighKey) < 0)
        {
            return EvaluateOutOfRangeRange(stat, tableRows, total, options);
        }

        double matchedRows = 0.0;
        object? prevKey = null;

        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var stepHigh = step.RangeHighKey;

            var rangeOverlaps = (low is null || CompareKeys(stepHigh, low) > 0)
                && (high is null || prevKey is null || CompareKeys(prevKey, high) < 0);

            if (rangeOverlaps && step.RangeRows > 0.0)
            {
                var frac = ComputeStepOverlapFraction(prevKey, stepHigh, low, lowInclusive, high, highInclusive);
                matchedRows += step.RangeRows * frac;
            }

            var eqInLow = low is null || (lowInclusive ? CompareKeys(stepHigh, low) >= 0 : CompareKeys(stepHigh, low) > 0);
            var eqInHigh = high is null || (highInclusive ? CompareKeys(stepHigh, high) <= 0 : CompareKeys(stepHigh, high) < 0);
            if (eqInLow && eqInHigh)
            {
                matchedRows += step.EqualRows;
            }

            prevKey = stepHigh;
        }

        if (low is not null && CompareKeys(low, steps[0].RangeHighKey) >= 0 && high is null)
        {
            matchedRows += EstimateAddedOorRows(stat, tableRows, total, options);
        }

        return CardinalityConstants.ClampSelectivity(matchedRows / total);
    }

    public static double EvaluateNullCheck(CatalogStatisticsInfo stat, bool isNotNull, double tableRows)
    {
        ArgumentNullException.ThrowIfNull(stat);

        var total = TotalHistogramRows(stat, tableRows);
        if (total <= 0.0)
        {
            return isNotNull ? 1.0 : 0.0;
        }

        var nullRows = 0.0;
        foreach (var step in stat.HistogramSteps)
        {
            if (step.RangeHighKey is null)
            {
                nullRows += step.EqualRows + step.RangeRows;
            }
        }

        var nullProb = CardinalityConstants.ClampSelectivity(nullRows / total);
        return isNotNull ? CardinalityConstants.ClampSelectivity(1.0 - nullProb) : nullProb;
    }

    public static double TotalHistogramRows(CatalogStatisticsInfo stat, double fallbackTableRows)
    {
        if (stat.Properties?.Rows is > 0)
        {
            return (double)stat.Properties.Rows.Value;
        }

        var sum = 0.0;
        foreach (var s in stat.HistogramSteps)
        {
            sum += s.EqualRows + s.RangeRows;
        }

        return sum > 0.0 ? sum : Math.Max(1.0, fallbackTableRows);
    }

    public static List<CatalogHistogramStep> GetNonNullSteps(CatalogStatisticsInfo stat)
    {
        var list = new List<CatalogHistogramStep>(stat.HistogramSteps.Count);
        foreach (var step in stat.HistogramSteps)
        {
            if (step.RangeHighKey is not null)
            {
                list.Add(step);
            }
        }

        return list;
    }

    public static int CompareKeys(object? left, object? right)
    {
        if (ReferenceEquals(left, right))
        {
            return 0;
        }

        if (left is null)
        {
            return -1;
        }

        if (right is null)
        {
            return 1;
        }

        if (TryToDecimal(left, out var lDec) && TryToDecimal(right, out var rDec))
        {
            return lDec.CompareTo(rDec);
        }

        if (left is DateTime lDt && right is DateTime rDt)
        {
            return lDt.CompareTo(rDt);
        }

        if (left is DateTimeOffset lDto && right is DateTimeOffset rDto)
        {
            return lDto.CompareTo(rDto);
        }

        var ls = Convert.ToString(left, CultureInfo.InvariantCulture) ?? string.Empty;
        var rs = Convert.ToString(right, CultureInfo.InvariantCulture) ?? string.Empty;
        return string.Compare(ls, rs, StringComparison.OrdinalIgnoreCase);
    }

    private static double EvaluateOutOfRangeEquality(
        CatalogStatisticsInfo stat,
        double tableRows,
        double histRows,
        CardinalityModelOptions options)
    {
        if (options.Estimator == CardinalityEstimator.Legacy || options.DisableAscendingKeyLogic)
        {
            return 0.0;
        }

        var added = EstimateAddedOorRows(stat, tableRows, histRows, options);
        if (added <= 0.0)
        {
            return 0.0;
        }

        var distinct = EstimateDistinctFromStat(stat, histRows);
        var denom = Math.Max(1.0, histRows + added);
        var estRows = options.EffectiveCompatibilityLevel >= 170 || options.QueryOptimizerHotfixesEnabled
            ? Math.Min(Math.Max(1.0, tableRows - histRows) / distinct, Math.Sqrt(denom))
            : Math.Min(Math.Min(histRows / distinct, added), Math.Sqrt(denom));

        return CardinalityConstants.ClampSelectivity(estRows / denom);
    }

    private static double EvaluateOutOfRangeRange(
        CatalogStatisticsInfo stat,
        double tableRows,
        double histRows,
        CardinalityModelOptions options)
    {
        if (options.Estimator == CardinalityEstimator.Legacy || options.DisableAscendingKeyLogic)
        {
            return 0.0;
        }

        var added = EstimateAddedOorRows(stat, tableRows, histRows, options);
        if (added <= 0.0)
        {
            return 0.0;
        }

        var denom = Math.Max(1.0, histRows + added);
        return CardinalityConstants.ClampSelectivity((added * CardinalityConstants.SelectivityGreaterThan) / denom);
    }

    private static double EstimateAddedOorRows(
        CatalogStatisticsInfo stat,
        double tableRows,
        double histRows,
        CardinalityModelOptions options)
    {
        if (options.Estimator == CardinalityEstimator.Legacy || options.DisableAscendingKeyLogic)
        {
            return 0.0;
        }

        var modRows = stat.Properties?.ModificationCounter ?? 0;
        if (modRows <= 0)
        {
            return 0.0;
        }

        var effectiveRows = tableRows > 0.0 ? tableRows : histRows;
        return Math.Max(0.0, (modRows + (effectiveRows - histRows)) * 0.5);
    }

    private static double EstimateDistinctFromStat(CatalogStatisticsInfo stat, double histRows)
    {
        var leadingDensity = stat.DensityVector.FirstOrDefault(d => d.Columns.Count == 1 && d.AllDensity > 0.0);
        if (leadingDensity is not null)
        {
            return Math.Clamp(1.0 / leadingDensity.AllDensity, 1.0, Math.Max(1.0, histRows));
        }

        var sum = 0.0;
        foreach (var step in stat.HistogramSteps)
        {
            sum += step.DistinctRangeRows + (step.EqualRows > 0.0 ? 1.0 : 0.0);
        }

        return Math.Max(1.0, sum);
    }

    private static double ComputeStepOverlapFraction(
        object? stepLow,
        object? stepHigh,
        object? queryLow,
        bool queryLowInclusive,
        object? queryHigh,
        bool queryHighInclusive)
    {
        if (stepLow is null || stepHigh is null)
        {
            return queryHigh is null ? 0.5 : 0.5;
        }

        if (!TryToDecimal(stepLow, out var sLo) || !TryToDecimal(stepHigh, out var sHi) || sHi <= sLo)
        {
            return 0.5;
        }

        var effLo = sLo;
        var effHi = sHi;

        if (queryLow is not null && TryToDecimal(queryLow, out var qLo))
        {
            if (qLo >= sHi)
            {
                return 0.0;
            }

            if (qLo > effLo)
            {
                effLo = qLo;
            }
        }

        if (queryHigh is not null && TryToDecimal(queryHigh, out var qHi))
        {
            if (qHi <= sLo)
            {
                return 0.0;
            }

            if (qHi < effHi)
            {
                effHi = qHi;
            }
        }

        _ = queryLowInclusive;
        _ = queryHighInclusive;
        return Math.Clamp((double)((effHi - effLo) / (sHi - sLo)), 0.0, 1.0);
    }

    private static bool TryToDecimal(object value, out decimal result)
    {
        switch (value)
        {
            case decimal d:
                result = d;
                return true;
            case int i:
                result = i;
                return true;
            case long l:
                result = l;
                return true;
            case short s:
                result = s;
                return true;
            case byte b:
                result = b;
                return true;
            case double dbl when !double.IsNaN(dbl) && !double.IsInfinity(dbl) && dbl >= (double)decimal.MinValue && dbl <= (double)decimal.MaxValue:
                result = (decimal)dbl;
                return true;
            case float flt when !float.IsNaN(flt) && !float.IsInfinity(flt):
                result = (decimal)flt;
                return true;
            case string str when decimal.TryParse(str, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed):
                result = parsed;
                return true;
            default:
                result = 0m;
                return false;
        }
    }
}
