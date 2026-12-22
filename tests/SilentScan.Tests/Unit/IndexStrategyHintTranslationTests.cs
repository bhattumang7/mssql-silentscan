using SilentScan.Core.Optimizer.Engine.Rules;

namespace SilentScan.Tests.Unit;

public sealed class IndexStrategyHintTranslationTests
{
    private static IndexStrategyHintResult Translate(ulong flags, IndexStrategyHintStatement? statement = null) =>
        IndexStrategyHintTranslation.Translate(new IndexStrategyHintSource(flags), statement ?? new IndexStrategyHintStatement());

    [Theory]
    [InlineData(0x10UL, 0x201UL)]
    [InlineData(8UL, 1UL)]
    [InlineData(4UL, 2UL)]
    [InlineData(1UL, 4UL)]
    [InlineData(0x100UL, 0x80UL)]
    [InlineData(0x200UL, 0x10UL)]
    [InlineData(0x800000UL, 0x20UL)]
    [InlineData(2UL, 0x40UL)]
    [InlineData(0x80UL, 0x10000UL)]
    [InlineData(0x40UL, 8UL)]
    [InlineData(0x1000UL, 0x200UL)]
    [InlineData(0x400UL, 0x1000UL)]
    [InlineData(0x800UL, 0x2000UL)]
    [InlineData(0x2000UL, 0x4000UL)]
    [InlineData(0x8000UL, 0x20000UL)]
    [InlineData(0x10000UL, 0x80000UL)]
    [InlineData(0x20000UL, 0x40000UL)]
    [InlineData(0x80000UL, 0x200000UL)]
    [InlineData(0x20000000UL, 0x8000000UL)]
    [InlineData(0x1000000000UL, 0x100000000UL)]
    [InlineData(0x4000000UL, 0x4000000UL)]
    [InlineData(0x40000000UL, 0x10000000UL)]
    [InlineData(0x20UL, 0x400UL)]
    [InlineData(0x1020UL, 0x200UL)]
    [InlineData(0x21UL, 0x404UL)]
    [InlineData(0x60UL, 0x400UL)]
    public void ParserBitsBecomeOptimizerBits(ulong parser, ulong optimizer) =>
        Assert.Equal(optimizer, Translate(parser).Hints!.Flags);

    [Fact]
    public void ForceSeekAndForceScanAreReported()
    {
        var result = Translate(0x44000000);

        Assert.True(result.MarksForceSeek);
        Assert.True(result.MarksForceScan);
    }

    [Fact]
    public void NothingToSayGivesNoHintObject()
    {
        Assert.Null(IndexStrategyHintTranslation.Translate(null, new IndexStrategyHintStatement()).Hints);
        Assert.Null(Translate(0).Hints);
        Assert.Null(Translate(1, new IndexStrategyHintStatement { TableField10 = 2 }).Hints);
        Assert.Null(Translate(1, new IndexStrategyHintStatement { TableByte21A = 2 }).Hints);
        Assert.Null(Translate(1, new IndexStrategyHintStatement { TableByte219 = 4 }).Hints);
    }

    [Fact]
    public void TheStatementCanForceASeek()
    {
        var statement = new IndexStrategyHintStatement { QueryForcesSeek = true };

        Assert.Equal(0x4000000UL, IndexStrategyHintTranslation.Translate(null, statement).Hints!.Flags);
        Assert.Null(Translate(
            0x4000000,
            new IndexStrategyHintStatement { HasQueryHintBlock = true, QueryHintBlockField18Set = true }).Hints);
        Assert.Equal(0x4000000UL, Translate(
            0,
            new IndexStrategyHintStatement { HasQueryHintBlock = true, QueryHintForcesSeek = true }).Hints!.Flags);
    }

    [Theory]
    [InlineData(0xfc, 0, 0x1800000UL)]
    [InlineData(0xfb, 1, 0x1800000UL)]
    [InlineData(0xfb, 0, 0UL)]
    public void IgnoreHintsNeedAnInsertStatement(int queryClass, int byte21A, ulong expected)
    {
        var result = Translate(
            0x600000,
            new IndexStrategyHintStatement { QueryClass = queryClass, TableByte21A = (byte)byte21A });

        Assert.Equal(expected, result.Hints?.Flags ?? 0);
    }

    [Fact]
    public void SeekColumnsAndRequestedBulkImportKeepTheObject()
    {
        var seek = IndexStrategyHintTranslation.Translate(
            new IndexStrategyHintSource(0) { SeekColumnCount = 2, SampleValue = 50f, Value14 = 7 },
            new IndexStrategyHintStatement()).Hints!;
        var bulk = IndexStrategyHintTranslation.Translate(
            new IndexStrategyHintSource(0) { HasBulkImport = true },
            new IndexStrategyHintStatement { WantsBulkImport = true }).Hints!;

        Assert.Equal((2U, 50f, 7U), (seek.Value30, seek.SampleValue, seek.Value1C));
        Assert.True(bulk.HasValue20);
        Assert.Equal(0x8000UL, Translate(0, new IndexStrategyHintStatement { TableForcesIndexHint = true }).Hints!.Flags);
        Assert.Equal(0x8000UL, Translate(
            0,
            new IndexStrategyHintStatement { TableField2F0 = 2, QueryField198Set = true }).Hints!.Flags);
    }

    [Fact]
    public void DerivedAndSystemTablesStripHintBits()
    {
        Assert.Null(Translate(
            0x1000,
            new IndexStrategyHintStatement { TableField40 = 4 }).Hints);
        Assert.Null(Translate(0x40, new IndexStrategyHintStatement { ObjectTypeCode = 0x2055, TableByte6B = 4 }).Hints);
    }
}
