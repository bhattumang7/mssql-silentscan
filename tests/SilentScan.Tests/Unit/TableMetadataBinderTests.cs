using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public class TableMetadataBinderTests
{
    internal sealed class Binder : TableMetadataBinder
    {
        public bool Partial { get; set; } = true;

        public int Slot { get; set; } = 0xc3;

        public bool Optimized { get; set; } = true;

        public bool Columnstore { get; set; }

        public bool Nine { get; set; }

        public bool Marks { get; set; }

        public ICatalogObject? History { get; set; }

        public List<string> Calls { get; } = [];

        protected override bool CollationEquals(string left, string right) => left == right;

        protected override bool KeywordEquals(string name, string keyword) => name == keyword;

        protected override void BindTriggerDeltaTable(TableBinding table, QueryBindState query) => Calls.Add("delta");

        protected override int BulkInsertSlot(QueryBindState query) => Slot;

        protected override bool IsOptimizedBulkInsert(QueryBindState query) => Optimized;

        protected override void SetBulkInsertTarget(QueryBindState query, TableBinding table) => Calls.Add("bulktarget");

        protected override bool PartialBind(TableBinding table, QueryBindState query) => Partial;

        protected override uint CheckDeprecation(int phase, string name, bool report)
        {
            Calls.Add($"dep{phase}{report}");
            return 42;
        }

        protected override bool HasClusteredColumnstoreIndex(TableBinding table) => Columnstore;

        protected override ICatalogObject? FindCurrentTable(ICatalogAccess access, uint databaseId, uint tableId) => History;

        protected override bool MarksTableForQuery(QueryBindState query) => Marks;

        protected override bool ForcesKindNine(QueryBindState query) => Nine;

        protected override void LoadColumns(TableBinding table, QueryBindState query) => Calls.Add("columns");

        protected override void LoadViewColumns(TableBinding table, QueryBindState query) => Calls.Add("view");

        protected override void LoadInsertExecColumns(TableBinding table, QueryBindState query) => Calls.Add("insertexec");

        protected override void LoadBulkInsertColumns(TableBinding table, QueryBindState query) => Calls.Add("bulk");

        protected override void LoadRemoteColumns(TableBinding table, QueryBindState query) => Calls.Add("remote");

        protected override void VerifyRemoteHints(TableBinding table) => Calls.Add("verify");

        protected override void LoadVirtualColumns(TableBinding table) => Calls.Add("virtual");

        protected override void RegisterTable(QueryBindState query, TableBinding table) => Calls.Add("register");
    }

    private static TableBinding Table(ushort type = TableObjectKinds.UserTable) => new() { TypeCode = type };

    private static int[] Numbers(IReadOnlyList<EngineError> errors) => [.. errors.Select(e => e.Number)];

    private static IReadOnlyList<EngineError> Run(Binder binder, TableBinding table, TableBindSession? session = null, QueryBindState? query = null)
    {
        var errors = new BindErrors();
        binder.Bind(table, query ?? new QueryBindState(), session ?? new TableBindSession(), errors);
        return errors.Raised;
    }

    [Theory]
    [InlineData("#a", "#a", 2)]
    [InlineData("#a", "#b", 0)]
    [InlineData("##a", "##a", 0)]
    [InlineData("a", "a", 0)]
    [InlineData("#", "#", 2)]
    [InlineData("", "", 0)]
    public void TempNameEqualToDmlTarget(string target, string name, int count)
    {
        var table = Table();
        table.ReferenceName = new BindName(name, 1);
        var errors = Run(new Binder(), table, new TableBindSession { DmlTargetName = target });
        Assert.Equal(count, errors.Count);
        if (count == 2)
        {
            Assert.Equal([new EngineError(2770, 16, 1), new EngineError(2770, 25, 1)], errors);
        }
    }

    [Fact]
    public void TempNameIgnoredWithoutTargetOrName()
    {
        Assert.Empty(Run(new Binder(), Table()));
        Assert.Empty(Run(new Binder(), Table(), new TableBindSession { DmlTargetName = "#a" }));
    }

    [Theory]
    [InlineData("deleted", false, true, false)]
    [InlineData("inserted", false, false, true)]
    [InlineData("other", false, false, false)]
    public void TriggerPseudoTables(string name, bool contextFlag, bool deleted, bool inserted)
    {
        var table = Table();
        table.ReferenceName = new BindName(name, 1);
        var binder = new Binder();
        Run(binder, table, new TableBindSession { InTrigger = true, TriggerContextFlag = contextFlag });
        Assert.Equal((deleted, inserted, deleted || inserted), (table.IsTriggerDeleted, table.IsTriggerInserted, binder.Calls.Contains("delta")));
    }

    [Theory]
    [InlineData(false, false, false, 1)]
    [InlineData(true, true, false, 1)]
    [InlineData(true, false, true, 1)]
    public void TriggerBlockSkipped(bool inTrigger, bool extended, bool twoParts, int parts)
    {
        var table = Table();
        table.ReferenceName = new BindName("deleted", twoParts ? 2 : parts);
        Run(new Binder(), table, new TableBindSession { InTrigger = inTrigger, InExtendedTrigger = extended });
        Assert.False(table.IsTriggerDeleted);
    }

    [Fact]
    public void TriggerContextFlagSetsKindFive()
    {
        var table = Table();
        TableMetadataBinder.MarkTriggerDelta(table, true, false);
        Assert.Equal((5u, true, false), (table.Kind, table.IsTriggerDeleted, table.IsTriggerCopy));
        TableMetadataBinder.MarkTriggerDelta(table, false, true);
        Assert.True(table.IsTriggerCopy && table.IsTriggerInserted);
    }

    [Fact]
    public void AlreadyMarkedNonTriggerTableIsSkippedAndInsertTargetRaises()
    {
        var table = Table();
        table.ReferenceName = new BindName("deleted", 1);
        table.IsTriggerInserted = true;
        var binder = new Binder();
        Run(binder, table, new TableBindSession { InTrigger = true });
        Assert.False(table.IsTriggerDeleted);
        table = Table();
        table.ReferenceName = new BindName("deleted", 1);
        table.InsertExecTarget = true;
        var errors = Run(new Binder(), table, new TableBindSession { InTrigger = true });
        Assert.Equal([new EngineError(286, 16, 1), new EngineError(286, 25, 1)], errors);
    }

    [Theory]
    [InlineData(true, 0xc3, true, true)]
    [InlineData(false, 0xc3, true, false)]
    [InlineData(true, 0xc2, true, false)]
    [InlineData(true, 0xc3, false, false)]
    public void BulkInsertTargetIsRecorded(bool candidate, int slot, bool optimized, bool expected)
    {
        var table = Table();
        table.IsBulkTargetCandidate = candidate;
        var binder = new Binder { Slot = slot, Optimized = optimized };
        Run(binder, table);
        Assert.Equal(expected, binder.Calls.Contains("bulktarget"));
    }

    [Theory]
    [InlineData(false, 208)]
    [InlineData(true, 5313)]
    public void FailedPartialBindRaises(bool synonym, int number)
    {
        var table = Table();
        if (synonym)
        {
            table.Enclosing = Table(TableObjectKinds.Synonym);
        }

        var errors = Run(new Binder { Partial = false }, table);
        Assert.Equal(new EngineError(number, 25, 0xdc), errors[0]);
    }

    [Fact]
    public void DeprecatedNameIsChecked()
    {
        var table = Table();
        table.CatalogFlags = 1;
        table.HasFullNameNode = true;
        table.FullName = "a.b.c";
        var binder = new Binder();
        Run(binder, table);
        Assert.Contains("dep1True", binder.Calls);
        Assert.Equal(42u, table.DeprecationId);
        table.HasFullNameNode = false;
        binder = new Binder();
        Run(binder, table);
        Assert.DoesNotContain("dep1True", binder.Calls);
    }

    [Theory]
    [InlineData(0x10, true, true)]
    [InlineData(0x10, false, false)]
    [InlineData(0xef, true, false)]
    public void ColumnstoreRestriction(byte flags, bool index, bool raised)
    {
        var errors = Run(new Binder { Columnstore = index }, Table(), null, new QueryBindState { ReferenceFlags = flags });
        Assert.Equal(raised, Numbers(errors).Contains(35370));
    }

    [Fact]
    public void StreamingSourceStopsEarly()
    {
        var table = Table(TableObjectKinds.ExternalTable);
        table.HasStreamingSource = true;
        table.Enclosing = Table(TableObjectKinds.Synonym);
        table.Hints = new TableHintState { EffectiveFlags = 1 };
        var binder = new Binder();
        Assert.Empty(Run(binder, table));
        Assert.Equal((0xau, 0xau), (table.Kind, table.Enclosing.Kind));
        Assert.Equal(["register"], binder.Calls);
    }

    [Theory]
    [InlineData(true, false, 1ul, 2)]
    [InlineData(false, true, 1ul, 2)]
    [InlineData(true, false, 0x40ul, 0)]
    [InlineData(false, false, 1ul, 0)]
    public void RequiredLockHints(bool declared, bool internalRowset, ulong existing, int count)
    {
        var table = Table();
        table.ScopeDeclared = declared;
        table.InternalRowset = internalRowset;
        table.Hints = new TableHintState { EffectiveFlags = existing };
        Assert.Equal(count, Run(new Binder(), table).Count(e => e.Number == 4138));
    }

    [Fact]
    public void RequiredLockHintsAcceptedOnCleanTableFunction()
    {
        var table = Table(TableObjectKinds.ClrFunction);
        var query = new QueryBindState();
        Assert.Empty(Run(new Binder(), table, null, query));
        Assert.Equal(0x40040ul, table.Hints!.EffectiveFlags);
        Assert.Equal((0x1d, 0), (query.ViewBlockReason, query.ReasonNameBytes));
    }

    [Theory]
    [InlineData(1ul, 0ul, false, true)]
    [InlineData(0ul, 1ul, false, true)]
    [InlineData(0ul, 0ul, false, false)]
    [InlineData(1ul, 0ul, true, false)]
    public void ExternalTableHints(ulong effective, ulong indexWord, bool statistics, bool raised)
    {
        var table = Table(TableObjectKinds.ExternalTable);
        table.Hints = new TableHintState { EffectiveFlags = effective, IndexHintWord = indexWord };
        var errors = Run(new Binder(), table, new TableBindSession { IsStatisticsQuery = statistics });
        Assert.Equal(raised, Numbers(errors).Contains(46915));
    }

    [Fact]
    public void LedgerSynonymAndInlineFunctionState()
    {
        var table = Table();
        table.AttributeByte28 = 8;
        var query = new QueryBindState();
        Run(new Binder(), table, null, query);
        Assert.Equal(0x20, query.SecurityFlags);
        table = Table();
        table.Enclosing = Table(TableObjectKinds.Synonym);
        table.Enclosing.Kind = 3;
        Run(new Binder(), table);
        Assert.Equal(0u, table.Enclosing.Kind);
        table = Table(TableObjectKinds.InlineFunction);
        table.DisplayName = "fn";
        query = new QueryBindState { ViewBlockReason = 4, ReasonNameBytes = 2 };
        Run(new Binder(), table, null, query);
        Assert.Equal((4, 2, null), (query.ViewBlockReason, query.ReasonNameBytes, query.ReasonName));
        query = new QueryBindState();
        Run(new Binder(), table, null, query);
        Assert.Equal((0x1d, 4, "fn"), (query.ViewBlockReason, query.ReasonNameBytes, query.ReasonName));
    }

    [Theory]
    [InlineData(TableObjectKinds.UserTable, 0u, 0u, "columns")]
    [InlineData(TableObjectKinds.UserTable, 2u, 2u, "columns")]
    [InlineData(TableObjectKinds.UserTable, 6u, 0u, "columns")]
    [InlineData(TableObjectKinds.UserTable, 9u, 9u, "columns")]
    [InlineData(TableObjectKinds.View, 0u, 7u, "view")]
    [InlineData(TableObjectKinds.InlineFunction, 0u, 7u, "view")]
    public void KindByType(ushort type, uint before, uint after, string loader)
    {
        var table = Table(type);
        table.Kind = before;
        var binder = new Binder();
        Run(binder, table);
        Assert.Equal(after, table.Kind);
        Assert.Contains(loader, binder.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void KindNineStaysEitherWay(bool forced)
    {
        var table = Table();
        table.Kind = 9;
        Run(new Binder { Nine = forced }, table);
        Assert.Equal(9u, table.Kind);
    }

    [Theory]
    [InlineData(0x4000ul, false, false, null, 0u)]
    [InlineData(0ul, true, false, null, 0u)]
    [InlineData(0ul, false, true, null, 0u)]
    [InlineData(0ul, false, false, 2, 0u)]
    [InlineData(0ul, false, false, 3, 7u)]
    public void ViewExpansionConditions(ulong hints, bool noExpansion, bool excluded, int? repartition, uint kind)
    {
        var table = Table(TableObjectKinds.View);
        table.Hints = new TableHintState { EffectiveFlags = hints };
        table.NoViewExpansion = noExpansion;
        table.ExcludesViewExpansion = excluded;
        Run(new Binder(), table, new TableBindSession { RepartitioningClass = repartition });
        Assert.Equal(kind, table.Kind);
    }

    [Fact]
    public void TargetKindsRemoteAndQueue()
    {
        var table = Table();
        table.InsertExecTarget = true;
        table.BulkInsertTarget = true;
        var binder = new Binder();
        Run(binder, table);
        Assert.Equal(4u, table.Kind);
        table.InsertExecTarget = false;
        Run(binder, table);
        Assert.Equal(3u, table.Kind);
        table = Table();
        table.Remote = new FakeRemote();
        binder = new Binder();
        Run(binder, table);
        Assert.Equal((3u, true), (table.Kind, binder.Calls.Contains("verify")));
        table = Table(TableObjectKinds.ServiceQueue);
        binder = new Binder();
        Run(binder, table);
        Assert.Equal((7u, false), (table.Kind, binder.Calls.Contains("columns")));
    }

    [Theory]
    [InlineData(TableObjectKinds.ExternalTable, 0u, true, true)]
    [InlineData(TableObjectKinds.ExternalTable, 0u, false, false)]
    [InlineData(TableObjectKinds.ExternalTable, 1u, true, false)]
    [InlineData(TableObjectKinds.UserTable, 0u, true, false)]
    public void VirtualColumns(ushort type, uint kind, bool flag, bool loaded)
    {
        var table = Table(type);
        table.Kind = kind;
        table.LoadsVirtualColumns = flag;
        var binder = new Binder { Marks = true };
        Run(binder, table);
        Assert.Equal(loaded, binder.Calls.Contains("virtual"));
        Assert.True(table.QueryMarked);
    }
}

public class LockHintChecksTests
{
    private static IReadOnlyList<EngineError> History(TableBinding table, TableBinding? source, Func<ICatalogAccess, uint, uint, ICatalogObject?> find, out bool? memoryOptimized)
    {
        var errors = new BindErrors();
        LockHintChecks.CheckHistoryTable(table, source, find, errors, out memoryOptimized);
        return errors.Raised;
    }

    [Theory]
    [InlineData(1ul, 4ul, false)]
    [InlineData(0x10ul, 0x40ul, false)]
    [InlineData(0x200ul, 0x100ul, false)]
    [InlineData(0x800000ul, 2ul, false)]
    [InlineData(0x1000ul, 0x20ul, false)]
    [InlineData(1ul, 0x100ul, true)]
    [InlineData(1ul, 1ul, true)]
    [InlineData(0x20ul, 0x1000ul, false)]
    public void HintGroups(ulong existing, ulong requested, bool accepted)
    {
        var hints = new TableHintState { EffectiveFlags = existing };
        Assert.Equal(accepted, LockHintChecks.TryAddEffective(hints, requested));
        Assert.Equal(accepted ? existing | requested : existing, hints.EffectiveFlags);
    }

    [Fact]
    public void ParsedMaskIsAppliedEvenWhenRefused()
    {
        var table = new TableBinding { Hints = new TableHintState { EffectiveFlags = 1 } };
        Assert.False(LockHintChecks.TryAdd(table, 4, 8));
        Assert.Equal(8ul, table.Hints.ParsedFlags);
    }

    private static FakeObject Current(bool eligible, byte attribute) =>
        new() { Relation = new FakeRelation { IsTemporalCurrentTable = eligible, Attributes = new RelationAttributes(attribute, 0) } };

    [Theory]
    [InlineData(1ul, true, 4, 1)]
    [InlineData(0x80000000ul, true, 4, 1)]
    [InlineData(0x100ul, true, 4, 1)]
    [InlineData(0x40ul, true, 4, 0)]
    [InlineData(1ul, false, 4, 0)]
    [InlineData(1ul, true, 0, 0)]
    public void HistoryHints(ulong parsed, bool eligible, byte attribute, int count)
    {
        var table = new TableBinding { Access = new FakeAccess(), Hints = new TableHintState { ParsedFlags = parsed } };
        var errors = History(table, null, (_, _, _) => Current(eligible, attribute), out var flag);
        Assert.Equal(count, errors.Count);
        Assert.Equal(eligible ? attribute == 4 : null, flag);
    }

    [Fact]
    public void HistoryLookupFailuresAndAccessSource()
    {
        var source = new TableBinding { Access = new FakeAccess(), Hints = new TableHintState { ParsedFlags = 1 } };
        Assert.Empty(History(new TableBinding(), source, (_, _, _) => null, out _));
        var errors = History(new TableBinding(), source, (_, _, _) => Current(true, 4), out _);
        Assert.Equal(new EngineError(13761, 16, 1), Assert.Single(errors));
        Assert.Throws<InvalidOperationException>(() => History(new TableBinding(), null, (_, _, _) => null, out _));
        Assert.Throws<InvalidOperationException>(() => History(source, null, (_, _, _) => new FakeObject { Relation = null }, out _));
    }
}
