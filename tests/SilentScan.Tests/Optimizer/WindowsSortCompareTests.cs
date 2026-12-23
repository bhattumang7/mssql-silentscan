using SilentScan.Core.Optimizer.Engine.Cardinality;

namespace SilentScan.Tests.Optimizer;

public sealed class WindowsSortCompareTests
{
    private const uint Lower = 0x02;
    private const uint Upper = 0x12;

    private static readonly WindowsSortWeights Table = BuildTable();

    private static uint Entry(uint member, uint alphabetic, uint diacritic, uint letterCase) =>
        alphabetic | (member << 8) | (diacritic << 16) | (letterCase << 24);

    private static WindowsSortWeights BuildTable()
    {
        var entries = new uint[WindowsSortWeights.CodeUnits];
        entries[' '] = Entry(7, 2, 2, Lower);
        entries['-'] = Entry(6, 0x82, 2, Lower);
        entries['\''] = Entry(6, 0x80, 2, Lower);
        entries['1'] = Entry(0x0c, 0x21, 2, Lower);
        entries['a'] = Entry(0x0e, 0x02, 2, Lower);
        entries['A'] = Entry(0x0e, 0x02, 2, Upper);
        entries['b'] = Entry(0x0e, 0x09, 2, Lower);
        entries['\u00e1'] = Entry(0x0e, 0x02, 0x0e, Lower);
        entries['\u0301'] = Entry(1, 1, 0x0c, Lower);
        entries['\u00e6'] = Entry(2, 1, 2, Lower);
        return new WindowsSortWeights(entries);
    }

    private static int Compare(string collation, string left, string right)
    {
        Assert.True(WindowsSortCompare.TryOptions(collation, out var options));
        Assert.True(WindowsSortCompare.TryCompare(Table, options, left, right, out var sign));
        return sign;
    }

    [Theory]
    [InlineData("Latin1_General_100_CI_AS", "a", "A", 0)]
    [InlineData("Latin1_General_100_CS_AS", "a", "A", -1)]
    [InlineData("Latin1_General_100_CI_AS", "a", "a   ", 0)]
    [InlineData("Latin1_General_100_CI_AS", "a", "b", -1)]
    [InlineData("Latin1_General_100_CI_AS", "ab", "a", 1)]
    [InlineData("Latin1_General_100_CI_AS", "1", "a", -1)]
    [InlineData("Latin1_General_100_CI_AS", "a", "\u00e1", -1)]
    [InlineData("Latin1_General_100_CI_AI", "a", "\u00e1", 0)]
    [InlineData("Latin1_General_100_CI_AS", "\u00e1a", "ab", -1)]
    [InlineData("Latin1_General_100_CI_AS", "a\u0301", "a", 1)]
    [InlineData("Latin1_General_100_CI_AI", "a\u0301", "a", 0)]
    [InlineData("Latin1_General_100_CI_AS", "a\0b", "ab", 0)]
    [InlineData("Latin1_General_100_CI_AS", "a-b", "ab", 1)]
    [InlineData("Latin1_General_100_CI_AS", "ab", "a-b", -1)]
    [InlineData("Latin1_General_100_CI_AS", "a-a", "ab", -1)]
    [InlineData("Latin1_General_100_CI_AS", "a-b", "a'b", 1)]
    [InlineData("Latin1_General_100_CI_AS", "a-b", "a-b", 0)]
    public void CompareWalksPrimaryThenTheRecordedLevels(string collation, string left, string right, int expected)
    {
        Assert.Equal(expected, Compare(collation, left, right));
        Assert.Equal(-expected, Compare(collation, right, left));
    }

    [Theory]
    [InlineData("Latin1_General_CI_AS", "a", "A", 0)]
    [InlineData("Latin1_General_CS_AS", "a", "A", -1)]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", "a", "a  ", 0)]
    [InlineData("Latin1_General_CI_AS", "a", "\u00e1", -1)]
    [InlineData("Latin1_General_CI_AI", "a", "\u00e1", 0)]
    [InlineData("Latin1_General_CI_AS", "a\u0301", "a", 1)]
    [InlineData("Latin1_General_CI_AI", "a\u0301", "a", 0)]
    [InlineData("Latin1_General_CI_AS", "a-b", "ab", 1)]
    [InlineData("Latin1_General_CI_AS", "a-a", "ab", -1)]
    [InlineData("Latin1_General_CI_AS", "a-b", "a'b", 1)]
    [InlineData("Latin1_General_CI_AS", "a\0b", "ab", 0)]
    public void Version80ComparesTheSameLevels(string collation, string left, string right, int expected)
    {
        Assert.Equal(expected, Compare(collation, left, right));
        Assert.Equal(-expected, Compare(collation, right, left));
    }

    [Fact]
    public void ExpansionIsDeclined()
    {
        Assert.True(WindowsSortCompare.TryOptions("Latin1_General_100_CI_AS", out var options));
        Assert.False(WindowsSortCompare.TryCompare(Table, options, "\u00e6", "a", out _));
    }

    [Theory]
    [InlineData("Latin1_General_100_BIN2")]
    [InlineData("Japanese_XJIS_140_CI_AS")]
    [InlineData("Latin1_General_100_CI_AS_VSS")]
    [InlineData("French_CI_AS")]
    public void OtherCollationsAreNotCompared(string collation) =>
        Assert.False(WindowsSortCompare.TryOptions(collation, out _));
}
