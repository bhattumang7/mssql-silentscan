using SilentScan.Core.Optimizer.Engine.Cardinality;

namespace SilentScan.Core.Optimizer.Ir;

internal sealed record IntervalForCE(bool IsNullable, IReadOnlyList<IntervalElement>? Bounds);

internal sealed class IntervalCollectionForCE
{
    public Dictionary<ColRefId, IntervalForCE> Columns { get; } = [];

    public bool IsContradiction { get; set; }
}

public sealed partial class ConstraintProperty
{
    internal IntervalCollectionForCE TranslateIntervalsForCardinality(ColRefEquivalenceClasses equivalences)
    {
        ArgumentNullException.ThrowIfNull(equivalences);

        var result = new IntervalCollectionForCE();
        if (IsContradiction)
        {
            result.IsContradiction = true;
            return result;
        }

        var sets = equivalences.Classes.Select(c => c.ToList()).ToList();
        var singles = _domains.Where(d => HasInterval(d.Value)).Select(d => d.Key)
            .Union(_comparisons.Keys)
            .Where(column => !sets.Any(s => s.Contains(column)))
            .ToList();
        sets.AddRange(singles.Select(column => new List<ColRefId> { column }));

        foreach (var members in sets)
        {
            var domain = ClassDomain(members);
            var bounds = HasInterval(domain) && domain.Intervals.Count > 0 ? Bounds(domain) : null;
            if (!domain.AllowsNull && bounds is null)
            {
                result.IsContradiction = true;
            }

            var interval = new IntervalForCE(domain.AllowsNull, bounds);
            foreach (var column in members)
            {
                result.Columns[column] = interval;
            }
        }

        return result;
    }

    private static List<IntervalElement> Bounds(ConstraintDomain domain)
    {
        var result = new List<IntervalElement>();
        foreach (var interval in domain.Intervals)
        {
            if (!interval.Low.IsNegativeInfinity)
            {
                result.Add(new IntervalElement(
                    BoundValue(interval.Low),
                    interval.Low.IsInclusive ? EngineHistogramIntervalFilter.GreaterThanOrEqual : EngineHistogramIntervalFilter.GreaterThan));
            }

            if (!interval.High.IsPositiveInfinity)
            {
                result.Add(new IntervalElement(
                    BoundValue(interval.High),
                    interval.High.IsInclusive ? EngineHistogramIntervalFilter.LessThanOrEqual : EngineHistogramIntervalFilter.LessThan));
            }
        }

        return result;
    }

    private static object BoundValue(ConstraintBound bound) =>
        bound.NumericValue is { } number ? number : bound.StringValue!;
}
