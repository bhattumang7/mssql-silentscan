using SilentScan.Core.Catalog;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed record PspBoundaries(double Low, double High);

internal static class ParameterSensitiveSkew
{
    public const double SkewThreshold = 100000.0;

    public const int PredicateLimit = 3;

    private const double LowFrequencyLimit = 100.0;

    private const double DispatcherRowFraction = 0.9;

    public static double MaxMinRatio(IReadOnlyList<CatalogHistogramStep> steps, bool legacyEstimator)
    {
        var pointValues = 0;
        var maxEqual = 0.0;
        var minEqual = (double)long.MaxValue;
        var maxAverage = 0.0;
        var minAverage = (double)long.MaxValue;
        foreach (var step in steps)
        {
            if (legacyEstimator ? step.EqualRows != 0.0 : step.RangeHighKey is not null || step.EqualRows > 0.0)
            {
                pointValues++;
                maxEqual = Math.Max(maxEqual, step.EqualRows);
                minEqual = Math.Min(minEqual, step.EqualRows);
            }

            if (step.RangeRows != 0.0)
            {
                var average = step.AverageRangeRows;
                maxAverage = Math.Max(maxAverage, average);
                minAverage = Math.Min(minAverage, average);
            }
        }

        if (pointValues == 1)
        {
            return maxEqual;
        }

        if (minEqual == 0.0 || minAverage == 0.0)
        {
            return 1.0;
        }

        return Math.Clamp(Math.Max(maxEqual, maxAverage) / Math.Min(minEqual, minAverage), double.MinValue, double.MaxValue);
    }

    public static double? DispatcherFrequency(IReadOnlyList<CatalogHistogramStep> steps)
    {
        var nullRows = steps.Where(step => step.RangeHighKey is null).Sum(step => step.EqualRows);
        var entries = new List<(double Frequency, double Rows)> { (nullRows, nullRows) };
        var total = 0.0;
        foreach (var step in steps.Where(step => step.RangeHighKey is not null))
        {
            entries.Add((step.EqualRows, step.EqualRows));
            entries.Add((step.AverageRangeRows, step.RangeRows));
            total += step.EqualRows + step.RangeRows;
        }

        var target = total * DispatcherRowFraction;
        var accumulated = 0.0;
        foreach (var (frequency, rows) in entries.OrderBy(entry => entry.Frequency))
        {
            accumulated += rows;
            if (accumulated >= target)
            {
                return frequency;
            }
        }

        return null;
    }

    public static PspBoundaries Boundaries(double frequency)
    {
        var low = PowerOfTenBelow(LowFrequencyLimit);
        var high = PowerOfTenBelow(frequency);
        return new PspBoundaries(low, low < high ? high : low * 10.0);
    }

    private static double PowerOfTenBelow(double value) => Math.Pow(10.0, Math.Floor(Math.Log10(value)));
}
