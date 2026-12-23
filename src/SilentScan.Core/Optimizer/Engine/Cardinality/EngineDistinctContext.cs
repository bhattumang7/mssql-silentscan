using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed class EngineDistinctContext
{
    private const int ZeroJoinRowsCompatibilityLevel = 160;

    private readonly List<(IReadOnlySet<ColRefId> Leaf, double Selectivity)> entries = [];

    public EngineDistinctContext Copy()
    {
        var copy = new EngineDistinctContext();
        copy.entries.AddRange(entries);
        return copy;
    }

    public void AddSelectivity(IReadOnlySet<ColRefId> leaf, double selectivity) => entries.Add((leaf, selectivity));

    public void AddJoinRowShare(IEnumerable<IReadOnlySet<ColRefId>> childLeaves, double joinRows, double childRows, int compatibilityLevel)
    {
        var applies = joinRows > 0.0 || (joinRows == 0.0 && compatibilityLevel >= ZeroJoinRowsCompatibilityLevel);
        if (applies && childRows > joinRows)
        {
            AddSelectivity(childLeaves.SelectMany(static leaf => leaf).ToHashSet(), EngineHistogramJoinWalk.Clamp(joinRows / childRows));
        }
    }

    public double Selectivity(ColRefId column) =>
        entries.Aggregate(1.0, (product, entry) => entry.Leaf.Contains(column) ? EngineHistogramJoinWalk.Clamp(product * entry.Selectivity) : product);

    public double Product() =>
        entries.Aggregate(1.0, static (product, entry) => EngineHistogramJoinWalk.Clamp(product * entry.Selectivity));

    public double IntersectingSelectivity(IEnumerable<ColRefId> columns)
    {
        var asked = columns.ToHashSet();
        return entries.Aggregate(1.0, (product, entry) => entry.Leaf.Overlaps(asked) ? EngineHistogramJoinWalk.Clamp(product * entry.Selectivity) : product);
    }

    public static double LeafMungeProbability(double contextSelectivity, double intervalSelectivity) =>
        intervalSelectivity > 0.0 ? Math.Min(EngineHistogramJoinWalk.Clamp(contextSelectivity / intervalSelectivity), 1.0) : 1.0;
}
