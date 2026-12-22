using SilentScan.Core.Optimizer.Ir;
using Xunit;

namespace SilentScan.Tests.Unit;

internal sealed class FakeDropped : IDroppedObject, IDropExtension, IModuleFacet, IDropFacet, IDropStep, IDropCascade, IDropCascadeStep, IReleasableObject, ICompanionObjects
{
    private readonly List<string> log;

    public FakeDropped(List<string> log) => this.log = log;

    public uint DatabaseId { get; set; } = 4;

    public uint ObjectId { get; set; } = 1000;

    public uint TypeCode { get; set; }

    public uint SchemaId => 6;

    public string Name { get; set; } = "t";

    public IDroppedTable? Table { get; set; }

    public IDroppedModule? NativeModule { get; set; }

    public IDropExtension? Extension { get; set; }

    public object? BoundTarget { get; set; }

    public IModuleFacet? ModuleFacet { get; set; }

    public Dictionary<int, IDropFacet> Facets { get; } = [];

    public IDropCascade? Cascade { get; set; }

    public Dictionary<int, uint> Roles { get; } = [];

    public IDropFacet? Facet(int rank) => Facets.GetValueOrDefault(rank);

    public void Retire() => log.Add("retire");

    void IDropExtension.Drop() => log.Add("extension drop");

    void IModuleFacet.Drop() => log.Add("module drop");

    IDropStep IDropFacet.Detach() => this;

    public void Commit() => log.Add($"commit {ObjectId}");

    IDropCascadeStep IDropCascade.Detach() => this;

    public void Run(int argument) => log.Add($"cascade {argument}");

    public void Release() => log.Add("release");

    public uint ObjectIdFor(int role) => Roles.GetValueOrDefault(role);
}

internal sealed record FakeModule(byte OptionByte, ulong Version) : IDroppedModule;

internal sealed class FakeDropDatabase : IDropDatabase
{
    public Dictionary<uint, IDroppedObject> Objects { get; } = [];

    public IDroppedObject? FindObject(uint objectId) => Objects.GetValueOrDefault(objectId);

    public object FindSchema(uint schemaId) => schemaId;
}

internal sealed class FakeDropHost(List<string> log) : ObjectDropHost
{
    public FakeDropDatabase Db { get; } = new();

    public FakeDdlHost Rowsets { get; } = new(log);

    public bool Allows { get; set; } = true;

    public object? Transaction { get; set; } = new();

    public override IndexDdlHost RowsetHost => Rowsets;

    public override RowsetTransactionStamp CurrentStamp => new(1, 0);

    public override bool StatementAllowsNativeDrop => Allows;

    public override IDropDatabase Database(uint databaseId) => Db;

    public override object? TransactionFor(uint databaseId) => Transaction;

    public override void PostIndexRepairCleanup(object transaction, uint databaseId, uint objectId, uint partition) => log.Add($"repair {partition}");

    public override void DropLedgerTable(IDroppedObject droppedObject, object schema, IDropDatabase database) => log.Add($"ledger {schema}");

    public override void MarkStatementNativeDrop() => log.Add("mark");

    public override void DropMemoryTable(IDroppedObject droppedObject, int kind) => log.Add($"memory {kind}");

    public override void UnprovisionStretch(IDroppedObject droppedObject) => log.Add("stretch");

    public override void RecordDwTempTableDrop(IDroppedObject droppedObject) => log.Add("dwtemp");

    public override void RecordDwExternalDrop(IDropDatabase database, IDroppedTable table) => log.Add("dwexternal");

    public override void RecordDropEvent(IDroppedObject droppedObject) => log.Add($"event {droppedObject.ObjectId}");

    public override void DropNativeModule(uint databaseId, uint objectId, ulong version) => log.Add($"native {version}");

    public override void DrainBoundProcExecutions(object? boundTarget, uint objectId, bool flag) => log.Add($"drain {flag}");

    public override void InvalidateSecurityCaches(uint databaseId, int objectClass, uint objectId, object? transaction) => log.Add($"security {objectClass}");
}

public sealed class ObjectDropTests
{
    private readonly List<string> log = [];
    private readonly FakeDropHost host;
    private readonly FakeDropped target;

    public ObjectDropTests()
    {
        host = new FakeDropHost(log);
        target = new FakeDropped(log);
        target.Extension = target;
    }

    private void Drop(ObjectDropSwitches switches = default) => new ObjectDrop(host, switches, default).Drop(target);

    [Fact]
    public void Bare_object_drops_extension_and_security()
    {
        Drop();
        Assert.Equal(["extension drop", "security 1"], log);
    }

    [Theory]
    [InlineData("#a", false)]
    [InlineData("a#", true)]
    [InlineData("", true)]
    public void Temporary_name_skips_security(string name, bool invalidated)
    {
        target.Name = name;
        Drop();
        Assert.Equal(invalidated, log.Contains("security 1"));
    }

    [Theory]
    [InlineData(true, 0x2054u, true, false)]
    [InlineData(true, 0x2055u, true, true)]
    [InlineData(true, 0x2056u, true, true)]
    [InlineData(true, 0x2057u, true, false)]
    [InlineData(false, 0x2055u, true, false)]
    [InlineData(true, 0x2055u, false, false)]
    public void Index_repair_cleanup(bool enabled, uint type, bool transaction, bool posted)
    {
        target.TypeCode = type;
        host.Transaction = transaction ? new() : null;
        Drop(new(enabled, false, false, false, false, false));
        Assert.Equal(posted, log.Contains("repair 4294967295"));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public void Extension_retire(bool always, bool trace, bool retired)
    {
        Drop(new(false, false, false, always, trace, false));
        Assert.Equal(retired, log.Contains("retire"));
    }

    [Fact]
    public void Ledger_table_is_dropped_logically()
    {
        target.Table = new FakeDdlTable { IsLedger = true };
        Drop();
        Assert.Equal(["ledger 6", "security 1"], log);
    }

    [Theory]
    [InlineData(4, "t", true, true)]
    [InlineData(4, "#t", true, false)]
    [InlineData(0, "t", true, false)]
    public void Memory_optimized_table(int flags, string name, bool allows, bool memory)
    {
        target.Name = name;
        host.Allows = allows;
        target.Table = new FakeDdlTable { TableFlags = (byte)flags };
        Drop();
        Assert.Equal(memory, log.Contains("memory 1"));
        Assert.Empty(host.Rowsets.Errors);
    }

    [Fact]
    public void Native_drop_outside_a_drop_statement_raises()
    {
        host.Allows = false;
        target.Table = new FakeDdlTable { TableFlags = 4 };
        target.NativeModule = new FakeModule(0x80, 3);
        Drop();
        Assert.Equal(
            [new DdlRaisedError(12331, 16, 101, null, null), new(12331, 16, 101, null, null)],
            host.Rowsets.Errors);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    public void Table_side_effects(bool stretched, bool external, bool dw)
    {
        target.Name = "#t";
        target.Table = new FakeDdlTable { IsStretched = stretched, IsExternalData = external };
        Drop(new(false, dw, dw, false, false, false));
        Assert.Equal(stretched, log.Contains("stretch"));
        Assert.Equal(external && dw, log.Contains("dwtemp"));
        Assert.Equal(external, log.Contains("dwexternal"));
    }

    [Theory]
    [InlineData(false, true, "#t")]
    [InlineData(true, false, "#t")]
    [InlineData(true, true, "t")]
    public void Dw_temp_record_needs_every_condition(bool engine, bool parquet, string name)
    {
        target.Name = name;
        target.Table = new FakeDdlTable { IsExternalData = true };
        Drop(new(false, engine, parquet, false, false, false));
        Assert.DoesNotContain("dwtemp", log);
    }

    private FakeDropped Found(uint id)
    {
        var found = new FakeDropped(log) { ObjectId = id, Table = new FakeDdlTable() };
        host.Db.Objects[id] = found;
        return found;
    }

    [Fact]
    public void Related_objects_are_dropped_in_order()
    {
        foreach (var id in new uint[] { 1, 2, 3, 4, 5, 6, 7 })
        {
            Found(id);
        }

        target.Roles[0xdd] = 6;
        target.Roles[0xde] = 7;
        target.Table = new FakeDdlTable
        {
            LinkedObjects = [new(1, 99), new(null, 2), new(null, null), new(88, null)],
            ReleasableObjects = [target],
            DependentObjectIds = [3, 88],
            SiblingObjectIds = [4, 88],
            AuxiliaryObjectId = 5,
            Companion = target,
        };
        Drop();
        Assert.Equal(
            ["event 1000", "event 1", "event 2", "release", "event 3", "event 4", "event 5", "event 6", "event 7", "extension drop", "security 1"],
            log);
    }

    [Fact]
    public void Companion_without_ids_or_auxiliary_does_nothing()
    {
        target.Table = new FakeDdlTable { Companion = target };
        Drop();
        Assert.Equal(["event 1000", "extension drop", "security 1"], log);
        target.Roles[0xdd] = 50;
        Assert.Throws<InvalidOperationException>(() => Drop());
    }

    [Fact]
    public void Rowsets_for_table()
    {
        var plain = new FakeDdlIndex(log) { IndexId = 2 };
        var empty = new FakeDdlIndex(log) { IndexId = 3, PartitionCount = 0 };
        var memory = new FakeDdlIndex(log) { IndexId = 1, PartitionCount = 0, Status = new(0x20, 0, 0) };
        target.Table = new FakeDdlTable { TableFlags = 4, Indexes = [memory, plain, empty] };
        new ObjectDrop(host, default, default).DropAllRowsetsForTable(target);
        Assert.Equal(
            ["event 1000", "memory 0", "memory 2", "memory 3", "memory 4"],
            log.Take(5));
        Assert.Single(log, l => l.StartsWith("drop ", StringComparison.Ordinal));
        memory.Status = new(0, 0, 0);
        Assert.Throws<InvalidOperationException>(() => new ObjectDrop(host, default, default).DropAllRowsetsForTable(target));
    }

    [Fact]
    public void Clustered_index_of_a_disk_table_skips_memory_drop()
    {
        target.Table = new FakeDdlTable { Indexes = [new FakeDdlIndex(log) { IndexId = 1, PartitionCount = 0 }] };
        new ObjectDrop(host, default, default).DropAllRowsetsForTable(target);
        Assert.Equal(["event 1000"], log);
        target.Table = null;
        Assert.Throws<InvalidOperationException>(() => new ObjectDrop(host, default, default).DropAllRowsetsForTable(target));
    }

    [Theory]
    [InlineData(0x80, true)]
    [InlineData(0x7f, false)]
    public void Module_native_bit(int option, bool native)
    {
        target.NativeModule = new FakeModule((byte)option, 3);
        target.ModuleFacet = target;
        Drop(new(false, false, false, false, false, true));
        Assert.Equal(native ? ["mark", "native 3", "drain True", "module drop", "security 1"] : ["module drop", "security 1"], log);
    }

    [Fact]
    public void First_present_facet_wins()
    {
        target.BoundTarget = new();
        target.Facets[3] = new FakeDropped(log) { ObjectId = 3 };
        target.Facets[1] = new FakeDropped(log) { ObjectId = 1 };
        target.Cascade = target;
        Drop();
        Assert.Equal(["commit 1", "security 1"], log);
    }

    [Fact]
    public void Cascade_then_extension_or_nothing()
    {
        target.BoundTarget = new();
        Drop();
        Assert.Equal(["security 1"], log);
        log.Clear();
        target.Cascade = target;
        Drop();
        Assert.Equal(["cascade 0", "extension drop", "security 1"], log);
    }

    [Fact]
    public void Missing_extension_is_an_error()
    {
        target.Extension = null;
        Assert.Throws<InvalidOperationException>(() => Drop());
    }
}
