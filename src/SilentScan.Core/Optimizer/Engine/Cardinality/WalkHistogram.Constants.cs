namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed partial class WalkHistogram
{
    public static WalkHistogram FromConstants(double nullCount, IEnumerable<object> values, WalkKeyKind kind, bool discrete)
    {
        ArgumentNullException.ThrowIfNull(values);
        var sorted = values.Select(value => new WalkKey(value, 0)).Order().ToList();
        var groups = new List<(WalkKey Key, double Count)>();
        foreach (var key in sorted)
        {
            if (groups.Count > 0 && groups[^1].Key.CompareTo(key) == 0)
            {
                groups[^1] = (groups[^1].Key, EngineHistogramJoinWalk.Clamp(groups[^1].Count + 1.0));
                continue;
            }

            groups.Add((key, 1.0));
        }

        var nulls = nullCount > 0.0 ? ValueStats(nullCount, 1.0) : default;
        var minimum = groups.Count > 0 ? ValueStats(groups[0].Count, 1.0) : default;
        return new WalkHistogram(
            groups.Count > 0 ? groups[0].Key : new WalkKey(0, 0),
            minimum.Density,
            minimum.Distinct,
            minimum.Distinct,
            groups.Skip(1).Select(group => new WalkStep(group.Key, group.Count, 1.0, 1.0)).ToArray(),
            nulls.Density,
            nulls.Distinct,
            nulls.Distinct,
            kind,
            discrete);
    }

    public WalkHistogram PointPredicate()
    {
        if (!(TotalDistinctUpper > 1.0) || TotalRows <= 0.0)
        {
            return this;
        }

        var probability = EngineHistogramJoinWalk.Clamp(1.0 / TotalDistinct);
        probability = probability < 1.0 ? probability : 1.0;
        var nullDistinct = EngineHistogramJoinWalk.Clamp(probability * NullDistinct);
        var minDistinct = EngineHistogramJoinWalk.Clamp(probability * MinDistinct);
        var steps = Steps.Select(step =>
        {
            var distinct = EngineHistogramJoinWalk.Clamp(probability * step.Distinct);
            return new WalkStep(step.Key, EngineHistogramJoinWalk.Clamp(probability * step.Rows), distinct, distinct);
        }).ToArray();
        var nulls = ValueStats(NullDensity, nullDistinct);
        var minimum = ValueStats(MinDensity, minDistinct);
        return new WalkHistogram(
            MinKey,
            minimum.Density,
            minimum.Distinct,
            minimum.Distinct,
            steps,
            nulls.Density,
            nulls.Distinct,
            nulls.Distinct,
            Kind,
            Discrete);
    }

    private static (double Density, double Distinct) ValueStats(double density, double distinct) =>
        density < 1.0 && distinct > 0.0
            ? (1.0, EngineHistogramJoinWalk.Clamp(density * distinct))
            : (density, distinct);
}
