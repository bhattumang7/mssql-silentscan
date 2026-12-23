using System.Globalization;
using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal readonly record struct ConcatInput(WalkHistogram Histogram, double Factor);

internal static class EngineHistogramConcat
{
    private const double DistinctCapMinimum = 1.0;

    public static WalkHistogram? Concat(List<ConcatInput> inputs, double scale, int compatibilityLevel)
    {
        var count = inputs.Count;
        if (count == 0 || inputs.Any(input => input.Histogram.Kind != inputs[0].Histogram.Kind
            || input.Histogram.Discrete != inputs[0].Histogram.Discrete))
        {
            return null;
        }

        var kind = inputs[0].Histogram.Kind;
        var discrete = inputs[0].Histogram.Discrete;
        var walkers = new EngineHistogramJoinWalk.Walker?[count];
        var values = new WalkKey?[count];
        for (var i = 0; i < count; i++)
        {
            var histogram = inputs[i].Histogram;
            if (histogram.MinDistinct <= 0.0 && histogram.Steps.Length == 0)
            {
                continue;
            }

            var walker = new EngineHistogramJoinWalk.Walker(histogram, HistogramWalkerKind.Linear);
            values[i] = histogram.MinKey;
            if (!walker.Start(histogram.MinKey, true))
            {
                return null;
            }

            walkers[i] = walker;
        }

        var nulls = ValueStats(
            inputs.Select(static input => (input.Histogram.NullDensity, input.Histogram.NullDistinct, input.Histogram.NullDistinctUpper)),
            scale);
        if (!(EngineHistogramJoinWalk.Clamp(nulls.Density * nulls.Distinct) > 0.0))
        {
            nulls = default;
        }

        if (Minimum(values) is not { } minimum)
        {
            return new WalkHistogram(inputs[0].Histogram.MinKey, 0.0, 0.0, 0.0, [], nulls.Density, nulls.Distinct, nulls.Upper, kind, discrete);
        }

        var started = new bool[count];
        for (var i = 0; i < count; i++)
        {
            started[i] = values[i] is { } value && value.CompareTo(minimum) == 0;
        }

        var head = ValueStats(
            Enumerable.Range(0, count)
                .Where(i => started[i])
                .Select(i => (inputs[i].Histogram.MinDensity, inputs[i].Histogram.MinDistinct, inputs[i].Histogram.MinDistinctUpper)),
            scale);
        for (var i = 0; i < count; i++)
        {
            if (started[i])
            {
                Move(walkers, values, i);
            }
        }

        var previous = 0.0;
        if (discrete && !TryDiscreteValue(minimum.Value, out previous))
        {
            return null;
        }

        var steps = new List<WalkStep>();
        var lastKey = minimum;
        var rows = new double[count];
        var distinct = new double[count];
        var weighted = new double[count];
        var upper = new double[count];
        while (Minimum(values) is { } next)
        {
            var current = 0.0;
            if (discrete && !TryDiscreteValue(next.Value, out current))
            {
                return null;
            }

            var total = 0.0;
            var anyUpper = false;
            var atBoundary = values.Select(value => value is { } key && key.CompareTo(next) == 0).ToArray();
            for (var i = 0; i < count; i++)
            {
                var stepRows = 0.0;
                var stepDistinct = 0.0;
                var stepUpper = 0.0;
                if (walkers[i] is { } walker && (started[i] || atBoundary[i]))
                {
                    if (started[i])
                    {
                        if (!walker.Advance(next, atBoundary[i], double.NaN))
                        {
                            return null;
                        }

                        (stepRows, stepDistinct, stepUpper) = walker.ExtractStepStats();
                    }
                    else
                    {
                        var (density, exists, _) = walker.ExtractValueStats();
                        stepRows = EngineHistogramJoinWalk.Clamp(density * exists);
                        stepDistinct = Math.Min(DistinctCapMinimum, stepRows);
                        stepUpper = stepDistinct;
                        started[i] = true;
                    }

                    Move(walkers, values, i);
                }

                total = EngineHistogramJoinWalk.Clamp(total + stepRows);
                rows[i] = stepRows;
                distinct[i] = stepDistinct;
                weighted[i] = EngineHistogramJoinWalk.Clamp(stepRows * inputs[i].Factor);
                upper[i] = stepUpper;
                anyUpper |= stepUpper > stepDistinct;
            }

            total = EngineHistogramJoinWalk.Clamp(total * scale);
            var outDistinct = DistinctUnionAll(rows, distinct);
            var outUpper = anyUpper ? DistinctUnionAll(weighted, upper) : outDistinct;
            double? cap = null;
            if (discrete)
            {
                cap = Math.Max(DistinctCapMinimum, EngineHistogramJoinWalk.Clamp(current - previous));
                previous = current;
            }
            else if (compatibilityLevel >= 160 && HistogramEvaluator.CompareKeys(next.Value, lastKey.Value) == 0)
            {
                cap = DistinctCapMinimum;
            }

            if (cap is { } limit)
            {
                outDistinct = Math.Min(outDistinct, limit);
                outUpper = Math.Min(outUpper, limit);
            }

            steps.Add(new WalkStep(next, total, outDistinct, outUpper));
            lastKey = next;
        }

        return new WalkHistogram(minimum, head.Density, head.Distinct, head.Upper, steps.ToArray(), nulls.Density, nulls.Distinct, nulls.Upper, kind, discrete);
    }

    internal static (double Density, double Distinct, double Upper) ValueStats(
        IEnumerable<(double Density, double Distinct, double Upper)> members,
        double scale)
    {
        var list = members.Where(static member => member.Distinct > 0.0 || member.Upper > 0.0).ToList();
        var absent = 1.0;
        var absentUpper = 1.0;
        foreach (var member in list)
        {
            if (member.Distinct >= 1.0)
            {
                absent = 0.0;
                absentUpper = 0.0;
                break;
            }

            absent = EngineHistogramJoinWalk.Clamp(absent * EngineHistogramJoinWalk.Clamp(1.0 - member.Distinct));
            absentUpper = EngineHistogramJoinWalk.Clamp(Math.Max(0.0, EngineHistogramJoinWalk.Clamp(1.0 - member.Upper)) * absentUpper);
        }

        var exists = EngineHistogramJoinWalk.Clamp(1.0 - absent);
        var existsUpper = EngineHistogramJoinWalk.Clamp(1.0 - absentUpper);
        var density = 0.0;
        if (exists > 0.0)
        {
            foreach (var member in list)
            {
                var share = Math.Min(EngineHistogramJoinWalk.Clamp(member.Distinct / exists), 1.0);
                density = EngineHistogramJoinWalk.Clamp(density + EngineHistogramJoinWalk.Clamp(share * member.Density));
            }
        }

        return (EngineHistogramJoinWalk.Clamp(density * scale), exists, existsUpper);
    }

    internal static double DistinctUnionAll(double[] rows, double[] distinct)
    {
        var sumRows = 0.0;
        var sumDistinct = 0.0;
        var largest = 0.0;
        for (var i = 0; i < rows.Length; i++)
        {
            largest = Math.Max(largest, distinct[i]);
            sumDistinct = EngineHistogramJoinWalk.Clamp(sumDistinct + distinct[i]);
            sumRows = EngineHistogramJoinWalk.Clamp(sumRows + rows[i]);
        }

        return sumRows > 0.0
            ? EngineHistogramJoinWalk.Clamp(EngineHistogramJoinWalk.Clamp(sumDistinct + largest) * 0.5)
            : 0.0;
    }

    private static void Move(EngineHistogramJoinWalk.Walker?[] walkers, WalkKey?[] values, int index)
    {
        if (walkers[index] is not { } walker || walker.Finished)
        {
            walkers[index] = null;
            values[index] = null;
            return;
        }

        values[index] = walker.NextKey;
    }

    private static WalkKey? Minimum(WalkKey?[] values)
    {
        WalkKey? minimum = null;
        foreach (var value in values)
        {
            if (value is { } key && (minimum is not { } best || key.CompareTo(best) < 0))
            {
                minimum = key;
            }
        }

        return minimum;
    }

    private static bool TryDiscreteValue(object value, out double result)
    {
        result = 0.0;
        if (value is not (byte or short or int or long or decimal))
        {
            return false;
        }

        result = Convert.ToDouble(value, CultureInfo.InvariantCulture);
        return true;
    }
}
