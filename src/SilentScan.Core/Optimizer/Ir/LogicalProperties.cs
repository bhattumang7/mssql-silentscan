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

        foreach (var key in UniqueKeys)
        {
            if (IsKeyCovered(key, cols, EquivalenceClasses))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsKeyCovered(ColRefSet key, ColRefSet cols, ColRefEquivalenceClasses eqClasses)
    {
        if (key.IsSubsetOf(cols))
        {
            return true;
        }

        var colList = cols.ToList();
        foreach (var k in key.ToList())
        {
            if (!cols.Contains(k) && !colList.Exists(c => eqClasses.AreEquivalent(k, c)))
            {
                return false;
            }
        }

        return true;
    }
}
