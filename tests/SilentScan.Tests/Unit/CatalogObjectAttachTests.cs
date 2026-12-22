using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public class CatalogObjectAttachTests
{
    private static TableBinding Attach(FakeObject? found, FakeAccess? access = null, bool skip = false, TableBinding? table = null)
    {
        table ??= new TableBinding();
        CatalogObjectAttach.Attach(table, access ?? new FakeAccess(), found, skip, _ => 77);
        return table;
    }

    [Fact]
    public void MissingObjectClearsState()
    {
        var table = Attach(null, table: new TableBinding { TypeCode = 1, DatabaseId = 2, XmlIndexInternal = true, FullName = "x" });
        Assert.Equal((0, 0u, false, null, -1L), (table.TypeCode, table.DatabaseId, table.XmlIndexInternal, table.FullName, table.OnlineVersion));
    }

    [Fact]
    public void FoundObjectCopiesIdentity()
    {
        var found = new FakeObject();
        var table = Attach(found);
        Assert.Equal((5u, 100u, TableObjectKinds.UserTable, "db.s.t"), (table.DatabaseId, table.ObjectId, table.TypeCode, table.FullName));
        Assert.Equal(new ObjectVersionReference(7, 5, 100, 3), table.Version);
        Assert.Null(Attach(found, skip: true).FullName);
    }

    [Theory]
    [InlineData(null, "s", "t")]
    [InlineData("db", "", "t")]
    [InlineData("db", "s", null)]
    public void FullNameNeedsAllParts(string? database, string? schema, string? name)
    {
        var access = new FakeAccess();
        access.Main.Name = database;
        access.Main.Schema = schema;
        var table = Attach(new FakeObject { Name = name }, access);
        Assert.Equal((null, false), (table.FullName, table.HasFullNameNode));
    }

    [Theory]
    [InlineData(TableObjectKinds.MultiStatementFunction, 4u, 9u, "module.s.t")]
    [InlineData((ushort)0x4e46, 4u, 9u, "module.s.t")]
    [InlineData(TableObjectKinds.MultiStatementFunction, 4u, 0u, "db.s.t")]
    [InlineData(TableObjectKinds.MultiStatementFunction, 1u, 9u, "db.s.t")]
    [InlineData(TableObjectKinds.UserTable, 4u, 9u, "db.s.t")]
    public void SystemFunctionUsesModuleDatabase(ushort type, uint schema, uint module, string expected)
    {
        var found = new FakeObject { SchemaId = schema, Header = FakeObject.HeaderOf(type) };
        Assert.Equal(expected, Attach(found, table: new TableBinding { ModuleDatabaseId = module }).FullName);
    }

    [Theory]
    [InlineData(42, 1u, 42)]
    [InlineData(-1, 5u, 1005)]
    [InlineData(-1, 4u, 4)]
    [InlineData(-1, 0u, -1)]
    public void OwnerComesFromPrincipalThenSchema(int principal, uint schema, int owner)
    {
        Assert.Equal(owner, CatalogObjectAttach.OwnerId(new FakeObject { PrincipalId = principal, SchemaId = schema }));
        var child = new FakeObject { PrincipalId = 1, Parent = new FakeObject { PrincipalId = principal, SchemaId = schema } };
        Assert.Equal(owner, CatalogObjectAttach.OwnerId(child));
    }

    [Theory]
    [InlineData(0xcau, true, false, false, false)]
    [InlineData(0xecu, false, true, false, false)]
    [InlineData(0xebu, false, false, true, false)]
    [InlineData(0xcfu, false, false, false, true)]
    [InlineData(0u, false, false, false, false)]
    public void InternalIndexKinds(uint kind, bool xml, bool selective, bool json, bool extended)
    {
        var table = Attach(new FakeObject { Relation = new FakeRelation { InternalTableKind = kind } });
        Assert.Equal((xml, selective, json, extended), (table.XmlIndexInternal, table.SelectiveXmlIndexInternal, table.JsonIndexInternal, table.ExtendedIndexInternal));
        Assert.False(Attach(new FakeObject { Relation = null }).XmlIndexInternal);
    }

    [Theory]
    [InlineData(8, 0u, 11u, 0u, 0u, false)]
    [InlineData(0x10, 9u, 0u, 0u, 0u, false)]
    [InlineData(0, 9u, 0u, 9u, 77u, false)]
    [InlineData(0, 0u, 0u, 0u, 0u, false)]
    [InlineData(2, 0u, 0u, 0u, 0u, true)]
    [InlineData(4, 0u, 0u, 0u, 0u, true)]
    public void RelationAttributesSelectIds(byte attribute, uint ledger, uint history, uint current, uint column, bool period)
    {
        var relation = new FakeRelation { Attributes = new(4, attribute), LedgerCurrentTableId = ledger };
        var table = Attach(new FakeObject { Relation = relation });
        Assert.Equal((history, current, column, period), (table.HistoryTableId, table.LedgerCurrentTableId, table.LedgerColumnId, table.HasPeriodBlock));
        Assert.Equal((13u, 12u, 3u, (byte)4), (table.GeneratedStartColumnId, table.GeneratedEndColumnId, table.ColumnCount, table.AttributeByte23));
    }

    [Theory]
    [InlineData(4, 0, 1, 0, 0, 0u, true)]
    [InlineData(4, 0, 1, 0x10, 0, 0u, false)]
    [InlineData(4, 0, 1, 0, 0, 1u, false)]
    [InlineData(0, 0, 1, 0, 0, 0u, false)]
    [InlineData(0, 0x20, 1, 0, 0, 0u, true)]
    [InlineData(4, 0, 2, 0, 0, 0u, true)]
    [InlineData(4, 0, 2, 0x10, 0, 0u, false)]
    [InlineData(4, 0, 2, 0, 4, 0u, false)]
    public void IndexedViewShape(byte expression, byte relationByte, int id, byte byte1, byte byte4, uint dword, bool expected)
    {
        var relation = new FakeRelation { Attributes = new(0, relationByte) };
        relation.Indexes.Add(new FakeIndex { IndexId = id, Descriptor = new(byte1, byte4, dword) });
        Assert.Equal(expected, CatalogObjectAttach.HasIndexedViewShape(relation, new FakeExpression { PropertyByte0 = expression }));
    }

    [Fact]
    public void IndexedViewScansLaterIndexesAndOnlyForViews()
    {
        var relation = new FakeRelation();
        relation.Indexes.Add(new FakeIndex { IndexId = 2, Descriptor = new(0x10, 0, 0) });
        relation.Indexes.Add(new FakeIndex { IndexId = 3, Descriptor = new(0, 0, 0) });
        Assert.True(CatalogObjectAttach.HasIndexedViewShape(relation, new FakeExpression()));
        Assert.False(CatalogObjectAttach.HasIndexedViewShape(new FakeRelation(), new FakeExpression()));
        var view = new FakeObject { Relation = relation, Header = FakeObject.HeaderOf(TableObjectKinds.View) };
        Assert.True(Attach(view).IndexedViewFlag);
        view.Header = FakeObject.HeaderOf(TableObjectKinds.View, 1);
        Assert.False(Attach(view).IndexedViewFlag);
    }
}
