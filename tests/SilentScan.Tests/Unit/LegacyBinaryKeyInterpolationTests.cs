using SilentScan.Core.Optimizer.Engine.Cardinality;

namespace SilentScan.Tests.Unit;

public sealed class LegacyBinaryKeyInterpolationTests
{
    [Theory]
    [InlineData(EngineSqlSortOrder.RawBinarySortId, "1000", "1020", "1080", 0.25)]
    [InlineData(EngineSqlSortOrder.WideBinary2SortId, "6100", "6200", "6500", 0.25)]
    [InlineData(EngineSqlSortOrder.BinarySortId, "61", "62", "65", 0.25)]
    [InlineData(EngineSqlSortOrder.RawBinarySortId, "0100", "0500", "0200", 1.0)]
    [InlineData(EngineSqlSortOrder.RawBinarySortId, "10", "20", "1000", 0.5)]
    public void BinaryKeys_InterpolateOverTheirRawBytes(int sortId, string low, string value, string high, double expected)
    {
        Assert.True(EngineSqlSortOrder.TryInterpolateLegacy(
            sortId,
            Convert.FromHexString(low),
            Convert.FromHexString(value),
            Convert.FromHexString(high),
            out var fraction));

        Assert.Equal(expected, fraction, 12);
    }

    [Fact]
    public void UniqueIdentifierKeys_PutTheLastSixBytesFirst()
    {
        var bytes = EngineSqlSortOrder.GuidKeyBytes(Guid.Parse("00000000-0000-0000-0000-000000000001"));

        Assert.Equal("00000000000100000000000000000000", Convert.ToHexString(bytes));
    }
}
