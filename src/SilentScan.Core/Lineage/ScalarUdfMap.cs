using SilentScan.Core.Catalog;

namespace SilentScan.Core.Lineage;

public static class ScalarUdfMap
{
    public static ScalarUdfViewDictionary Build(
        IReadOnlyList<ViewDefinition> views, DatabaseCatalog catalog, Func<ScalarUdfInfo, bool>? isInlined = null) =>
        new(views, catalog, isInlined ?? (static _ => false));
}
