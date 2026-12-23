using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal readonly record struct LegacyAggregateStep(double Value, double RangeRows, double EqualRows, double AverageRangeRows);

internal sealed record LegacyAggregateRequest(int Kind, bool Distinct, double InputRows, double Groups, bool IntegralInput);

internal static class LegacyAggregateHistogram
{
    private const int CountDistinctKind = 5;
    private const int SumDistinctKind = 7;
    private const int AccumulateKind = 8;
    private const int AccumulateDistinctKind = 9;
    private const int AverageDistinctKind = 11;
    private const int CountStarBigKind = 29;
    private const int CountDistinctBigKind = 37;

    private const double CopyRatio = 0.9;
    private const double CardEpsilon = 0.01;
    private const double BinomialRowLimit = 100.0;
    private const double NormalSigmas = 5.0;
    private const double NormalMargin = 4.0;
    private const double NormalStride = 198.0;
    private const int NormalPoints = 198;
    private const double Half = 0.5;
    private const double AlmostOne = 0.9999999;
    private const double LinearRatio = 0.1;
    private const double SmallestNormal = 2.2250738585072014E-308;

    public static LegacyHistogramWalk? Create(LegacyAggregateRequest request, LegacyHistogramWalk? input)
    {
        ArgumentNullException.ThrowIfNull(request);
        var kind = request.Kind;
        var groups = request.Groups;
        var counting = IsCount(kind);
        if (groups == 0.0)
        {
            return LegacyHistogramWalk.NullConstant(1.0);
        }

        if (groups == 1.0 && request.InputRows == 0.0)
        {
            return counting
                ? LegacyHistogramWalk.FromAggregate(0.0, [new LegacyAggregateStep(0.0, 0.0, 1.0, 1.0)], true)
                : LegacyHistogramWalk.NullConstant(1.0);
        }

        if (input is not null)
        {
            if (request.Distinct)
            {
                input = Distinct(input, request.InputRows);
            }

            if (Clamp(groups / request.InputRows) >= CopyRatio && !counting)
            {
                return input;
            }
        }

        return kind switch
        {
            AggregateKinds.Min => Minimum(request, input),
            AggregateKinds.Max => Maximum(request, input),
            AggregateKinds.Count or AggregateKinds.CountBig or CountStarBigKind => Count(request.InputRows, groups, 0.0),
            CountDistinctKind or CountDistinctBigKind => input is null
                ? null
                : Count(request.InputRows, groups, CardDistinct(input, request.InputRows)),
            AggregateKinds.Sum or AccumulateKind => Sum(request, input, false),
            SumDistinctKind or AccumulateDistinctKind => Sum(request, input, true),
            AggregateKinds.Average or AverageDistinctKind => Average(request, input),
            _ => null,
        };
    }

    public static double DistinctCount(LegacyHistogramWalk input, double card)
    {
        ArgumentNullException.ThrowIfNull(input);
        var total = input.TotalRows;
        if (card == 0.0 || total == 0.0)
        {
            return card;
        }

        if (input.StepCount == 0)
        {
            var nullRows = Math.Min(input.NullRows, Clamp(total / card));
            return nullRows == input.NullRows ? card : Clamp(Clamp(nullRows / total) * card);
        }

        return Clamp(Math.Min(1.0, Clamp(Distinct(input, card).TotalRows / total)) * card);
    }

    private static double Exponential(double exponent)
    {
        if (exponent < Math.Log(SmallestNormal))
        {
            return 0.0;
        }

        return exponent > Math.Log(double.MaxValue) ? double.MaxValue : Math.Exp(exponent);
    }

    private static bool IsCount(int kind) => kind is AggregateKinds.Count
        or CountDistinctKind
        or CountStarBigKind
        or AggregateKinds.CountBig
        or CountDistinctBigKind;

    private static double Clamp(double value) => EngineHistogramJoinWalk.Clamp(value);

    private static LegacyHistogramWalk Distinct(LegacyHistogramWalk input, double card)
    {
        var scale = card == 0.0 ? 0.0 : Clamp(input.TotalRows / card);
        var total = input.TotalRows;
        var steps = input.AggregateSteps()
            .Select(step =>
            {
                var range = 0.0;
                if (step.RangeRows > 0.0)
                {
                    var distinct = Math.Max(1.0, Math.Min(Clamp(Clamp(step.RangeRows / total) * card), step.AverageRangeRows));
                    range = Clamp(step.RangeRows / distinct);
                }

                return step with { RangeRows = range, EqualRows = Math.Min(step.EqualRows, scale), AverageRangeRows = 1.0 };
            })
            .ToList();
        return input.Rerowed(steps, Math.Min(scale, input.NullRows));
    }

    internal static double CardDistinct(LegacyHistogramWalk input, double card)
    {
        var total = input.TotalRows;
        var sum = 0.0;
        foreach (var step in input.AggregateSteps())
        {
            if (step.RangeRows > 0.0)
            {
                var distinct = Math.Max(1.0, Math.Min(step.AverageRangeRows, Clamp(Clamp(step.RangeRows / total) * card)));
                sum = Clamp(sum + Clamp(step.RangeRows / distinct));
            }

            if (step.EqualRows > 0.0)
            {
                sum = Clamp(sum + Math.Min(step.EqualRows, card == 0.0 ? 0.0 : Clamp(total / card)));
            }
        }

        var result = total == 0.0 ? 1.0 : Math.Max(1.0, Clamp(Clamp(card * sum) / total));
        return Math.Min(result, card);
    }

    private static LegacyHistogramWalk? Count(double rows, double groups, double distinctValues)
    {
        var mean = Clamp(rows / groups);
        var variance = Math.Max(0.0, Clamp(mean * Math.Max(0.0, Clamp(Clamp(groups - 1.0) / groups))));
        var largest = Clamp(Clamp(1.0 + rows) - groups);
        if (variance > 0.0 && (distinctValues > 0.0 || largest - 1.0 > BinomialRowLimit))
        {
            return Normal(new NormalShape(mean, variance, 1.0, largest, groups, true, false, distinctValues, 1.0, 1.0));
        }

        if (variance == 0.0 || groups < 2.0 || CardClose(rows, groups))
        {
            return LegacyHistogramWalk.FromAggregate(mean, [new LegacyAggregateStep(mean, 0.0, 1.0, 1.0)], true);
        }

        var excess = Clamp(rows - groups);
        var count = Math.Max(1L, (long)Math.Max(0.0, excess));
        var probability = Clamp(Math.Pow(Clamp(1.0 - Clamp(1.0 / groups)), excess));
        var steps = new List<LegacyAggregateStep> { new(1.0, 0.0, probability, 1.0) };
        for (var k = 1L; k < count; k++)
        {
            probability = Clamp(Clamp(Clamp(Clamp(excess - k) / k) / Clamp(groups - 1.0)) * probability);
            steps.Add(new LegacyAggregateStep(k + 1, 0.0, probability, 1.0));
        }

        return LegacyHistogramWalk.FromAggregate(1.0, steps, true).Compacted(groups);
    }

    private static bool CardClose(double left, double right)
    {
        var larger = Math.Max(left, right);
        return larger < CardEpsilon || Clamp(Math.Min(left, right) / larger) >= 1.0 - CardEpsilon;
    }

    private readonly record struct NormalShape(
        double Mean,
        double Variance,
        double Minimum,
        double Maximum,
        double Groups,
        bool Integral,
        bool Truncating,
        double DistinctValues,
        double ValuesPerDraw,
        double Scale);

    private static LegacyHistogramWalk Normal(NormalShape shape)
    {
        var (mean, variance, minimum, maximum, groups, integral, truncating, distinctValues, _, _) = shape;
        var sigma = Clamp(Math.Sqrt(variance));
        var rounding = truncating ? 0.0 : Half;
        var centre = Math.Floor(Clamp(mean + rounding));
        if (integral)
        {
            minimum = Math.Floor(minimum);
            maximum = Math.Ceiling(maximum);
        }

        if (groups == 1.0 || variance == 0.0)
        {
            var only = integral ? Math.Floor(Clamp(mean + rounding)) : mean;
            return LegacyHistogramWalk.FromAggregate(only, [new LegacyAggregateStep(only, 0.0, 1.0, 1.0)], integral);
        }

        var low = Math.Max(Clamp(mean - Clamp(sigma * NormalSigmas)), minimum);
        var high = Math.Min(Clamp(Clamp(sigma * NormalSigmas) + mean), maximum);
        if (integral)
        {
            low = Math.Max(Math.Min(Math.Floor(Clamp(low + rounding)), Clamp(centre - NormalMargin)), minimum);
            high = Math.Min(Math.Max(Math.Floor(Clamp(high + rounding)), Clamp(centre + NormalMargin)), maximum);
        }

        var width = Math.Max(0.0, Clamp(high - low));
        var offset = integral ? (truncating ? AlmostOne : Half) : 0.0;
        var cumulative = AggregateHistogram.NormalCdf(mean, variance, minimum);
        var stride = Clamp(width / NormalStride);
        var previous = minimum;
        var steps = new List<LegacyAggregateStep>(NormalPoints + 1);
        for (var i = 0; i <= NormalPoints; i++)
        {
            var point = Clamp(Clamp(i * stride) + low);
            if (integral)
            {
                point = Math.Floor(Clamp(point + rounding));
            }

            if (minimum > point)
            {
                point = integral ? Math.Ceiling(minimum) : minimum;
            }
            else if (point > maximum)
            {
                point = integral ? Math.Floor(maximum) : maximum;
                if (point == previous)
                {
                    break;
                }
            }

            if (steps.Count > 0 && point == previous)
            {
                continue;
            }

            var next = AggregateHistogram.NormalCdf(mean, variance, Clamp(point + offset));
            var share = Math.Min(1.0, Math.Max(0.0, Clamp(next - cumulative)));
            cumulative = next;
            if (share == 0.0 && next == 1.0)
            {
                break;
            }

            if (distinctValues > 0.0)
            {
                point = DistinctSum(point, shape);
                if (integral)
                {
                    point = Math.Floor(Clamp(point + rounding));
                }

                if (minimum > point)
                {
                    point = integral ? Math.Ceiling(minimum) : minimum;
                }
                else if (point > maximum)
                {
                    point = integral ? Math.Floor(maximum) : maximum;
                }

                if (steps.Count > 0 && point == previous)
                {
                    steps[^1] = steps[^1] with { EqualRows = Clamp(steps[^1].EqualRows + share) };
                    continue;
                }
            }

            steps.Add(Split(point, previous, share, groups, integral));
            previous = point;
        }

        if (integral)
        {
            UpdateDensityForIntegers(steps, minimum, groups);
        }

        return LegacyHistogramWalk.FromAggregate(minimum, steps, integral).Compacted(groups);
    }

    private static LegacyAggregateStep Split(double point, double previous, double share, double groups, bool integral)
    {
        if (point == previous)
        {
            return new LegacyAggregateStep(point, 0.0, share, 1.0);
        }

        if (!integral)
        {
            return new LegacyAggregateStep(point, share, 0.0, 1.0);
        }

        if (CardClose(Clamp(point - previous), 1.0))
        {
            return new LegacyAggregateStep(point, 0.0, share, 1.0);
        }

        var average = Math.Max(1.0, Clamp(Clamp(share * groups) / Clamp(point - previous)));
        var perValue = Clamp(average / groups);
        return new LegacyAggregateStep(point, Math.Max(0.0, Clamp(share - perValue)), Math.Min(share, perValue), average);
    }

    private static double DistinctSum(double value, NormalShape shape)
    {
        var drawn = Clamp(value / shape.ValuesPerDraw);
        var distinct = shape.DistinctValues;
        double result;
        if (Clamp(drawn * LinearRatio) > distinct)
        {
            result = distinct;
        }
        else if (Clamp(distinct * LinearRatio) > drawn)
        {
            result = drawn;
        }
        else
        {
            var seen = Clamp((1.0 - Math.Pow(Clamp(1.0 - Clamp(1.0 / distinct)), drawn)) * distinct);
            result = Math.Min(seen, 1.0);
        }

        return Clamp(result * shape.Scale);
    }

    private static void UpdateDensityForIntegers(List<LegacyAggregateStep> steps, double minimum, double groups)
    {
        var total = steps.Aggregate(0.0, static (sum, step) => sum + (step.EqualRows + step.RangeRows));
        if (total == 0.0)
        {
            return;
        }

        var previous = minimum;
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (step.RangeRows > 0.0)
            {
                var perValue = Clamp(Clamp(Clamp(step.RangeRows / total) * groups) / Math.Max(Clamp(Clamp(step.Value - previous) - 1.0), 1.0));
                if (perValue > 1.0)
                {
                    steps[i] = step with { AverageRangeRows = perValue };
                }
            }

            previous = step.Value;
        }
    }

    private static bool HasDistribution(LegacyHistogramWalk? input) =>
        input is { StepCount: > 0 } && input.TotalRows != 0.0;

    private static (double Mean, double Variance, double Minimum, double Maximum) Moments(LegacyHistogramWalk input)
    {
        var nonNull = Clamp(input.TotalRows - input.NullRows);
        var steps = input.AggregateSteps();
        var minimum = input.Minimum;
        var maximum = minimum;
        var mean = 0.0;
        var previous = minimum;
        foreach (var step in steps)
        {
            maximum = step.Value;
            mean = Clamp(mean + Clamp(Clamp(step.RangeRows / nonNull) * Clamp(Clamp(step.Value + previous) / 2.0)));
            mean = Clamp(mean + Clamp(Clamp(step.EqualRows / nonNull) * step.Value));
            previous = step.Value;
        }

        mean = minimum > mean ? minimum : Math.Min(mean, maximum);
        var variance = 0.0;
        previous = minimum;
        foreach (var step in steps)
        {
            if (step.Value > previous && step.RangeRows > 0.0)
            {
                var difference = Math.Max(0.0, Clamp(Cubic(step.Value, mean) - Cubic(previous, mean)));
                variance = Clamp(variance + Clamp(Clamp(difference / Clamp(step.Value - previous)) * Clamp(step.RangeRows / nonNull)));
            }

            var distance = Clamp(step.Value - mean);
            variance = Clamp(variance + Clamp(Clamp(distance * distance) * Clamp(step.EqualRows / nonNull)));
            previous = step.Value;
        }

        return (mean, variance, minimum, maximum);
    }

    private static double Cubic(double point, double mean) =>
        Clamp(point * Clamp(Clamp(point * Clamp(Clamp(point * (1.0 / 3.0)) - mean)) + Clamp(mean * mean)));

    private static bool CanSummarize(LegacyHistogramWalk? input) =>
        input is not null && HasDistribution(input) && input.HasNumericKeys && input.TotalRows != input.NullRows;

    private static LegacyHistogramWalk? Sum(LegacyAggregateRequest request, LegacyHistogramWalk? input, bool distinct)
    {
        if (input is null || !CanSummarize(input))
        {
            return null;
        }

        var (mean, variance, minimum, maximum) = Moments(input);
        var rows = request.InputRows;
        var groups = request.Groups;
        var total = Clamp(Clamp(rows / groups) * mean);
        var spread = Clamp(Clamp(Clamp(variance / groups) * rows) + Clamp(Clamp(rows - groups) * Clamp(Clamp(mean / groups) * mean)));
        var whole = Clamp(mean * rows);
        return Normal(new NormalShape(
            total,
            Math.Max(0.0, spread),
            Math.Min(minimum, whole),
            Math.Max(maximum, whole),
            groups,
            request.IntegralInput,
            false,
            distinct ? CardDistinct(input, rows) : 0.0,
            mean,
            mean));
    }

    private static LegacyHistogramWalk? Average(LegacyAggregateRequest request, LegacyHistogramWalk? input)
    {
        if (input is null || !CanSummarize(input))
        {
            return null;
        }

        var (mean, variance, minimum, maximum) = Moments(input);
        var rows = request.InputRows;
        var groups = request.Groups;
        var excess = Clamp(rows - groups);
        if (excess >= 1.0)
        {
            var ratio = Clamp(excess / groups);
            var factor = Clamp(Clamp(1.0 - Math.Exp(-ratio)) / ratio);
            variance = Math.Max(0.0, Clamp(factor * variance));
        }

        var total = Clamp(Clamp(rows / groups) * mean);
        return Normal(new NormalShape(
            mean,
            variance,
            Math.Min(minimum, total),
            Math.Max(maximum, total),
            groups,
            request.IntegralInput,
            true,
            0.0,
            mean,
            mean));
    }

    private static LegacyHistogramWalk? Minimum(LegacyAggregateRequest request, LegacyHistogramWalk? input)
    {
        if (input is null || !HasDistribution(input))
        {
            return null;
        }

        var total = input.TotalRows;
        var nonNull = Clamp(total - input.NullRows);
        var groups = request.Groups;
        if (groups == 1.0 || nonNull == 0.0)
        {
            return input.SingleValue(false);
        }

        var extra = Clamp(Clamp(request.InputRows - groups) / groups);
        var previous = 1.0;
        var cumulative = 0.0;
        double Above()
        {
            var below = Math.Min(Clamp(cumulative / nonNull), 1.0);
            var rest = Math.Max(0.0, Clamp(Clamp(nonNull - cumulative) / nonNull));
            return Math.Min(Clamp(Exponential(Clamp(-extra * below)) * rest), 1.0);
        }

        var rows = new List<LegacyAggregateStep>();
        foreach (var step in input.AggregateSteps())
        {
            var range = 0.0;
            var equal = 0.0;
            var average = 1.0;
            if (step.RangeRows > 0.0)
            {
                cumulative = Math.Min(nonNull, Clamp(cumulative + step.RangeRows));
                var next = Above();
                range = Math.Max(0.0, Clamp(previous - next));
                average = UpdatedDensity(step, Clamp(Clamp(step.RangeRows / total) * request.InputRows), Clamp(range * groups));
                previous = next;
            }

            if (step.EqualRows > 0.0)
            {
                cumulative = Clamp(cumulative + step.EqualRows);
                var next = Above();
                equal = Math.Max(0.0, Clamp(previous - next));
                previous = next;
            }

            rows.Add(new LegacyAggregateStep(step.Value, range, equal, average));
        }

        return input.Rerowed(rows, 0.0).Compacted(groups);
    }

    private static double UpdatedDensity(LegacyAggregateStep step, double stepRows, double output)
    {
        var sample = Math.Min(stepRows, output);
        return step.AverageRangeRows > 1.0 && sample > 1.0
            ? LegacyHistogramWalk.UpdatedAverage(stepRows, step.AverageRangeRows, Clamp(sample / stepRows))
            : 1.0;
    }

    private static LegacyHistogramWalk? Maximum(LegacyAggregateRequest request, LegacyHistogramWalk? input)
    {
        if (input is null || !HasDistribution(input))
        {
            return null;
        }

        var nonNull = Clamp(input.TotalRows - input.NullRows);
        var groups = request.Groups;
        if (groups == 1.0 || nonNull == 0.0)
        {
            return input.SingleValue(true);
        }

        var extra = Clamp(Clamp(request.InputRows - groups) / groups);
        var previous = Exponential(-extra);
        var current = 0.0;
        var cumulative = 0.0;
        double UpTo()
        {
            var below = Math.Min(Clamp(cumulative / nonNull), 1.0);
            var rest = Math.Max(0.0, Clamp(1.0 - below));
            return Math.Min(Clamp(Exponential(Clamp(-extra * rest)) * below), 1.0);
        }

        var rows = new List<LegacyAggregateStep>();
        foreach (var step in input.AggregateSteps())
        {
            var range = 0.0;
            var equal = 0.0;
            if (step.RangeRows > 0.0)
            {
                cumulative = Math.Min(nonNull, Clamp(cumulative + step.RangeRows));
                current = UpTo();
                range = Math.Max(0.0, Clamp(current - previous));
                previous = current;
            }

            if (step.EqualRows > 0.0)
            {
                cumulative = Clamp(cumulative + step.EqualRows);
                current = UpTo();
                equal = Math.Max(0.0, Clamp(current - previous));
            }

            previous = current;
            rows.Add(new LegacyAggregateStep(step.Value, range, equal, 1.0));
        }

        return input.Rerowed(rows, 0.0).Compacted(groups);
    }
}
