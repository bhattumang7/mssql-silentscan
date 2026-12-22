using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Unit;

public sealed class TableMetadataAccessorTests
{
    private static TableBinding Synonym(uint databaseId, uint objectId, TableBinding? enclosing = null) =>
        new() { TypeCode = TableObjectKinds.Synonym, DatabaseId = databaseId, ObjectId = objectId, Enclosing = enclosing };

    [Fact]
    public void TheIdentityOfATableIsItsOwn()
    {
        var table = new TableBinding { DatabaseId = 5, ObjectId = 7 };
        var notASynonym = new TableBinding { DatabaseId = 5, ObjectId = 7, Enclosing = new TableBinding { TypeCode = TableObjectKinds.View, ObjectId = 9 } };

        Assert.Equal((7u, (ushort)5), (table.LogicalIdentityObjectId, table.IdentityDatabaseId));
        Assert.Equal((7u, (ushort)5), (notASynonym.LogicalIdentityObjectId, notASynonym.IdentityDatabaseId));
    }

    [Fact]
    public void TheIdentityOfATableBoundThroughSynonymsIsTheOutermostSynonym()
    {
        var once = new TableBinding { DatabaseId = 5, ObjectId = 7, Enclosing = Synonym(6, 8) };
        var twice = new TableBinding { DatabaseId = 5, ObjectId = 7, Enclosing = Synonym(6, 8, Synonym(9, 10)) };

        Assert.Equal((8u, (ushort)6), (once.LogicalIdentityObjectId, once.IdentityDatabaseId));
        Assert.Equal((10u, (ushort)9), (twice.LogicalIdentityObjectId, twice.IdentityDatabaseId));
        Assert.True(once.IsSameObject(6, 8, 0));
    }

    [Fact]
    public void TheDuplicateTableCheckComparesTheSynonymNotItsTarget()
    {
        var session = FakeSession.Create();
        var plain = Stored(session, new TableBinding { DatabaseId = 5, ObjectId = 7, ParsedName = Names.Table("plain") });
        var aliased = Stored(session, Through(8, "alias"));
        var sink = new FakeSink();

        DuplicateTableCheck.CheckForDuplicates(plain, aliased, 0, sink);
        DuplicateTableCheck.CheckForDuplicates(aliased, plain, 0, sink);
        Assert.Empty(sink.Errors);

        var raised = Assert.Throws<EngineErrorException>(
            () => DuplicateTableCheck.CheckForDuplicates(aliased, Stored(session, Through(8, "other")), 0, sink));
        Assert.Equal(DuplicateTableCheck.SameExposedName, raised.Number);
    }

    private static TableBinding Through(uint synonymId, string name) =>
        new()
        {
            DatabaseId = 5,
            ObjectId = 7,
            Enclosing = new TableBinding { TypeCode = TableObjectKinds.Synonym, DatabaseId = 5, ObjectId = synonymId, ParsedName = Names.Table(name) },
        };

    private static TestStored Stored(FakeSession session, TableBinding table) =>
        new(session, Names.Hash()) { Table = table, SourceTable = table };

    [Theory]
    [InlineData(TableObjectKinds.UserTable, false, true)]
    [InlineData(TableObjectKinds.ExternalTable, false, true)]
    [InlineData(TableObjectKinds.InternalTable, false, true)]
    [InlineData(TableObjectKinds.SystemTable, false, true)]
    [InlineData(TableObjectKinds.View, false, false)]
    [InlineData(TableObjectKinds.MultiStatementFunction, false, false)]
    [InlineData(TableObjectKinds.MultiStatementFunction, true, true)]
    public void ATableIsOneOfTheFourTypesOrAScopeDeclaredRowset(ushort typeCode, bool declared, bool expected) =>
        Assert.Equal(expected, new TableBinding { TypeCode = typeCode, ScopeDeclared = declared }.IsTable);

    [Theory]
    [InlineData(TableObjectKinds.View, 3u, true)]
    [InlineData(TableObjectKinds.View, 0u, false)]
    [InlineData(TableObjectKinds.UserTable, 3u, false)]
    public void ALedgerViewIsAViewWithACurrentTable(ushort typeCode, uint current, bool expected) =>
        Assert.Equal(expected, new TableBinding { TypeCode = typeCode, LedgerCurrentTableId = current }.IsLedgerView);

    [Fact]
    public void ATableWithoutHintsReportsTheDefaults()
    {
        var table = new TableBinding();

        Assert.Equal((0UL, -1, 0u), (table.EffectiveHintFlags, table.TargetIndexId, table.TargetPartitionOrdinal));
        table.AdjustHintsForDmlTable();
        Assert.Null(table.Hints);
    }

    [Fact]
    public void ATableWithHintsReportsThem()
    {
        var table = new TableBinding { Hints = new TableHintState { EffectiveFlags = 0x4000, ParsedFlags = 1, TargetIndexId = 3, TargetPartitionOrdinal = 4 } };

        Assert.Equal((0x4000UL, 3, 4u), (table.EffectiveHintFlags, table.TargetIndexId, table.TargetPartitionOrdinal));
    }

    [Fact]
    public void AddingLockHintsCreatesTheHintsAndKeepsTheParsedBitsOfARefusedAdd()
    {
        var table = new TableBinding();

        Assert.True(LockHintChecks.TryAdd(table, 0x1, 0x2));
        var hints = table.Hints!;
        Assert.Equal((0x1UL, 0x2UL, -1, 0u), (hints.EffectiveFlags, hints.ParsedFlags, hints.TargetIndexId, hints.TargetPartitionOrdinal));
        Assert.False(LockHintChecks.TryAdd(table, 0x4, 0x8));
        Assert.Same(hints, table.Hints);
        Assert.Equal((0x1UL, 0xaUL), (hints.EffectiveFlags, hints.ParsedFlags));
    }

    [Theory]
    [InlineData(true, ~0x840UL, ~0x100840UL)]
    [InlineData(false, ~0x40UL, ~0x100040UL)]
    public void TheHintsOfADmlTableAreCutBackByWhetherItIsWritten(bool written, ulong effective, ulong parsed)
    {
        var table = new TableBinding
        {
            IsModificationTarget = written,
            Hints = new TableHintState { EffectiveFlags = ulong.MaxValue, ParsedFlags = ulong.MaxValue },
        };

        table.AdjustHintsForDmlTable();

        Assert.Equal((effective, parsed), (table.Hints.EffectiveFlags, table.Hints.ParsedFlags));
    }

    [Fact]
    public void MarkingATargetMarksEveryEnclosingTable()
    {
        var synonym = Synonym(5, 8);
        var table = new TableBinding { Enclosing = synonym };

        table.MarkModificationTarget();

        Assert.True(table.IsModificationTarget && synonym.IsModificationTarget);
    }

    [Fact]
    public void ACopyHasItsOwnHints()
    {
        var source = new TableBinding { Hints = new TableHintState { EffectiveFlags = 0x40, TargetIndexId = 2 } };

        var copy = source.Copy();
        copy.AdjustHintsForDmlTable();

        Assert.NotSame(source.Hints, copy.Hints);
        Assert.Equal((0x40UL, 0UL, 2), (source.Hints.EffectiveFlags, copy.Hints!.EffectiveFlags, copy.Hints.TargetIndexId));
        Assert.Null(new TableBinding().Copy().Hints);
    }

    [Fact]
    public void ACopyOfKindSixSharesTheHintsAndKeepsNeitherTheTypeNorTheIds()
    {
        var source = CopySource(6, TableObjectKinds.UserTable);

        var copy = source.Copy();

        Assert.Same(source.Hints, copy.Hints);
        Assert.Equal(
            ((ushort)0, 0u, 0u, 0u, false, true),
            (copy.TypeCode, copy.DatabaseId, copy.ObjectId, copy.LedgerCurrentTableId, copy.IsModificationTarget, copy.ScopeDeclared));
        Assert.Null(copy.Enclosing);
        Assert.Null(copy.Found);
    }

    [Fact]
    public void ACopyOfKindSixOfASynonymReattachesItsObject()
    {
        var source = CopySource(6, TableObjectKinds.Synonym);

        var copy = source.Copy();

        Assert.Equal((TableObjectKinds.Synonym, 5u, 7u, 3u), (copy.TypeCode, copy.DatabaseId, copy.ObjectId, copy.LedgerCurrentTableId));
        Assert.Same(source.Found, copy.Found);
    }

    [Fact]
    public void ACopyOfAnyOtherKindKeepsTheFieldsAndHasItsOwnHints()
    {
        var source = CopySource(0, TableObjectKinds.UserTable);

        var copy = source.Copy();

        Assert.NotSame(source.Hints, copy.Hints);
        Assert.Equal(
            (TableObjectKinds.UserTable, 5u, 7u, 3u, true, true),
            (copy.TypeCode, copy.DatabaseId, copy.ObjectId, copy.LedgerCurrentTableId, copy.IsModificationTarget, copy.ScopeDeclared));
        Assert.Same(source.Enclosing, copy.Enclosing);
        Assert.Same(source.Found, copy.Found);
    }

    [Fact]
    public void ACopyTakesTheMappedEnclosingTable()
    {
        var source = CopySource(0, TableObjectKinds.UserTable);
        var mapped = new TableBinding();

        Assert.Same(mapped, source.Copy(table => ReferenceEquals(table, source.Enclosing) ? mapped : null).Enclosing);
        Assert.Same(source.Enclosing, source.Copy(_ => null).Enclosing);
    }

    [Fact]
    public void TheTargetCopyMapCopiesASynonymBeforeTheTableBoundThroughIt()
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", "CREATE TABLE dbo.t(id int);")]);
        var map = new TargetCopyMap(new QueryBindState(), BindColumnSession.For(BindSession.For(catalog)));
        var synonym = new TableBinding { TypeCode = TableObjectKinds.Synonym };
        var source = new TableBinding { Kind = 10, Enclosing = synonym };

        var copy = map.CopyTable(source);

        Assert.NotSame(synonym, copy.Enclosing);
        Assert.Same(map.RemapTable(synonym), copy.Enclosing);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void TheTargetCopyMapCopiesAnUnmappedEnclosingTableOnlyWhenItSharesItsColumns(bool sharesColumns, bool copied)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", "CREATE TABLE dbo.t(id int);")]);
        var map = new TargetCopyMap(new QueryBindState(), BindColumnSession.For(BindSession.For(catalog)));
        var enclosing = new TableBinding { TypeCode = TableObjectKinds.View, SharesColumnReferences = sharesColumns };

        var copy = map.CopyTable(new TableBinding { Kind = 10, Enclosing = enclosing });

        Assert.Equal(copied, !ReferenceEquals(enclosing, copy.Enclosing));
        Assert.Same(copied ? map.RemapTable(enclosing) : enclosing, copy.Enclosing);
    }

    private static TableBinding CopySource(uint kind, ushort typeCode) =>
        new()
        {
            Kind = kind,
            TypeCode = typeCode,
            DatabaseId = 5,
            ObjectId = 7,
            LedgerCurrentTableId = 3,
            IsModificationTarget = true,
            ScopeDeclared = true,
            Found = new FakeObject(),
            Hints = new TableHintState(),
            Enclosing = new TableBinding { TypeCode = TableObjectKinds.View },
        };

    [Theory]
    [InlineData(null, false, false)]
    [InlineData((byte)0, false, true)]
    [InlineData((byte)0, true, true)]
    [InlineData((byte)2, false, false)]
    [InlineData((byte)4, false, true)]
    [InlineData((byte)4, true, false)]
    [InlineData((byte)6, false, false)]
    public void AnInsteadOfInsertTriggerCountsUnlessDisabledOrSkippedForReplication(byte? flags, bool replication, bool expected)
    {
        var table = new TableBinding { Found = new FakeObject { Relation = new FakeRelation { InsteadOfInsertTriggerFlags = flags } } };

        Assert.Equal(expected, table.HasInsteadOfInsertTrigger(replication));
    }

    [Fact]
    public void ATableWithoutAnObjectOrRelationHasNoTrigger()
    {
        Assert.False(new TableBinding().HasInsteadOfInsertTrigger(false));
        Assert.False(new TableBinding { Found = new FakeObject { Relation = null } }.HasInsteadOfInsertTrigger(false));
    }
}
