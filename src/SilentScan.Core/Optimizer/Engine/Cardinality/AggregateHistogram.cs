using System.Globalization;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed record AggregateRequest(
    int Kind,
    bool Distinct,
    double InputRows,
    double Groups,
    AggregateKeyType Type,
    bool IntegralArgument,
    bool WideBounds);

internal static class AggregateHistogram
{
    private const double CardEpsilon = 0.01;
    private const double BinomialRowLimit = 100.0;
    private const double NormalSigmas = 5.0;
    private const double NormalMargin = 4.0;
    private const double NormalSteps = 200.0;
    private const double Half = 0.5;
    private const double AlmostOne = 0.9999999;
    private const int InternalSumOrZeroKind = 8;
    private const int InternalCountKind = 29;

    public static bool NeedsArgumentHistogram(int kind) => kind is not (AggregateKinds.Count or AggregateKinds.CountBig or InternalCountKind);

    public static WalkHistogram? Create(AggregateRequest request, WalkHistogram? input)
    {
        ArgumentNullException.ThrowIfNull(request);
        var counting = !NeedsArgumentHistogram(request.Kind);
        if (input is null && !counting)
        {
            return null;
        }

        var groups = request.Groups;
        if (groups == 0.0)
        {
            return new Builder(request.Type).Build();
        }

        if ((groups == 1.0 && request.InputRows == 0.0) || (input is not null && NonNullRows(input) <= 0.0))
        {
            return Empty(request);
        }

        if (input is not null && request.Distinct)
        {
            input = input.Grouped(request.InputRows, groups);
        }

        if (!counting && groups == request.InputRows)
        {
            return input;
        }

        return request.Kind switch
        {
            AggregateKinds.Min => Minimum(request, input!),
            AggregateKinds.Max => Maximum(request, input!),
            AggregateKinds.Sum or InternalSumOrZeroKind => Sum(request, input!),
            AggregateKinds.Average => Average(request, input!),
            AggregateKinds.Count or AggregateKinds.CountBig or InternalCountKind => Count(request),
            _ => null,
        };
    }

    private static double Clamp(double value) => EngineHistogramJoinWalk.Clamp(value);

    private static double NonNullRows(WalkHistogram input) => Clamp(input.TotalRows - input.NullRows);

    private static WalkHistogram? Empty(AggregateRequest request)
    {
        var builder = new Builder(request.Type);
        switch (request.Kind)
        {
            case AggregateKinds.Min or AggregateKinds.Max or AggregateKinds.Sum or AggregateKinds.Average:
                builder.Nulls(request.Groups);
                return builder.Build();
            case AggregateKinds.Count or AggregateKinds.CountBig or InternalSumOrZeroKind or InternalCountKind:
                return builder.ConvertedValue(0.0, request.Groups) ? builder.Build() : null;
            default:
                return builder.Build();
        }
    }

    private static WalkHistogram? Count(AggregateRequest request)
    {
        var rows = request.InputRows;
        var groups = request.Groups;
        var mean = Clamp(rows / groups);
        var variance = Clamp(mean * Math.Max(0.0, Clamp(Clamp(groups - 1.0) / groups)));
        var excess = Clamp(rows - groups);
        var most = Clamp(Clamp(1.0 + rows) - groups);
        if (variance > 0.0 && Clamp(most - 1.0) > BinomialRowLimit)
        {
            return Normal(request, new NormalShape(mean, variance, 1.0, most, true, false));
        }

        var builder = new Builder(request.Type);
        if (variance == 0.0 || groups < 2.0 || CardClose(rows, groups))
        {
            return builder.ConvertedValue(mean, 1.0) ? builder.Build() : null;
        }

        var steps = Math.Max(1L, (long)Math.Min(excess, long.MaxValue));
        var probability = Clamp(Math.Pow(Clamp(1.0 - Clamp(1.0 / groups)), excess));
        if (!builder.ConvertedValue(1.0, Clamp(probability * groups)))
        {
            return null;
        }

        var cumulative = Math.Min(1.0, probability);
        for (var k = 1L; k <= steps; k++)
        {
            probability = k == steps
                ? Clamp(1.0 - cumulative)
                : Clamp(Clamp(Clamp(Clamp(excess - k) / k) / Clamp(groups - 1.0)) * probability);
            if (request.Type.Convert((double)(k + 1)) is not { } key)
            {
                return null;
            }

            builder.Step(key, Clamp(probability * groups), 1.0);
            cumulative = Math.Min(1.0, Clamp(probability + cumulative));
        }

        return builder.Build();
    }

    private static bool CardClose(double left, double right)
    {
        var larger = Math.Max(left, right);
        return larger < CardEpsilon || Clamp(Math.Min(left, right) / larger) >= 1.0 - CardEpsilon;
    }

    private readonly record struct NormalShape(double Mean, double Variance, double Minimum, double Maximum, bool Integral, bool Truncating);

    private static WalkHistogram? Normal(AggregateRequest request, NormalShape shape)
    {
        var (mean, variance, minimum, maximum, integral, truncating) = shape;
        var type = request.Type;
        if (type.Low > mean || mean > type.High)
        {
            return null;
        }

        var sigma = Clamp(Math.Sqrt(variance));
        var rounding = truncating ? 0.0 : Half;
        var centre = Math.Floor(Clamp(mean + rounding));
        if (integral)
        {
            minimum = Math.Floor(minimum);
            maximum = Math.Ceiling(maximum);
        }

        var low = Math.Max(Clamp(mean - Clamp(sigma * NormalSigmas)), minimum);
        if (integral)
        {
            low = Math.Max(Math.Min(Math.Floor(Clamp(low + rounding)), Clamp(centre - NormalMargin)), minimum);
        }

        low = Math.Max(low, type.Low);
        var high = Math.Min(Clamp(Clamp(sigma * NormalSigmas) + mean), maximum);
        if (integral)
        {
            high = Math.Min(Math.Max(Math.Floor(Clamp(high + rounding)), Clamp(centre + NormalMargin)), maximum);
        }

        high = Math.Min(high, type.High);
        var width = Math.Max(0.0, Clamp(high - low));
        var groups = request.Groups;
        var builder = new Builder(type);
        if (groups == 1.0 || variance == 0.0)
        {
            var only = integral ? Math.Floor(Clamp(mean + rounding)) : mean;
            return builder.ConvertedValue(only, 1.0) ? builder.Build() : null;
        }

        var offset = integral ? (truncating ? AlmostOne : Half) : 0.0;
        if (type.Convert(low) is not { } lowKey)
        {
            return null;
        }

        var cumulative = NormalCdf(mean, variance, Clamp(low + offset));
        var pending = new PendingSteps(builder);
        if (integral)
        {
            builder.Value(lowKey, Clamp(cumulative * groups));
        }
        else
        {
            pending.Append(lowKey, Clamp(cumulative * groups), Clamp(cumulative * groups));
        }

        var lower = request.WideBounds ? minimum : low;
        var upper = request.WideBounds ? maximum : high;
        var previous = low;
        var stride = Clamp(width / NormalSteps);
        for (var i = 1; i <= (int)NormalSteps; i++)
        {
            var point = Clamp(Clamp(i * stride) + low);
            if (integral)
            {
                point = Math.Floor(Clamp(point + rounding));
            }

            if (lower > point)
            {
                point = integral ? Math.Ceiling(minimum) : minimum;
            }
            else if (point > upper)
            {
                point = integral ? Math.Floor(maximum) : maximum;
                if (point == previous)
                {
                    break;
                }
            }

            if (point == previous)
            {
                continue;
            }

            var next = NormalCdf(mean, variance, Clamp(point + offset));
            var share = Math.Min(1.0, Math.Max(0.0, Clamp(next - cumulative)));
            if (share == 0.0 && next == 1.0)
            {
                break;
            }

            if (type.Convert(point) is not { } key)
            {
                return null;
            }

            var rows = Clamp(groups * share);
            if (integral)
            {
                builder.Step(key, rows, Math.Min(Clamp(point - previous), rows));
            }
            else
            {
                pending.Append(key, rows, rows);
            }

            previous = point;
            cumulative = next;
        }

        pending.Finish();
        return builder.Build();
    }

    internal static double NormalCdf(double mean, double variance, double point)
    {
        var sigma = Clamp(Math.Sqrt(variance));
        var z = Clamp(Clamp(point - mean) / sigma);
        var negative = z < 0.0;
        var a = negative ? -z : z;
        var t = Clamp(a * 0.000005383) + 0.0000488906;
        t = Clamp(a * t) + 0.0000380036;
        t = Clamp(a * t) + 0.0032776263;
        t = Clamp(a * t) + 0.0211410061;
        t = Clamp(a * t) + 0.049867347;
        t = Clamp(Clamp(a * t) + 1.0);
        var power = Math.Pow(t, -16.0);
        if (double.IsNaN(power) || double.IsInfinity(power))
        {
            power = 0.0;
        }

        var tail = Clamp(power * Half);
        return negative ? tail : Clamp(1.0 - tail);
    }

    private static (double Mean, double Variance, double Minimum, double Maximum) Moments(WalkHistogram input)
    {
        var nonNull = NonNullRows(input);
        var minimum = ToDouble(input.MinKey);
        var firstShare = Clamp(Clamp(input.MinDensity * input.MinDistinct) / nonNull);
        var mean = Clamp(firstShare * minimum);
        var previous = minimum;
        foreach (var step in input.Steps)
        {
            var key = ToDouble(step.Key);
            mean = Clamp(mean + Clamp(Clamp(Clamp(key + previous) / 2.0) * Clamp(step.Rows / nonNull)));
            previous = key;
        }

        var maximum = input.Steps.Length == 0 ? minimum : ToDouble(input.Steps[^1].Key);
        if (minimum > mean)
        {
            mean = minimum;
        }
        else if (mean > maximum)
        {
            mean = maximum;
        }

        var variance = Clamp(firstShare * Clamp(Clamp(minimum - mean) * Clamp(minimum - mean)));
        previous = minimum;
        var previousKey = input.MinKey;
        foreach (var step in input.Steps)
        {
            var key = ToDouble(step.Key);
            double? spread = null;
            if (key > previous)
            {
                var difference = Math.Max(0.0, Clamp(Cubic(key, mean) - Cubic(previous, mean)));
                spread = Clamp(difference / Clamp(key - previous));
            }
            else if (step.Key.CompareTo(previousKey) > 0 && key == previous)
            {
                spread = Clamp(Clamp(key - mean) * Clamp(key - mean));
            }

            if (spread is { } value)
            {
                variance = Clamp(variance + Clamp(value * Clamp(step.Rows / nonNull)));
            }

            previous = key;
            previousKey = step.Key;
        }

        return (mean, variance, minimum, maximum);
    }

    private static double Cubic(double point, double mean) =>
        Clamp(point * Clamp(Clamp(point * Clamp(Clamp(point * (1.0 / 3.0)) - mean)) + Clamp(mean * mean)));

    private static WalkHistogram? Sum(AggregateRequest request, WalkHistogram input)
    {
        var (mean, variance, minimum, maximum) = Moments(input);
        var rows = request.InputRows;
        var groups = request.Groups;
        var total = Clamp(Clamp(rows / groups) * mean);
        var spread = Clamp(Clamp(Clamp(variance / groups) * rows) + Clamp(Clamp(rows - groups) * Clamp(Clamp(mean / groups) * mean)));
        var whole = Clamp(mean * rows);
        return Normal(
            request,
            new NormalShape(total, Math.Max(0.0, spread), Math.Min(minimum, whole), Math.Max(whole, maximum), request.IntegralArgument, false));
    }

    private static WalkHistogram? Average(AggregateRequest request, WalkHistogram input)
    {
        var (mean, variance, minimum, maximum) = Moments(input);
        var excess = Clamp(request.InputRows - request.Groups);
        if (excess >= 1.0)
        {
            var ratio = Clamp(excess / request.Groups);
            var factor = Clamp(Clamp(1.0 - Math.Exp(-ratio)) / ratio);
            variance = Math.Max(0.0, Clamp(factor * variance));
        }

        return Normal(request, new NormalShape(mean, variance, minimum, maximum, request.IntegralArgument, true));
    }

    private static WalkHistogram? Minimum(AggregateRequest request, WalkHistogram input)
    {
        var builder = new Builder(request.Type);
        var nonNull = NonNullRows(input);
        var groups = request.Groups;
        if (request.Type.Convert(input.MinKey.Value) is not { } first)
        {
            return null;
        }

        if (groups == 1.0 || nonNull == 0.0)
        {
            builder.Value(first, 1.0);
            return builder.Build();
        }

        var extra = Clamp(Clamp(request.InputRows - groups) / groups);
        var cumulative = Math.Min(nonNull, Clamp(input.MinDensity * input.MinDistinct));
        var above = Above(extra, cumulative, nonNull);
        builder.Value(first, Clamp(Math.Max(0.0, Clamp(1.0 - above)) * groups));
        foreach (var step in input.Steps)
        {
            var rows = 0.0;
            var distinct = 1.0;
            if (step.Rows > 0.0)
            {
                cumulative = Math.Min(nonNull, Clamp(step.Rows + cumulative));
                var next = Above(extra, cumulative, nonNull);
                rows = Clamp(Math.Max(0.0, Clamp(above - next)) * groups);
                distinct = Distinct(step, Clamp(Clamp(step.Rows / nonNull) * request.InputRows), rows);
                above = next;
            }

            if (request.Type.Convert(step.Key.Value) is not { } key)
            {
                return null;
            }

            builder.Step(key, rows, distinct);
        }

        return builder.Build();
    }

    private static double Above(double extra, double cumulative, double nonNull)
    {
        var below = Math.Min(Clamp(cumulative / nonNull), 1.0);
        var rest = Math.Max(0.0, Clamp(Clamp(nonNull - cumulative) / nonNull));
        return Math.Min(Clamp(Math.Exp(Clamp(-extra * below)) * rest), 1.0);
    }

    private static WalkHistogram? Maximum(AggregateRequest request, WalkHistogram input)
    {
        var builder = new Builder(request.Type);
        var nonNull = NonNullRows(input);
        var groups = request.Groups;
        if (groups == 1.0 || nonNull == 0.0)
        {
            if (request.Type.Convert(input.LastKey.Value) is not { } only)
            {
                return null;
            }

            builder.Value(only, 1.0);
            return builder.Build();
        }

        if (request.Type.Convert(input.MinKey.Value) is not { } first)
        {
            return null;
        }

        var extra = Clamp(Clamp(request.InputRows - groups) / groups);
        var none = Clamp(Math.Exp(-extra));
        var cumulative = Math.Min(nonNull, Clamp(input.MinDensity * input.MinDistinct));
        var upTo = UpTo(extra, cumulative, nonNull);
        builder.Value(first, Clamp(Math.Max(0.0, Clamp(upTo - none)) * groups));
        foreach (var step in input.Steps)
        {
            var rows = 0.0;
            var distinct = 1.0;
            if (step.Rows > 0.0)
            {
                cumulative = Math.Min(nonNull, Clamp(step.Rows + cumulative));
                var next = UpTo(extra, cumulative, nonNull);
                rows = Clamp(Math.Max(0.0, Clamp(next - upTo)) * groups);
                distinct = Distinct(step, Clamp(Clamp(step.Rows / nonNull) * request.InputRows), rows);
                upTo = next;
            }

            if (request.Type.Convert(step.Key.Value) is not { } key)
            {
                return null;
            }

            builder.Step(key, rows, distinct);
        }

        return builder.Build();
    }

    private static double UpTo(double extra, double cumulative, double nonNull)
    {
        var below = Math.Min(Clamp(cumulative / nonNull), 1.0);
        var rest = Math.Max(0.0, Clamp(1.0 - below));
        return Math.Min(Clamp(Math.Exp(Clamp(-extra * rest)) * below), 1.0);
    }

    private static double Distinct(WalkStep step, double scaled, double rows)
    {
        var sample = Math.Min(scaled, rows);
        var frequency = step.Distinct > 0.0 ? Clamp(step.Rows / step.Distinct) : 0.0;
        if (!(frequency > 1.0 && sample > 1.0))
        {
            return rows;
        }

        var distinct = CardUtilSql12.CardDistinctMunged(scaled, step.Distinct, frequency, sample);
        return distinct == 0.0 ? 1.0 : distinct;
    }

    private static double ToDouble(WalkKey key) => Convert.ToDouble(key.Value, CultureInfo.InvariantCulture);

    private sealed class Builder(AggregateKeyType type)
    {
        private readonly List<WalkStep> _steps = [];
        private WalkKey _minKey = new(type.Integral ? (object)0L : 0m, 0);
        private double _minDensity;
        private double _minDistinct;
        private double _nullDensity;
        private double _nullDistinct;

        public bool HasValue { get; private set; }

        public void Nulls(double rows)
        {
            (_nullDensity, _nullDistinct) = rows < 1.0 ? (1.0, rows) : (rows, 1.0);
        }

        public void Value(object key, double rows)
        {
            HasValue = true;
            _minKey = new WalkKey(key, 0);
            (_minDensity, _minDistinct) = rows < 1.0 ? (1.0, rows) : (rows, 1.0);
        }

        public bool ConvertedValue(double value, double rows)
        {
            if (type.Convert(value) is not { } key)
            {
                return false;
            }

            Value(key, rows);
            return true;
        }

        public void Step(object key, double rows, double distinct)
        {
            _steps.Add(new WalkStep(new WalkKey(key, 0), rows, distinct, distinct));
        }

        public WalkHistogram Build() => new(
            _minKey,
            _minDensity,
            _minDistinct,
            _minDistinct,
            [.. _steps],
            _nullDensity,
            _nullDistinct,
            _nullDistinct,
            WalkKeyKind.Numeric,
            type.Integral);
    }

    private sealed class PendingSteps(Builder builder)
    {
        private object? _key;
        private double _rows;
        private double _distinct;

        public void Append(object key, double rows, double distinct)
        {
            if (_key is null)
            {
                (_key, _rows, _distinct) = (key, rows, distinct);
                return;
            }

            if (HistogramEvaluator.CompareKeys(_key, key) < 0)
            {
                Flush();
                (_key, _rows, _distinct) = (key, rows, distinct);
                return;
            }

            _rows = Clamp(rows + _rows);
            _distinct = Clamp(_distinct + distinct);
        }

        public void Finish()
        {
            if (_key is not null)
            {
                Flush();
                _key = null;
            }
        }

        private void Flush()
        {
            if (!builder.HasValue)
            {
                builder.Value(_key!, _rows);
            }
            else
            {
                builder.Step(_key!, _rows, _distinct);
            }
        }
    }
}
