using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Catalog;

public sealed class DatabaseCatalogTests
{
    [Fact]
    public void Find_NoDefaultCollationKnown_TreatsDifferentlyCasedNamesAsTheSameObject()
    {
        var catalog = new DatabaseCatalog();
        catalog.AddOrReplace(new CatalogTable("dbo", "Customers", CatalogTableKind.Table, [], [], "test.sql", 1));

        Assert.NotNull(catalog.Find("dbo.customers"));
    }

    [Fact]
    public void Find_CaseSensitiveDefaultCollation_KeepsDifferentlyCasedNamesAsDistinctObjects()
    {
        var catalog = new DatabaseCatalog { DefaultCollation = new Collation("SQL_Latin1_General_CP1_CS_AS") };
        var upper = new CatalogTable("dbo", "Customers", CatalogTableKind.Table, [], [], "test.sql", 1);
        var lower = new CatalogTable("dbo", "customers", CatalogTableKind.Table, [], [], "test.sql", 2);
        catalog.AddOrReplace(upper);
        catalog.AddOrReplace(lower);

        Assert.Same(upper, catalog.Find("dbo.Customers"));
        Assert.Same(lower, catalog.Find("dbo.customers"));
    }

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

        Assert.NotNull(catalog.Find("sampledb.dbo.Orders"));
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

    [Fact]
    public void Find_TempTableUnderCaseSensitiveTempdbButCaseInsensitiveDatabase_KeepsDifferentlyCasedTempNamesDistinct()
    {
        var catalog = new DatabaseCatalog
        {
            DefaultCollation = new Collation("SQL_Latin1_General_CP1_CI_AS"),
            TempdbCollation = new Collation("SQL_Latin1_General_CP1_CS_AS"),
        };
        var upper = new CatalogTable(null, "#Foo", CatalogTableKind.TemporaryTable, [], [], "test.sql", 1);
        var lower = new CatalogTable(null, "#foo", CatalogTableKind.TemporaryTable, [], [], "test.sql", 2);
        catalog.AddOrReplace(upper, scope: "dbo.MyProc");
        catalog.AddOrReplace(lower, scope: "dbo.MyProc");

        Assert.Same(upper, catalog.Find("#Foo", scope: "dbo.MyProc"));
        Assert.Same(lower, catalog.Find("#foo", scope: "dbo.MyProc"));
    }

    [Fact]
    public void Find_RegularTableUnderCaseSensitiveTempdbButCaseInsensitiveDatabase_StillFoldsCase()
    {
        var catalog = new DatabaseCatalog
        {
            DefaultCollation = new Collation("SQL_Latin1_General_CP1_CI_AS"),
            TempdbCollation = new Collation("SQL_Latin1_General_CP1_CS_AS"),
        };
        catalog.AddOrReplace(new CatalogTable("dbo", "Customers", CatalogTableKind.Table, [], [], "test.sql", 1));

        Assert.NotNull(catalog.Find("dbo.customers"));
    }
}
