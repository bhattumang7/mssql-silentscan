using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class CatalogTableTraitsTests
{
    private static CatalogTable Table(string name, CatalogTableKind kind = CatalogTableKind.Table, bool memory = false) =>
        new("dbo", name, kind, [], [], "t.sql", 1, IsMemoryOptimized: memory);

    private static DatabaseCatalog CatalogWithPair()
    {
        var catalog = new DatabaseCatalog();
        catalog.AddTemporalTablePair(new TemporalTablePair("dbo.cur", "dbo.hst"));
        return catalog;
    }

    [Fact]
    public void ACurrentTableOfAPairIsSystemTemporalAndItsHistoryTableIsNot()
    {
        var catalog = CatalogWithPair();

        var current = CatalogTableTraits.For(catalog, Table("cur"));
        var history = CatalogTableTraits.For(catalog, Table("hst"));

        Assert.True(TableObjectKinds.IsSystemTemporal(current));
        Assert.False(TableObjectKinds.IsTemporalHistory(current));
        Assert.True(TableObjectKinds.IsTemporalHistory(history));
        Assert.False(TableObjectKinds.IsSystemTemporal(history));
    }

    [Fact]
    public void ATemporaryTableOrAViewIsNeverTemporalAndAMemoryOptimizedTableIsMarked()
    {
        var catalog = CatalogWithPair();

        Assert.False(TableObjectKinds.IsSystemTemporal(CatalogTableTraits.For(catalog, Table("cur", CatalogTableKind.TemporaryTable))));
        Assert.True(TableObjectKinds.IsView(CatalogTableTraits.For(catalog, Table("v", CatalogTableKind.IndexedView))));
        Assert.True(TableObjectKinds.IsMemoryOptimized(CatalogTableTraits.For(catalog, Table("m", memory: true))));
        Assert.False(TableObjectKinds.IsMemoryOptimized(CatalogTableTraits.For(catalog, Table("m"))));
    }
}
