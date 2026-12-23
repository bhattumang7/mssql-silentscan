namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed partial class WalkHistogram
{
    private const int NullPosition = -1;

    private const int MinimumPosition = 0;

    public WalkHistogram Grouped(double inputCard, double groupCard)
    {
        if (TotalRows <= 0.0)
        {
            return this;
        }

        var scale = EngineHistogramJoinWalk.Clamp(inputCard / TotalRows);
        var candidates = new PriorityQueue<int, double>();
        var excess = 0.0;

        var nulls = NullDistinct > 0.0
            ? ScaleValue(NullDensity, NullDistinct, NullDistinctUpper, scale)
            : (Density: NullDensity, Distinct: NullDistinct, Upper: NullDistinctUpper);
        if (NullDistinct > 0.0)
        {
            Register(NullPosition, nulls.Density, EngineHistogramJoinWalk.Clamp(nulls.Density * nulls.Distinct));
        }

        var minimum = MinDistinct > 0.0
            ? ScaleValue(MinDensity, MinDistinct, MinDistinctUpper, scale)
            : (Density: MinDensity, Distinct: MinDistinct, Upper: MinDistinctUpper);
        if (MinDistinct > 0.0)
        {
            Register(MinimumPosition, minimum.Density, EngineHistogramJoinWalk.Clamp(minimum.Density * minimum.Distinct));
        }

        var steps = new WalkStep[Steps.Length];
        for (var index = 0; index < Steps.Length; index++)
        {
            var step = Steps[index];
            var rows = EngineHistogramJoinWalk.Clamp(scale * step.Rows);
            steps[index] = new WalkStep(step.Key, rows, step.Distinct, step.DistinctUpper > 0.0 ? step.DistinctUpper : step.Distinct);
            Register(index + 1, step.Distinct > 0.0 ? EngineHistogramJoinWalk.Clamp(rows / step.Distinct) : 0.0, rows);
        }

        var total = EngineHistogramJoinWalk.Clamp(groupCard - EngineHistogramJoinWalk.Clamp(inputCard - excess));
        var factor = ScalingFactor(total, excess);
        while (factor < 1.0 && candidates.TryDequeue(out var position, out _))
        {
            var (rows, distinct) = position switch
            {
                NullPosition => (EngineHistogramJoinWalk.Clamp(nulls.Distinct * nulls.Density), nulls.Distinct),
                MinimumPosition => (EngineHistogramJoinWalk.Clamp(minimum.Distinct * minimum.Density), minimum.Distinct),
                _ => (steps[position - 1].Rows, steps[position - 1].Distinct),
            };
            var target = EngineHistogramJoinWalk.Clamp(factor * rows);
            var limited = distinct > target;
            if (limited)
            {
                target = distinct;
            }

            excess = EngineHistogramJoinWalk.Clamp(excess - rows);
            total = EngineHistogramJoinWalk.Clamp(total - target);
            if (limited)
            {
                factor = ScalingFactor(total, excess);
            }

            var density = distinct > 0.0 ? EngineHistogramJoinWalk.Clamp(target / distinct) : 0.0;
            switch (position)
            {
                case NullPosition:
                    nulls.Density = density;
                    break;
                case MinimumPosition:
                    minimum.Density = density;
                    break;
                default:
                    steps[position - 1] = steps[position - 1] with { Rows = target };
                    break;
            }
        }

        return new WalkHistogram(
            MinKey,
            minimum.Density,
            minimum.Distinct,
            minimum.Upper,
            steps,
            nulls.Density,
            nulls.Distinct,
            nulls.Upper,
            Kind,
            Discrete);

        void Register(int position, double density, double rows)
        {
            if (density > 1.0)
            {
                candidates.Enqueue(position, density);
                excess = EngineHistogramJoinWalk.Clamp(excess + rows);
            }
        }
    }

    private static double ScalingFactor(double total, double excess)
    {
        if (total <= 0.0)
        {
            return 0.0;
        }

        return excess <= 0.0 ? 1.0 : EngineHistogramJoinWalk.Clamp(total / excess);
    }

    private static (double Density, double Distinct, double Upper) ScaleValue(double density, double distinct, double upper, double scale)
    {
        var scaled = EngineHistogramJoinWalk.Clamp(density * scale);
        return scaled < 1.0
            ? (1.0, EngineHistogramJoinWalk.Clamp(distinct * scaled), EngineHistogramJoinWalk.Clamp(upper * scaled))
            : (scaled, distinct, upper);
    }
}
