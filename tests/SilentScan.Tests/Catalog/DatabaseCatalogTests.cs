using SilentScan.Core.Catalog;
using SilentScan.Core.Common;

namespace SilentScan.Tests.Catalog;

public sealed class DatabaseCatalogTests
{
    [Fact]
    public void Find_ThreePartNameSelfReferencingTheScannedDatabase_ResolvesTheSameTableAsTheBareName()
    {

        var catalog = new DatabaseCatalog { CurrentDatabaseName = "SampleDb" };
        catalog.AddOrReplace(new CatalogTable("dbo", "Agencies", CatalogTableKind.Table, [], [], "test.sql", 1));

        var bare = catalog.Find("dbo.Agencies");
        var selfQualified = catalog.Find("SampleDb.dbo.Agencies");

        Assert.NotNull(bare);
        Assert.Same(bare, selfQualified);
    }

    [Fact]
    public void Find_ThreePartNameSelfReferenceIsCaseInsensitive()
    {
        var catalog = new DatabaseCatalog { CurrentDatabaseName = "SampleDb" };
        catalog.AddOrReplace(new CatalogTable("dbo", "Orders", CatalogTableKind.Table, [], [], "test.sql", 1));

        Assert.NotNull(catalog.Find("SampleDb.dbo.Orders"));
    }

    [Fact]
    public void Find_ThreePartNameReferencingAGenuinelyDifferentDatabase_StaysUnresolved()
    {

        var catalog = new DatabaseCatalog { CurrentDatabaseName = "SampleDb" };
        catalog.AddOrReplace(new CatalogTable("dbo", "Agencies", CatalogTableKind.Table, [], [], "test.sql", 1));

        Assert.Null(catalog.Find("OtherDirectory.dbo.Agencies"));
    }

    [Fact]
    public void Find_ThreePartNameWithNoCurrentDatabaseNameKnown_StaysUnresolved()
    {

        var catalog = new DatabaseCatalog();
        catalog.AddOrReplace(new CatalogTable("dbo", "Agencies", CatalogTableKind.Table, [], [], "test.sql", 1));

        Assert.Null(catalog.Find("AnyDatabase.dbo.Agencies"));
    }
}
