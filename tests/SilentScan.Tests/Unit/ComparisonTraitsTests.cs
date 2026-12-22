using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ComparisonTraitsTests
{
    private const byte ByteOrdered = 8;

    private const byte NotNull = 1;

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(5, false)]
    [InlineData(0x25, true)]
    [InlineData(0x42, true)]
    [InlineData(0xc0, false)]
    public void TheBitResultIsNotNullOnlyForIsAndIsNot(int kind, bool notNull)
    {
        var type = ComparisonTraits.ResultType(kind);
        Assert.Equal(TdsTypeCode.Bit, type.Xvt);
        Assert.Equal(notNull, (type.Flags & NotNull) != 0);
        Assert.Equal(type, new BoundComparison("arena", kind).Type);
    }

    [Theory]
    [InlineData(0x25, true)]
    [InlineData(0x42, true)]
    [InlineData(0xc0, true)]
    [InlineData(2, false)]
    [InlineData(5, false)]
    public void NullSafeKinds(int kind, bool expected) => Assert.Equal(expected, ComparisonTraits.IsNullSafe(kind));

    [Theory]
    [InlineData(0x42, 0, 0x1f, true)]
    [InlineData(0x25, 0, 0x1f, true)]
    [InlineData(2, 0, 0x1f, false)]
    [InlineData(0x42, 0, 0x38, false)]
    [InlineData(0x42, 0, 0xf0, false)]
    [InlineData(2, ByteOrdered, 0xf0, true)]
    [InlineData(5, ByteOrdered, 0xf0, true)]
    [InlineData(1, ByteOrdered, 0xf0, true)]
    [InlineData(0x42, ByteOrdered, 0x38, true)]
    public void UserTypeOperators(int kind, byte flags, byte other, bool allowed)
    {
        var udt = new TypeInfo(TdsTypeCode.UserDefined, flags, 16, 0, 0, 0);
        var second = new TypeInfo(other, 0, 4, 0, 0, 0);

        var result = ComparisonTraits.UdtOperatorResult(kind, udt, second, false, _ => true);

        Assert.Equal(allowed, result.HasValue);
        if (result is { } type)
        {
            Assert.Equal(TdsTypeCode.Bit, type.Xvt);
            Assert.Equal(0, type.Flags & NotNull);
        }
    }

    [Theory]
    [InlineData(0x10, false, true)]
    [InlineData(0, true, true)]
    [InlineData(0, false, false)]
    public void IgnoreForAncestorsComesFromTheNodeOrAChild(byte state, bool childAnswer, bool expected)
    {
        var comparison = new BoundComparison("arena", 2) { State = state };
        var child = new BoundExpression(new BoundComparison("arena", 2));
        var node = new BoundExpression(comparison, child, null);

        Assert.Equal(expected, ComparisonTraits.DeriveIgnoreForAncestors(node, _ => childAnswer));
    }
}
