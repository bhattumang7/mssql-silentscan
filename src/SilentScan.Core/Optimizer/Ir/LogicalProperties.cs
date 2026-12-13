using SilentScan.Core.Catalog;

namespace SilentScan.Core.Optimizer.Ir;

public sealed record LogicalProperties(
    ColRefSet OutputCols,
    ColRefSet OuterRefs,
    ColRefSet NotNullCols,
    IReadOnlyList<ColRefSet> UniqueKeys,
    ColRefEquivalenceClasses EquivalenceClasses,
    long? MaxCardinality,
    IReadOnlyList<CatalogTable> Tables)
{
    public bool HasUniqueKey(ColRefSet cols)
    {
        if (MaxCardinality is <= 1)
        {
            return true;
        }

        return UniqueKeys.Any(key => IsKeyCovered(key, cols, EquivalenceClasses));
    }

    internal static bool IsKeyCovered(ColRefSet key, ColRefSet cols, ColRefEquivalenceClasses eqClasses)
    {
        if (key.IsSubsetOf(cols))
        {
            return true;
        }

        var colList = cols.ToList();
        return !key.ToList().Exists(k => !cols.Contains(k) && !colList.Exists(c => eqClasses.AreEquivalent(k, c)));
    }
}
