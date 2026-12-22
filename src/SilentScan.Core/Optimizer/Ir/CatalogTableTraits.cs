using SilentScan.Core.Catalog;

namespace SilentScan.Core.Optimizer.Ir;

public static class CatalogTableTraits
{
    private const int PresentMarker = 1;

    public static TableObjectTraits For(DatabaseCatalog catalog, CatalogTable table)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(table);
        var typeCode = table.Kind switch
        {
            CatalogTableKind.IndexedView => TableObjectKinds.View,
            CatalogTableKind.TableType => TableObjectKinds.TableType,
            CatalogTableKind.ClrTableValuedFunction => TableObjectKinds.ClrFunction,
            _ => TableObjectKinds.UserTable,
        };
        var persistent = table.Kind == CatalogTableKind.Table;
        var isCurrent = persistent && catalog.TemporalTablePairs.Any(pair => Matches(pair.CurrentTableQualifiedName, table));
        var isHistory = persistent && catalog.TemporalTablePairs.Any(pair => Matches(pair.HistoryTableQualifiedName, table));
        return new TableObjectTraits(
            typeCode,
            false,
            table.IsMemoryOptimized,
            isHistory && !isCurrent ? PresentMarker : 0,
            isCurrent ? PresentMarker : 0,
            isCurrent ? PresentMarker : 0,
            false)
        {
            SystemHistoryTableId = isCurrent ? PresentMarker : 0,
        };
    }

    private static bool Matches(string qualifiedName, CatalogTable table) =>
        string.Equals(qualifiedName, table.QualifiedName, StringComparison.OrdinalIgnoreCase);
}
