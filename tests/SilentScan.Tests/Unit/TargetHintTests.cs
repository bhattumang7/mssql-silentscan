using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Unit;

public sealed class TargetHintTests
{
    private const string Ddl = "CREATE TABLE dbo.a(id int NOT NULL, k int NULL, v int NULL);";

    [Theory]
    [InlineData(0x1000UL, 0x1000UL, 0x20UL, new[] { 4138, 4138 })]
    [InlineData(0x8UL, 0x8UL, 0UL, new int[0])]
    [InlineData(0x80UL, 0x80UL, 0UL, new[] { 367 })]
    public void TargetHintsAreAddedToBothCursors(ulong effective, ulong parsed, ulong existing, int[] numbers)
    {
        var errors = new BindErrors();
        var write = Table(existing);
        var read = Table(0);

        TargetHintPropagation.Propagate(
            new TableHintState { EffectiveFlags = effective, ParsedFlags = parsed },
            write,
            read,
            () => errors.Raised.Count > 0,
            errors);

        Assert.Equal(numbers, Numbers(errors));
        Assert.Equal(numbers.Length == 0 ? effective : 0UL, read.EffectiveHintFlags);
    }

    [Fact]
    public void ATargetWithoutHintsAddsNone()
    {
        var errors = new BindErrors();
        var write = Table(0x8);
        var read = Table(0x4);

        TargetHintPropagation.Propagate(null, write, read, () => false, errors);

        Assert.Equal((0x8UL, 0x4UL), (write.EffectiveHintFlags, read.EffectiveHintFlags));
        Assert.Empty(errors.Raised);
    }

    [Fact]
    public void TheReadCursorIsLinkedToTheWriteCursor()
    {
        var write = Table(0);
        var read = Table(0);

        TargetHintPropagation.LinkReadCursor(write, read);

        Assert.Equal(2, read.UnionCursorState);
        Assert.Same(read, write.CursorPeer);
        Assert.Same(write, read.CursorPeer);
    }

    [Fact]
    public void PropagatedLockHintsReachTheTable()
    {
        var errors = new BindErrors();
        var table = Table(0);
        var source = Table(0x4008);
        source.AttributeByte21A = 1;

        table.PropagateHints(source, (_, _, _) => null, errors);

        Assert.Equal((0x8UL, (byte)1), (table.EffectiveHintFlags, table.AttributeByte21A));
        Assert.Empty(errors.Raised);
    }

    [Theory]
    [InlineData(0x2000UL, 0UL, 0x2000UL, new int[0])]
    [InlineData(0x1000UL, 0x20UL, 0x20UL, new[] { 4138, 4138 })]
    [InlineData(0x8UL, 0x40000UL, 0x40000UL, new int[0])]
    public void PropagationFollowsTheSourceAndTargetFlags(ulong source, ulong target, ulong result, int[] numbers)
    {
        var errors = new BindErrors();
        var table = Table(target);

        table.PropagateHints(Table(source), (_, _, _) => null, errors);

        Assert.Equal((result, numbers.Length), (table.EffectiveHintFlags & result, errors.Raised.Count));
        Assert.Equal(numbers, Numbers(errors));
    }

    [Fact]
    public void AHintOnAClrFunctionThroughAViewIsReported()
    {
        var errors = new BindErrors();
        var table = Table(0);
        table.TypeCode = TableObjectKinds.ClrFunction;

        table.PropagateHints(Table(0x8), (_, _, _) => null, errors);

        Assert.Equal([4139], Numbers(errors));
    }

    [Theory]
    [InlineData(0x400000UL, 0U, new[] { 8171, 200 })]
    [InlineData(0x2000000UL, 3U, new[] { 4144, 200 })]
    public void InsertOnlyHintsAreRefusedOnADeleteOrUpdateTarget(ulong flags, uint kind, int[] numbers)
    {
        var errors = new BindErrors();
        var table = Table(flags);
        table.Kind = kind;

        Assert.Throws<EngineErrorException>(() => ModificationTargetChecks.CheckTargetHints(table, BoundClassCode.DeleteQuery, default, errors));

        Assert.Equal(numbers, Numbers(errors));
    }

    [Theory]
    [InlineData(false, false, 33439, 1)]
    [InlineData(true, false, 33440, 2)]
    [InlineData(false, true, 0, 0)]
    public void IgnoreConstraintsOnAFileTableBulkInsert(bool second, bool allowed, int number, int state)
    {
        var errors = new BindErrors();
        var table = Table(0x200000);
        table.AttributeByte70 = 1;
        var facts = new TargetSetupFacts(true, true, second, allowed, false);

        ModificationTargetChecks.CheckTargetHints(table, BoundClassCode.DeleteQuery, facts, errors);

        var expected = number == 0 ? Array.Empty<(int, int?)>() : new (int, int?)[] { (number, state) };
        Assert.Equal(expected, errors.Raised.Select(raised => (raised.Number, raised.State)));
    }

    [Fact]
    public void OutputOnAPartitionedViewTargetIsRefused()
    {
        var errors = new BindErrors();
        var table = Table(0);
        table.IsPartitionedViewTarget = true;

        ModificationTargetChecks.CheckPartitionedViewOutput(table, false, errors);
        Assert.Throws<EngineErrorException>(() => ModificationTargetChecks.CheckPartitionedViewOutput(table, true, errors));

        Assert.Equal([489, 489], Numbers(errors));
    }

    [Theory]
    [InlineData(true, new[] { 8171 })]
    [InlineData(false, new int[0])]
    public void NoExpandIsRefusedOnAnInsertTarget(bool insert, int[] numbers)
    {
        var errors = new BindErrors();

        ModificationTargetChecks.CheckInsertNoExpand(Table(0x4000), new TargetSetupFacts(insert, false, false, false, false), errors);

        Assert.Equal(numbers, Numbers(errors));
    }

    [Theory]
    [InlineData(2, 0, false, new[] { 8171 })]
    [InlineData(1, 0, false, new int[0])]
    [InlineData(2, 0x10, false, new int[0])]
    [InlineData(2, 0, true, new int[0])]
    public void NoExpandIsRefusedOnAReadCursor(int state, int bits, bool skips, int[] numbers)
    {
        var errors = new BindErrors();
        var table = Table(0x4000);
        table.UnionCursorState = state;
        table.AttributeByte21C = (byte)bits;

        ModificationTargetChecks.CheckReadCursorNoExpand(table, new TargetSetupFacts(false, false, false, false, skips), errors);

        Assert.Equal(numbers, Numbers(errors));
    }

    [Theory]
    [InlineData(false, false, 4418)]
    [InlineData(false, true, 4417)]
    [InlineData(true, false, 4403)]
    [InlineData(true, true, 4426)]
    public void ColumnsThatCannotBePulledMakeTheTargetNotUpdatable(bool viewAnchor, bool flag, int number)
    {
        var errors = new BindErrors();

        ModificationTargetChecks.CheckPulledColumns(1, flag, viewAnchor, errors);
        var raised = Assert.Throws<EngineErrorException>(() => ModificationTargetChecks.CheckPulledColumns(0, flag, viewAnchor, errors));

        Assert.Equal(number, raised.Number);
    }

    [Fact]
    public void EveryUnionMemberBecomesAWriteCursor()
    {
        var errors = new BindErrors();
        var member = Table(0x840);

        ModificationTargetChecks.SetUpUnionWriteCursor([member], new BindSettings(), errors);

        Assert.Equal((1, 0UL, (byte)8), (member.UnionCursorState, member.EffectiveHintFlags, member.AttributeByte21A));
    }

    [Theory]
    [InlineData(0x400000UL, BoundClassCode.SelectQuery, 0, new[] { 8171 })]
    [InlineData(0x200000UL, 0xfc, 0, new int[0])]
    [InlineData(0x200000UL, 0xfb, 1, new int[0])]
    [InlineData(0x200000UL, 0xfb, 0, new[] { 8171 })]
    [InlineData(0x2000000UL, BoundClassCode.SelectQuery, 0, new int[0])]
    public void OptimizerHintsRefuseIgnoreHints(ulong flags, int queryClass, int bits, int[] numbers)
    {
        var errors = new BindErrors();
        var table = Table(flags);
        table.AttributeByte21A = (byte)bits;

        TablePreparation.CheckOptimizerHints(table, queryClass, errors);

        Assert.Equal(numbers, Numbers(errors));
    }

    [Theory]
    [InlineData(0x900UL, true)]
    [InlineData(0x840UL, true)]
    [InlineData(0x880UL, true)]
    [InlineData(0xa00UL, false)]
    [InlineData(0x802UL, false)]
    [InlineData(0x100UL, false)]
    public void ReadPastNeedsReadCommittedOrRepeatableRead(ulong flags, bool refused)
    {
        var errors = new BindErrors();

        TablePreparation.CheckReadPastIsolation(Table(flags), errors);

        Assert.Equal(refused ? "650" : "", string.Join(",", Numbers(errors)));
    }

    [Theory]
    [InlineData("k", new int[0])]
    [InlineData("id", new[] { 362 })]
    [InlineData("zz", new[] { 362 })]
    [InlineData("k,id", new[] { 365, 365, 362 })]
    [InlineData("k,v", new[] { 365, 365 })]
    public void SeekColumnsMustFormAPrefixOfTheKey(string columns, int[] numbers)
    {
        var errors = new BindErrors();
        var definition = Catalog().Find("dbo.a")!;
        var index = new CatalogIndex("i1", CatalogIndexKind.Index, false, ["k"], ["v"]);

        IndexHintResolution.CheckSeekColumns(index, columns.Split(','), definition, StringComparer.OrdinalIgnoreCase, new TableBinding { DisplayName = "a" }, errors);

        Assert.Equal(numbers, Numbers(errors));
    }

    [Theory]
    [InlineData("nope", new[] { 308 })]
    [InlineData("px", new[] { 309 })]
    [InlineData("dis", new[] { 315 })]
    [InlineData("sp", new int[0])]
    [InlineData("sp,sp2", new[] { 12010 })]
    [InlineData("i1,sp,i2", new[] { 12010 })]
    [InlineData("0", new int[0])]
    [InlineData("0,0", new int[0])]
    [InlineData("0,i1", new[] { 8622 })]
    [InlineData("1", new[] { 307 })]
    [InlineData("9", new[] { 307 })]
    [InlineData("4", new[] { 316 })]
    public void IndexHintsResolveAgainstTheTable(string hinted, int[] numbers)
    {
        var errors = new BindErrors();
        var hints = new TableHintState();
        foreach (var item in hinted.Split(','))
        {
            hints.AddIndexHint(int.TryParse(item, System.Globalization.CultureInfo.InvariantCulture, out var id)
                ? new IndexHint(null, id)
                : new IndexHint(item, -1));
        }

        IndexHintResolution.Resolve(Indexed(hints), StringComparer.OrdinalIgnoreCase, errors);

        Assert.Equal(numbers, Numbers(errors));
    }

    [Theory]
    [InlineData("cs", 366)]
    [InlineData("sp", 363)]
    public void ForceSeekIsRefusedOnSpecialIndexes(string name, int number)
    {
        var errors = new BindErrors();
        var hints = new TableHintState();
        hints.AddIndexHint(new IndexHint(name, -1));
        hints.SetSeekColumns(["k"], errors);

        IndexHintResolution.Resolve(Indexed(hints), StringComparer.OrdinalIgnoreCase, errors);

        Assert.Equal(number, errors.Raised[0].Number);
    }

    [Fact]
    public void TheFirstHintAndTheIndexIdsComeFromTheTable()
    {
        var hints = new TableHintState();
        hints.AddIndexHint(new IndexHint("cs", -1));
        var table = Indexed(hints);

        Assert.Equal("cs", IndexHintResolution.FirstHint(table)!.Name);
        Assert.Equal((5, -1, 5), (
            IndexHintResolution.IdOfName(table, "cs", StringComparer.OrdinalIgnoreCase),
            IndexHintResolution.IdOfName(table, "nope", StringComparer.OrdinalIgnoreCase),
            IndexHintResolution.ColumnstoreId(table)));
    }

    private static DatabaseCatalog Catalog() => CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Ddl)]);

    private static TableBinding Indexed(TableHintState hints)
    {
        var catalog = Catalog();
        CatalogIndex Index(string name, int id) => new(name, CatalogIndexKind.Index, false, ["k"], [], IndexId: id);
        catalog.AddOrReplace(catalog.Find("dbo.a")! with
        {
            Indexes =
            [
                Index("i1", 2),
                Index("i2", 3),
                Index("dis", 4) with { IsDisabled = true },
                Index("cs", 5) with { IsColumnstore = true },
                Index("px", 256000) with { IsXmlIndex = true },
                Index("sp", 384000) with { IsSpatialIndex = true },
                Index("sp2", 384001) with { IsSpatialIndex = true },
            ],
        });
        return new TableBinding { Found = new ScannedCatalogAccess(catalog).FindObject("dbo.a"), Hints = hints, DisplayName = "a" };
    }

    private static TableBinding Table(ulong flags) => new()
    {
        TypeCode = TableObjectKinds.UserTable,
        DisplayName = "a",
        Hints = flags == 0 ? null : new TableHintState { EffectiveFlags = flags, ParsedFlags = flags },
    };

    private static int[] Numbers(BindErrors errors) => [.. errors.Raised.Select(raised => raised.Number)];
}
