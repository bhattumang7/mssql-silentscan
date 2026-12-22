using System.Globalization;
using SilentScan.Core.Optimizer.Ir;
using Xunit;

namespace SilentScan.Tests.Unit;

internal sealed class FakeDdlTable : IDroppedTable
{
    public uint ObjectId { get; set; } = 1000;

    public string Name { get; set; } = "t";

    public byte TableFlags { get; set; }

    public int LockEscalation { get; set; }

    public uint TableKind { get; set; }

    public uint ObjectTypeValue { get; set; }

    public uint DefaultDataSpaceId { get; set; } = 1;

    public bool IsLedger { get; set; }

    public bool IsStretched { get; set; }

    public bool IsExternalData { get; set; }

    public IEnumerable<IDdlIndex> Indexes { get; set; } = [];

    public IEnumerable<LinkedObjectIds> LinkedObjects { get; set; } = [];

    public IEnumerable<IReleasableObject> ReleasableObjects { get; set; } = [];

    public IEnumerable<uint> DependentObjectIds { get; set; } = [];

    public IEnumerable<uint> SiblingObjectIds { get; set; } = [];

    public uint AuxiliaryObjectId { get; set; }

    public ICompanionObjects? Companion { get; set; }
}

internal sealed class FakeDdlIndex(List<string> log) : IDdlIndex
{
    public uint IndexId { get; set; } = 2;

    public uint PartitionCount { get; set; } = 1;

    public uint DataSpaceId { get; set; } = 1;

    public uint LobDataSpaceId { get; set; } = 2;

    public uint LockResourceMarker { get; set; }

    public uint OwnerObjectId { get; set; } = 1000;

    public byte Owner { get; set; }

    public IndexRowsetStatus Status { get; set; } = new(0, 9, 7);

    public byte OwnerFlags() => Owner;

    public IndexRowsetStatus ReadStatus() => Status;

    public void NotifyRowsetDropped(uint partition) => log.Add($"notify {partition}");

    public void CompletePending() => log.Add("complete");

    public void SetState(uint state, int argument, bool notDisabled, bool force) =>
        log.Add($"state {state} {argument} {notDisabled} {force}");
}

internal sealed class FakeDdlHost(List<string> log) : IndexDdlHost
{
    public Dictionary<uint, FilegroupRecord> Records { get; } = new() { [1] = new(8, 0), [2] = new(8, 0), [3] = new(8, 0) };

    public Dictionary<uint, uint[]> Schemes { get; } = [];

    public List<DdlRaisedError> Errors { get; } = [];

    public List<RowsetSpecificInfo> Infos { get; } = [];

    public override uint FilegroupCount => 3;

    public override uint MetadataDatabaseId => 11;

    public override uint PhysicalDatabaseId => 12;

    public override uint SchemeFilegroup(uint schemeId, uint partition) => Schemes[schemeId][partition - 1];

    public override uint SchemePartitionCount(uint schemeId) => (uint)Schemes[schemeId].Length;

    public override FilegroupRecord Filegroup(uint filegroupId)
    {
        log.Add($"fg {filegroupId}");
        return Records[filegroupId];
    }

    public override string DataSpaceName(uint dataSpaceId) => dataSpaceId.ToString(CultureInfo.InvariantCulture);

    public override void Raise(DdlRaisedError raised) => Errors.Add(raised);

    public override void DropRowsets(RowsetTransactionStamp stamp, IDdlIndex index, uint partition, int dropMode, IDdlIndex? replacement, bool flagged) =>
        log.Add($"drop {partition} opt {dropMode} stamp {stamp.Low} repl {replacement is not null} flag {flagged}");

    public override void AlterRowsets(IDdlIndex index, uint partition, RowsetTransactionStamp stamp, uint options, RowsetSpecificInfo info, uint finishFlags, uint? physicalWord)
    {
        Infos.Add(info);
        log.Add($"alter {partition} stamp {stamp.Low} opt {options} fin {finishFlags} word {physicalWord}");
    }

    public override void FlushSystemAccessor(IDdlIndex index) => log.Add("flush");
}

public sealed class IndexRowsetDropTests
{
    private readonly List<string> log = [];
    private readonly FakeDdlHost host;
    private readonly FakeDdlTable table = new();
    private readonly FakeDdlIndex index;

    public IndexRowsetDropTests()
    {
        host = new FakeDdlHost(log);
        index = new FakeDdlIndex(log);
    }

    private static IndexDdlState State(byte operation = 0, byte option = 0, byte finish = 0, byte rowset = 0, uint filter = 0, uint replaced = 0, uint mode = 0) =>
        new(operation, option, finish, rowset, filter, replaced, mode, new(1, 0), new(2, 0));

    private IndexRowsetDrop Drop(IndexDdlState state = default) =>
        new(host, table, state == default ? State() : state, default);

    [Fact]
    public void Fresh_state_is_clear()
    {
        var state = IndexDdlState.Fresh(new(5, 6));
        Assert.Equal(new IndexDdlState(0, 0, 0, 0, 0, 0, 0, new(5, 6), default), state);
    }

    [Fact]
    public void Zero_data_space_is_skipped()
    {
        Drop().CheckDataSpace(0, false, 0, 0);
        Assert.Empty(log);
    }

    [Fact]
    public void Scheme_maps_one_partition_or_all()
    {
        host.Schemes[0x10041] = [1, 2, 0];
        Drop().CheckDataSpace(0x10041, false, 2, 0);
        Assert.Equal(["fg 2"], log);
        log.Clear();
        Drop().CheckDataSpace(0x10041, false, 3, 0);
        Assert.Empty(log);
        Drop().CheckDataSpace(0x10041, false, 0, 0);
        Assert.Equal(["fg 2", "fg 1"], log);
    }

    [Fact]
    public void Id_below_the_scheme_range_is_a_filegroup()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Drop().CheckDataSpace(0x10040, false, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Drop().CheckDataSpace(4, false, 0, 0));
        Drop().CheckDataSpace(3, false, 0, 0);
        Assert.Empty(host.Errors);
    }

    [Theory]
    [InlineData(0x40, 2u, 9u, false)]
    [InlineData(0x40, 2u, 1u, true)]
    [InlineData(0x40, 0u, 9u, true)]
    [InlineData(0, 2u, 9u, true)]
    public void Single_partition_operation_limits_the_check(int operation, uint filter, uint required, bool looked)
    {
        Drop(State((byte)operation, filter: filter)).CheckDataSpace(1, false, 0, required);
        Assert.Equal(looked, log.Count == 1);
    }

    [Theory]
    [InlineData(6, 0, true, "4710,4707")]
    [InlineData(7, 0, true, "4707")]
    [InlineData(8, 0, true, "")]
    [InlineData(8, 8, true, "4707")]
    [InlineData(8, 4, true, "")]
    [InlineData(6, 0, false, "1931,1924")]
    [InlineData(7, 0, false, "1924")]
    [InlineData(8, 8, false, "1924")]
    [InlineData(-1, 0, false, "1931,1924")]
    public void Filegroup_state_and_flag_choose_errors(int state, int flags, bool forIndex, string expected)
    {
        host.Records[1] = new(state, (byte)flags);
        Drop().CheckDataSpace(1, forIndex, 0, 0);
        Assert.Equal(expected, string.Join(",", host.Errors.Select(e => e.Number)));
    }

    [Fact]
    public void Error_details()
    {
        host.Records[1] = new(6, 0);
        Drop().CheckDataSpace(1, true, 0, 0);
        Drop().CheckDataSpace(1, false, 0, 0);
        Assert.Equal(
            [new DdlRaisedError(4710, 16, 1, "t", "1"), new(4707, 16, 1, "t", "1"), new(1931, 16, 3, "1", null), new(1924, 16, 2, "1", null)],
            host.Errors);
    }

    [Theory]
    [InlineData(0, 0u, 0u, true)]
    [InlineData(0x40, 0u, 0u, true)]
    [InlineData(0x40, 1u, 0u, true)]
    [InlineData(0x40, 2u, 1u, true)]
    [InlineData(0x40, 2u, 3u, false)]
    public void Partition_filter_decides_the_drop(int operation, uint filter, uint replaced, bool dropped)
    {
        Drop(State((byte)operation, filter: filter, replaced: replaced)).DropRowset(index, 1, null);
        Assert.Equal(dropped, log.Exists(l => l.StartsWith("drop", StringComparison.Ordinal)));
        Assert.Contains("notify 1", log);
        Assert.Equal(dropped, log.Exists(l => l.StartsWith("alter", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(0, 0u, 2u, 0)]
    [InlineData(1, 0u, 2u, 2)]
    [InlineData(0, 1u, 2u, 3)]
    [InlineData(1, 1u, 0xfeu, 2)]
    public void Drop_option(int option, uint replaced, uint id, int expected)
    {
        index.IndexId = id;
        Drop(State(option: (byte)option, replaced: replaced)).DropRowset(index, 1, null);
        Assert.Contains($"drop 1 opt {expected} stamp 1 repl False flag False", log);
    }

    [Theory]
    [InlineData(0xfeu, 0x20, 2)]
    [InlineData(0xfeu, 0, 1)]
    [InlineData(2u, 0x20, 1)]
    public void Alternate_stamp(uint id, int operation, int stamp)
    {
        index.IndexId = id;
        Drop(State((byte)operation, rowset: 2)).DropRowset(index, 1, index);
        Assert.Contains($"stamp {stamp} repl True flag True", log[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Alternate_index_id_stops_after_notify()
    {
        index.IndexId = 0xfe;
        Drop().DropRowset(index, 1, null);
        Assert.Equal(2, log.Count);
    }

    [Fact]
    public void Properties_go_down_to_the_dropped_partition()
    {
        index.PartitionCount = 4;
        index.Status = new(0x20, 0, 0);
        Drop().DropRowset(index, 3, null);
        Assert.Equal(["alter 4 stamp 1 opt 8 fin 0 word ", "alter 3 stamp 1 opt 8 fin 0 word "], log.Skip(2));
        Assert.Equal(new RowsetSpecificInfo(true, 0, 0, 1, 12, 1000, 2, 4), host.Infos[0]);
        log.Clear();
        Drop().DropRowset(index, 5, null);
        Assert.Equal(2, log.Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => Drop().DropRowset(index, 0, null));
    }

    [Fact]
    public void Drop_all_does_nothing_without_partitions()
    {
        index.PartitionCount = 0;
        Drop().DropAllRowsets(index, null);
        Assert.Empty(log);
    }

    [Theory]
    [InlineData(0u, 3)]
    [InlineData(1u, 3)]
    [InlineData(2u, 1)]
    public void Base_indexes_also_check_lob_and_default(uint id, int checks)
    {
        index.IndexId = id;
        table.DefaultDataSpaceId = 3;
        Drop().DropAllRowsets(index, null);
        Assert.Equal(checks, log.Count(l => l.StartsWith("fg", StringComparison.Ordinal)));
    }

    [Fact]
    public void Replacement_is_passed_except_for_the_filtered_partition()
    {
        host.Schemes[0x10041] = [1, 2];
        index.PartitionCount = 2;
        var replacement = new FakeDdlIndex(log) { DataSpaceId = 0x10041 };
        Drop(State(filter: 2)).DropAllRowsets(index, replacement);
        Assert.Equal(
            ["drop 2 opt 0 stamp 1 repl False flag False", "drop 1 opt 0 stamp 1 repl True flag False"],
            log.Where(l => l.StartsWith("drop", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(0u, 0u, 2, 0u, true)]
    [InlineData(0u, 0u, 2, 1u, false)]
    [InlineData(0u, 0u, 1, 1u, true)]
    [InlineData(4u, 0u, 2, 1u, true)]
    [InlineData(4u, 0xcfu, 2, 1u, false)]
    public void Lock_resource(uint kind, uint type, int escalation, uint marker, bool expected)
    {
        table.TableKind = kind;
        table.ObjectTypeValue = type;
        table.LockEscalation = escalation;
        index.LockResourceMarker = marker;
        var on = new SpatialEscalationSwitches(true, false, true, false, 0, 0, 0);
        Assert.Equal(expected, new IndexRowsetDrop(host, table, State(), on).IsLockResourceTheTable(index));
    }

    [Fact]
    public void Extended_table_without_the_switch_locks_the_table()
    {
        table.TableKind = 4;
        table.ObjectTypeValue = 0xcf;
        table.LockEscalation = 2;
        index.LockResourceMarker = 1;
        Assert.True(Drop().IsLockResourceTheTable(index));
    }

    [Theory]
    [InlineData(false, false, true, false, 0, 0, 160, false)]
    [InlineData(true, true, true, false, 0, 0, 160, false)]
    [InlineData(true, false, true, false, 0, 0, 100, true)]
    [InlineData(true, false, false, true, 0, 0, 100, true)]
    [InlineData(true, false, false, false, 0x10, 0, 100, true)]
    [InlineData(true, false, false, false, 0x20, 0, 100, false)]
    [InlineData(true, false, false, false, 0x20, 8, 100, true)]
    [InlineData(true, false, false, false, 0x10, 8, 100, false)]
    [InlineData(true, false, false, false, 0, 0, 160, true)]
    [InlineData(true, false, false, false, 0, 0, 159, false)]
    public void Spatial_propagation(bool feature, bool off, bool global, bool session, int byte62, int byte72, int level, bool expected) =>
        Assert.Equal(
            expected,
            IndexRowsetDrop.PropagatesSpatialEscalation(new(feature, off, global, session, (byte)byte62, (byte)byte72, level)));

    [Theory]
    [InlineData(2u, 0, 0, 0u, "state 0 0 True False", "alter 1 stamp 1 opt 0 fin 8 word 7")]
    [InlineData(2u, 1, 0, 0u, "state 0 0 False False", "alter 1 stamp 1 opt 0 fin 8 word 7")]
    [InlineData(0xfeu, 0, 0, 0u, "state 3 0 True False", "alter 1 stamp 1 opt 0 fin 8 word 7")]
    [InlineData(0xfeu, 0x20, 0, 0u, "state 3 0 True False", "alter 1 stamp 2 opt 0 fin 8 word 7")]
    [InlineData(2u, 0x40, 0, 0u, "state 0 0 True False", "alter 1 stamp 1 opt 8 fin 264 word 7")]
    public void Usable_base(uint id, int operation, int finish, uint mode, string state, string alter)
    {
        index.IndexId = id;
        Drop(State((byte)operation, finish: (byte)finish, mode: mode)).MakeIndexUsable(index);
        Assert.Equal([state, alter], log);
    }

    [Theory]
    [InlineData(2u, 0u, "fin 2056")]
    [InlineData(2u, 1u, "fin 6152")]
    [InlineData(2u, 2u, "fin 6152")]
    [InlineData(2u, 3u, "fin 2056")]
    [InlineData(0xfeu, 1u, "fin 8")]
    public void Finish_request(uint id, uint mode, string expected)
    {
        index.IndexId = id;
        Drop(State(finish: 1, mode: mode)).MakeIndexUsable(index);
        Assert.Equal("complete", log[0]);
        Assert.Contains(expected, log[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void Matching_state_is_not_set_and_table_lock_off_forces_word_one()
    {
        index.Status = new(0, 0, 7);
        index.LockResourceMarker = 1;
        table.LockEscalation = 2;
        Drop().MakeIndexUsable(index);
        Assert.Equal(["alter 1 stamp 1 opt 0 fin 8 word 1"], log);
    }

    [Theory]
    [InlineData(1u, 0x40, 0x00, 14u)]
    [InlineData(1u, 0x40, 0x20, 8u)]
    [InlineData(2u, 0x40, 0x00, 8u)]
    [InlineData(1u, 0x00, 0x00, 0u)]
    public void Owner_bits(uint id, int operation, int flags2, uint options)
    {
        index.IndexId = id;
        index.Owner = 0x30;
        index.Status = new((byte)flags2, 0, 7);
        Drop(State((byte)operation)).MakeIndexUsable(index);
        Assert.Contains($"opt {options} ", log[0], StringComparison.Ordinal);
        var read = id <= 1 && operation != 0;
        Assert.Equal(new RowsetSpecificInfo(flags2 != 0, (byte)(read ? 1 : 0), (byte)(read ? 1 : 0), 1, 11, 1000, id, 1), host.Infos[0]);
    }

    [Theory]
    [InlineData(0u, 0u, 3)]
    [InlineData(2u, 0u, 1)]
    [InlineData(0u, 1u, 0)]
    public void Usable_partitions(uint filter, uint none, int expected)
    {
        index.PartitionCount = 3 - (none * 3);
        index.Status = new(0, 0, 0);
        Drop(State(filter: filter)).MakeIndexUsable(index);
        Assert.Equal(expected, host.Infos.Count);
    }

    [Theory]
    [InlineData(0u, false)]
    [InlineData(1u, true)]
    [InlineData(99u, true)]
    [InlineData(100u, false)]
    public void System_objects_flush(uint objectId, bool flushed)
    {
        index.OwnerObjectId = objectId;
        Drop().MakeIndexUsable(index);
        Assert.Equal(flushed, log.Contains("flush"));
    }
}
