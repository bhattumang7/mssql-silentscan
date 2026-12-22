using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Catalog;

public sealed class ScannedIndex(CatalogIndex index) : ICatalogIndex
{
    private const int ClusteredIndexId = 1;

    public int IndexId =>
        index.IndexId
        ?? (index.IsClustered ? ClusteredIndexId : throw new NotSupportedException($"The scanned catalog has no index id for {index.Name}."));

    public IndexDescriptor Describe() =>
        throw new NotSupportedException($"The scanned catalog has no stored index descriptor for {index.Name}.");
}
