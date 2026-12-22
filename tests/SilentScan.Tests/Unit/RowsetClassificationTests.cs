using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public class RowsetClassificationTests
{
    private static TableBinding Table(ushort type, uint schema = 1) =>
        new() { TypeCode = type, Found = new FakeObject { SchemaId = schema, Header = FakeObject.HeaderOf(type) } };

    [Theory]
    [InlineData(1u, false, 0x100u)]
    [InlineData(4u, false, 0x100u)]
    [InlineData(0u, true, 0x100u)]
    [InlineData(0u, false, 0x100u)]
    public void RoutineFlagsByKind(uint kind, bool bulk, uint expected)
    {
        var table = Table(TableObjectKinds.UserTable);
        table.Kind = kind;
        table.BulkInsertTarget = bulk;
        var query = new QueryBindState();
        RowsetClassification.MarkRoutineRowset(table, query, () => false);
        Assert.Equal(expected, query.RoutineFlags);
    }

    [Theory]
    [InlineData(TableObjectKinds.View, 1u, false, 0u)]
    [InlineData(TableObjectKinds.View, 1u, true, 0x200u)]
    [InlineData(TableObjectKinds.View, 3u, false, 0x200u)]
    [InlineData(TableObjectKinds.InlineFunction, 4u, false, 0x200u)]
    [InlineData(TableObjectKinds.Synonym, 5u, false, 0u)]
    [InlineData(TableObjectKinds.ClrFunction, 2u, false, 0u)]
    [InlineData(TableObjectKinds.UserTable, 3u, false, 0x200u)]
    [InlineData(TableObjectKinds.UserTable, 4u, false, 0x200u)]
    [InlineData(TableObjectKinds.UserTable, 2u, false, 0x100u)]
    [InlineData(TableObjectKinds.UserTable, 5u, false, 0x100u)]
    public void RoutineFlagsBySchemaAndType(ushort type, uint schema, bool system, uint expected)
    {
        var query = new QueryBindState();
        RowsetClassification.MarkRoutineRowset(Table(type, schema), query, () => system);
        Assert.Equal(expected, query.RoutineFlags);
    }

    [Fact]
    public void RoutineFlagsInternalAndRemote()
    {
        var query = new QueryBindState();
        var table = Table(TableObjectKinds.UserTable);
        table.InternalRowset = true;
        RowsetClassification.MarkRoutineRowset(table, query, () => true);
        Assert.Equal(0u, query.RoutineFlags);
        table.InternalRowset = false;
        table.Remote = new FakeRemote();
        RowsetClassification.MarkRoutineRowset(table, query, () => true);
        Assert.Equal(0x400u, query.RoutineFlags);
    }

    [Theory]
    [InlineData(2u, 3)]
    [InlineData(3u, 6)]
    public void BlockReasonByProvider(uint provider, int reason)
    {
        var table = Table(TableObjectKinds.UserTable);
        table.ProviderKind = provider;
        var query = new QueryBindState();
        RowsetClassification.RecordViewBlockReason(table, query, (_, _) => false);
        Assert.Equal((reason, reason), (query.ViewBlockReason, query.SchemaBlockReason));
    }

    [Fact]
    public void BlockReasonInternalRowsetStoresName()
    {
        var table = Table(TableObjectKinds.UserTable);
        table.InternalRowset = true;
        table.DisplayName = "ab";
        var query = new QueryBindState();
        RowsetClassification.RecordViewBlockReason(table, query, (_, _) => false);
        table.DisplayName = "other";
        RowsetClassification.RecordViewBlockReason(table, query, (_, _) => false);
        Assert.Equal((7, 4, "ab"), (query.ViewBlockReason, query.ReasonNameBytes, query.ReasonName));
    }

    [Fact]
    public void BlockReasonHintSetsOnlyViewReason()
    {
        var table = Table(TableObjectKinds.UserTable);
        table.Hints = new TableHintState { EffectiveFlags = 1 };
        var query = new QueryBindState { ViewBlockReason = -1 };
        RowsetClassification.RecordViewBlockReason(table, query, (_, _) => false);
        Assert.Equal((0x28, -1), (query.ViewBlockReason, query.SchemaBlockReason));
    }

    [Fact]
    public void BlockReasonInternalTableBulkAndOpenXml()
    {
        var query = new QueryBindState();
        RowsetClassification.RecordViewBlockReason(Table(TableObjectKinds.InternalTable), query, (_, _) => false);
        Assert.Equal(8, query.ViewBlockReason);
        var bulk = Table(TableObjectKinds.UserTable);
        bulk.ProviderKind = 1;
        bulk.Remote = new FakeRemote();
        query = new QueryBindState { ViewBlockReason = 99 };
        RowsetClassification.RecordViewBlockReason(bulk, query, (a, b) => a == b);
        Assert.Equal((99, 3), (query.ViewBlockReason, query.SchemaBlockReason));
        bulk.Remote = new FakeRemote { ProviderName = "x", SourceKind = 5 };
        query = new QueryBindState { SchemaBlockReason = 98 };
        RowsetClassification.RecordViewBlockReason(bulk, query, (a, b) => a == b);
        Assert.Equal((5, 98), (query.ViewBlockReason, query.SchemaBlockReason));
    }

    [Fact]
    public void BlockReasonMemoryOptimizedAndNone()
    {
        var table = Table(TableObjectKinds.UserTable);
        var query = new QueryBindState();
        RowsetClassification.RecordViewBlockReason(table, query, (_, _) => false);
        Assert.Equal((-1, -1), (query.ViewBlockReason, query.SchemaBlockReason));
        table.AttributeByte23 = 4;
        RowsetClassification.RecordViewBlockReason(table, query, (_, _) => false);
        Assert.Equal((-1, 0x31), (query.ViewBlockReason, query.SchemaBlockReason));
    }

    [Fact]
    public void SystemTableNeedsObjectAndNoRemote()
    {
        var facts = new TableUpdateFacts();
        Assert.True(RowsetClassification.IsSystemTable(Table(TableObjectKinds.SystemTable), facts));
        var table = Table(TableObjectKinds.SystemTable);
        table.ScopeDeclared = true;
        Assert.False(RowsetClassification.IsSystemTable(table, facts));
        table = Table(TableObjectKinds.SystemTable);
        table.Remote = new FakeRemote();
        Assert.False(RowsetClassification.IsSystemTable(table, facts));
        Assert.False(RowsetClassification.IsSystemTable(new TableBinding(), facts));
    }

    [Fact]
    public void UpdatePermissionTypeAndSchema()
    {
        var facts = new TableUpdateFacts();
        Assert.True(TableUpdateCheck.Allows(5, TableObjectKinds.UserTable, 4, facts));
        Assert.False(TableUpdateCheck.Allows(5, TableObjectKinds.SystemTable, 1, facts));
        Assert.False(TableUpdateCheck.Allows(5, TableObjectKinds.View, 4, facts));
        Assert.True(TableUpdateCheck.Allows(5, TableObjectKinds.View, 3, facts));
        Assert.False(TableUpdateCheck.Allows(0x7fff, TableObjectKinds.UserTable, 1, facts));
        Assert.True(TableUpdateCheck.Allows(0x7fff, TableObjectKinds.UserTable, 1, facts with { ResourceDatabaseChangeAllowed = true }));
    }

    public static TheoryData<TableUpdateFacts, bool> UpdateCases => new()
    {
        { new() { CompileFlags = 0x40 }, true },
        { new() { CompileFlags = 0x80000 }, true },
        { new() { CompileFlags = 0x40000 }, true },
        { new() { CompileFlags50 = 0x200 }, true },
        { new() { MinMemoryCheckEnabled = true }, true },
        { new() { MinMemoryCheckEnabled = true, IsMinMemoryConfiguration = true }, false },
        { new() { SessionCatalogOption = true }, false },
        { new() { SessionCatalogOption = true, ServerCatalogOption = true }, true },
        { new() { CrossInstanceConnection = true }, true },
        { new() { CloudPrimaryCounter = true }, false },
        { new() { SessionCompileFlags = 0x2000, CloudPrimaryCounter = true }, true },
        { new() { SessionCompileFlags = 0x2000, CloudSecondaryCounter = true }, true },
        { new() { IsWarehouseInstance = true }, false },
        { new() { IsWarehouseInstance = true, ServerWarehouseAllowUpdate = true }, true },
        { new() { IsWarehouseInstance = true, SessionTraceFlag3862 = true }, true },
        { new() { IsWarehouseInstance = true, SessionWarehouseOptOut = true, ServerWarehouseAllowUpdate = true }, false },
        { new() { CloudSecondaryCounter = true, ServerWarehouseAllowUpdate = true }, false },
        { new() { CloudSecondaryCounter = true, SessionWarehouseSecondOption = true, ServerWarehouseAllowUpdate = true }, true },
        { new() { CloudSecondaryCounter = true, SessionWarehouseSecondOption = true, SessionTraceFlag3862 = true }, true },
        { new() { ServerAllowUpdateCounter = true }, true },
    };

    [Theory]
    [MemberData(nameof(UpdateCases))]
    public void UpdatePermissionServerFacts(TableUpdateFacts facts, bool allowed) =>
        Assert.Equal(allowed, TableUpdateCheck.Allows(5, TableObjectKinds.SystemTable, 4, facts));
}
