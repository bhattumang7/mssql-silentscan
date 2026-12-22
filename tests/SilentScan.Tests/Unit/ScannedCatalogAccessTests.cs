using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Unit;

public sealed class ScannedCatalogAccessTests
{
    private const string Script = """
        CREATE TABLE dbo.t (id int IDENTITY NOT NULL CONSTRAINT pk PRIMARY KEY CLUSTERED, name varchar(10) NULL);
        GO
        CREATE TABLE dbo.p (id int NOT NULL, s datetime2 GENERATED ALWAYS AS ROW START NOT NULL, e datetime2 GENERATED ALWAYS AS ROW END NOT NULL, PERIOD FOR SYSTEM_TIME (s, e));
        GO
        CREATE TABLE sales.o (id int NOT NULL);
        GO
        CREATE SYNONYM dbo.alias FOR dbo.t;
        """;

    private static ScannedCatalogAccess Access(string? database = "db")
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("script.sql", Script)], "SQL_Latin1_General_CP1_CI_AS");
        catalog.CurrentDatabaseName = database;
        return new ScannedCatalogAccess(catalog);
    }

    private static TableBinding Attach(ScannedCatalogAccess access, string name)
    {
        var table = new TableBinding();
        CatalogObjectAttach.Attach(table, access, access.FindObject(name), false, _ => 0);
        return table;
    }

    [Theory]
    [InlineData(true, "INSERT", false, false, "dbo.t", (byte)0)]
    [InlineData(true, "INSERT", true, false, "dbo.t", (byte)2)]
    [InlineData(true, "INSERT", false, true, "dbo.t", (byte)4)]
    [InlineData(true, "INSERT", true, true, "dbo.t", (byte)6)]
    [InlineData(false, "INSERT", false, false, "dbo.t", null)]
    [InlineData(true, "UPDATE", false, false, "dbo.t", null)]
    [InlineData(true, "INSERT", false, false, "sales.o", null)]
    public void TheInsteadOfInsertTriggerOfAScannedTableCarriesItsFlags(
        bool insteadOf, string action, bool disabled, bool notForReplication, string parent, byte? flags)
    {
        var access = Access();
        access.Catalog.AddTriggerEvent(new CatalogTriggerEvent("dbo.tr", parent, action, insteadOf, disabled, false, false, "dbo.tr", 0, notForReplication));

        Assert.Equal(flags, access.FindObject("dbo.t")!.Relation!.InsteadOfInsertTriggerFlags);
    }

    [Fact]
    public void AScannedTableAttachesAndBinds()
    {
        var access = Access();
        var table = Attach(access, "dbo.t");
        Assert.Equal((TableObjectKinds.UserTable, "db.dbo.t", 1u, 2u), (table.TypeCode, table.FullName, table.OwnerId, table.ColumnCount));
        Assert.False(table.IsMemoryOptimized);
        Assert.Same(access.FindObject("dbo.t"), table.Version.Refresh(access));

        var binder = new TableMetadataBinderTests.Binder();
        var errors = new BindErrors();
        binder.Bind(table, new QueryBindState(), new TableBindSession(), errors);
        Assert.Empty(errors.Raised);
        Assert.Equal(["columns", "register"], binder.Calls);
    }

    [Fact]
    public void ColumnNamesAndTypesComeFromTheScannedTable()
    {
        var access = Access();
        var table = Attach(access, "dbo.t");
        var found = ColumnNameLookup.Find((int)table.ObjectId, 2, (int)table.DatabaseId, access, () => access, true);
        Assert.Equal((true, "name", TdsTypeCode.VarChar, (ushort)10), (found.Found, found.Name, found.Type.Xvt, found.Type.Length));
        Assert.False(ColumnNameLookup.Find((int)table.ObjectId, 3, (int)table.DatabaseId, access, () => access, true).Found);
        Assert.Equal(1, table.Found!.Relation!.IdentityColumn!.Ordinal + 1);
    }

    [Fact]
    public void ASynonymAttachesWithoutARelation()
    {
        var table = Attach(Access(), "dbo.alias");
        Assert.Equal((TableObjectKinds.Synonym, 0u), (table.TypeCode, table.ColumnCount));
    }

    [Theory]
    [InlineData("dbo.p", "generated")]
    [InlineData("sales.o", "owner for schema sales")]
    public void AValueTheCatalogLacksIsNamed(string name, string missing)
    {
        var error = Assert.Throws<NotSupportedException>(() => Attach(Access(), name));
        Assert.Contains(missing, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnknownDatabaseNameIsNamed() =>
        Assert.Contains("database name", Assert.Throws<NotSupportedException>(() => Attach(Access(null), "dbo.t")).Message, StringComparison.Ordinal);
}
