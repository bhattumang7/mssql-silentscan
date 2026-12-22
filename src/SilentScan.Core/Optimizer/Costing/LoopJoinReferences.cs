using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Costing;

public static class LoopJoinReferences
{
    public static void FindReboundHere(ColRefSet innerOuterReferences, ColRefSet outerOutputColumns, ICollection<int> references)
    {
        ArgumentNullException.ThrowIfNull(references);
        foreach (var column in innerOuterReferences.Intersect(outerOutputColumns).ToList())
        {
            references.Add(column.Value);
        }
    }
}
