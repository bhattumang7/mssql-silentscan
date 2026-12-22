using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ComparisonShowplanTests
{
    [Theory]
    [InlineData(1, "LT", "0,1")]
    [InlineData(2, "EQ", "0,1")]
    [InlineData(3, "LE", "0,1")]
    [InlineData(4, "GT", "0,1")]
    [InlineData(5, "NE", "0,1")]
    [InlineData(6, "GE", "0,1")]
    [InlineData(8, "IS NULL", "0")]
    [InlineData(0x10, "IS NULL", "1")]
    [InlineData(0x18, "IS NULL", "0,1")]
    [InlineData(0x20, "ONE NULL", "0,1")]
    [InlineData(0x25, "IS NOT", "0,1")]
    [InlineData(0x40, "BOTH NULL", "0,1")]
    [InlineData(0x42, "IS", "0,1")]
    [InlineData(0xc0, "BINARY IS", "0,1")]
    public void NamesTheOperatorAndItsChildren(int kind, string name, string children)
    {
        var element = ComparisonShowplan.Build(kind, index => index);

        Assert.Equal(name, element.CompareOp);
        Assert.True(element.SingleByteText);
        Assert.Equal(children, string.Join(",", element.Elements));
    }

    [Fact]
    public void LeavesOutAChildWithoutShowplan() =>
        Assert.Equal(1, Assert.Single(ComparisonShowplan.Build(2, index => index == 0 ? null : index).Elements));

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(0xc1)]
    public void RejectsAKindWithoutAName(int kind) =>
        Assert.Throws<NotSupportedException>(() => ComparisonShowplan.Build(kind, _ => null));

    [Theory]
    [InlineData(0x25, "is not")]
    [InlineData(0x42, "is")]
    public void TheMessageNamesFollowTheSameDirection(int kind, string name) =>
        Assert.Equal(name, OperatorDisplayNames.Of(ScalarClassNo.Comparison, kind));
}
