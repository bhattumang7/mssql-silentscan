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
        foreach (var key in UniqueKeys)
        {
            if (key.IsSubsetOf(cols))
            {
                return true;
            }
        }

        return false;
    }
}
