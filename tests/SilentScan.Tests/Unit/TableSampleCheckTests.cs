using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class TableSampleCheckTests
{
    private static SampleOperand Integer(long value) => new(true, 0x38, 0, value);

    [Fact]
    public void FirstError_APlainTableWithAPositiveRowCount_HasNone()
    {
        Assert.Null(TableSampleCheck.FirstError(new TableSampleFacts { Size = Integer(10) }));
    }

    [Theory]
    [InlineData(101.0, 476)]
    [InlineData(-1.0, 476)]
    [InlineData(100.0, 0)]
    [InlineData(0.0, 0)]
    public void FirstError_PercentOutsideZeroToOneHundred_Is476(double percent, int expected)
    {
        var error = TableSampleCheck.FirstError(new TableSampleFacts { SizeIsPercent = true, Size = new SampleOperand(true, 0x3e, 0, percent) });

        Assert.Equal(expected == 0 ? null : expected, error);
    }

    [Theory]
    [InlineData(0, 479)]
    [InlineData(-5, 479)]
    [InlineData(1, 0)]
    public void FirstError_ARowCountThatIsNotPositive_Is479(long rows, int expected)
    {
        Assert.Equal(expected == 0 ? null : expected, TableSampleCheck.FirstError(new TableSampleFacts { Size = Integer(rows) }));
    }

    [Theory]
    [InlineData((byte)0x6c, (byte)1, 477)]
    [InlineData((byte)0x6c, (byte)0, 0)]
    [InlineData((byte)0x3e, (byte)0, 477)]
    [InlineData((byte)0xa7, (byte)0, 477)]
    [InlineData((byte)0x7f, (byte)0, 0)]
    public void FirstError_ARowCountThatIsNotAnInteger_Is477(byte xvt, byte scale, int expected)
    {
        var error = TableSampleCheck.FirstError(new TableSampleFacts { Size = new SampleOperand(true, xvt, scale, 5) });

        Assert.Equal(expected == 0 ? null : expected, error);
    }

    [Fact]
    public void FirstError_ASeedChecksLikeARowCountAndNeverChecksTheTable()
    {
        var facts = new TableSampleFacts { IsPlainTable = false, Seed = Integer(0) };

        Assert.Equal(479, TableSampleCheck.FirstError(facts));
    }

    [Fact]
    public void FirstError_TheTableKindIsCheckedBeforeTheValue()
    {
        Assert.Equal(494, TableSampleCheck.FirstError(new TableSampleFacts { IsPlainTable = false, Size = Integer(0) }));
        Assert.Equal(481, TableSampleCheck.FirstError(new TableSampleFacts { IsExternal = true, Size = Integer(0) }));
        Assert.Equal(10794, TableSampleCheck.FirstError(new TableSampleFacts { IsMemoryOptimized = true, IsPlainTable = false, Size = Integer(0) }));
    }

    [Fact]
    public void FirstError_AStatisticsQueryOnAMemoryOptimizedTable_IsExempt()
    {
        Assert.Null(TableSampleCheck.FirstError(new TableSampleFacts { IsMemoryOptimized = true, IsStatisticsQuery = true, Size = Integer(10) }));
    }

    [Fact]
    public void FirstError_WhenTheQueryAlreadyHasErrors_ValuesAreNotChecked()
    {
        Assert.Null(TableSampleCheck.FirstError(new TableSampleFacts { QueryHasErrors = true, Size = Integer(0) }));
    }
}
