using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ChildTypeScanTests
{
    private sealed record Leaf : ScalarOp;

    private static EngineExpr Child(byte typeCode) => new(new Leaf(), EquatableList<EngineExpr>.Empty) { ResultTypeCode = typeCode };

    private static EngineExpr Parent(params byte[] childTypes) =>
        new(new Leaf(), EquatableList.From(childTypes.Select(Child)));

    [Fact]
    public void UnknownTypeScanStartsAtTheGivenChild()
    {
        var parent = Parent(0, TdsTypeCode.TinyInt);
        Assert.True(ChildTypeScan.HasChildWithUnknownType(parent, 0));
        Assert.False(ChildTypeScan.HasChildWithUnknownType(parent, 1));
    }

    [Fact]
    public void UnknownTypeScanPastTheLastChildIsFalse()
    {
        Assert.False(ChildTypeScan.HasChildWithUnknownType(Parent(0), 1));
        Assert.False(ChildTypeScan.HasChildWithUnknownType(Parent(0), 5));
    }

    [Fact]
    public void UnknownTypeScanTreatsANegativeStartAsPastTheEnd()
    {
        Assert.False(ChildTypeScan.HasChildWithUnknownType(Parent(0), -1));
    }

    [Fact]
    public void UserDefinedChildIsFoundAtAnyPosition()
    {
        Assert.True(ChildTypeScan.HasUserDefinedChild(Parent(TdsTypeCode.TinyInt, TdsTypeCode.UserDefined)));
        Assert.False(ChildTypeScan.HasUserDefinedChild(Parent(TdsTypeCode.TinyInt, 0)));
        Assert.False(ChildTypeScan.HasUserDefinedChild(Parent()));
    }
}
