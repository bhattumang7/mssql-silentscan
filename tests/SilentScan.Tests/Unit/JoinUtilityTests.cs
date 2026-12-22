using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class JoinUtilityTests
{
    [Theory]
    [InlineData(0, false, false)]
    [InlineData(1, true, true)]
    [InlineData(2, true, false)]
    [InlineData(3, false, true)]
    [InlineData(4, true, false)]
    [InlineData(5, false, true)]
    [InlineData(6, true, true)]
    [InlineData(7, true, true)]
    [InlineData(8, true, true)]
    [InlineData(9, false, false)]
    public void ExposedSides(int joinType, bool first, bool second)
    {
        Assert.Equal(first, JoinUtility.SideExposed(joinType, true));
        Assert.Equal(second, JoinUtility.SideExposed(joinType, false));
        Assert.Equal(first, JoinUtility.SideExposedByIndex(joinType, 0));
        Assert.Equal(second, JoinUtility.SideExposedByIndex(joinType, 1));
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(1, false, false)]
    [InlineData(2, false, false)]
    [InlineData(3, false, false)]
    [InlineData(4, false, false)]
    [InlineData(5, false, false)]
    [InlineData(6, true, false)]
    [InlineData(7, false, true)]
    [InlineData(8, true, true)]
    [InlineData(9, false, false)]
    public void PreservedSides(int joinType, bool first, bool second)
    {
        Assert.Equal(first, JoinUtility.SidePreserved(joinType, true));
        Assert.Equal(second, JoinUtility.SidePreserved(joinType, false));
        Assert.Equal(first, JoinUtility.SidePreservedByIndex(joinType, 0));
        Assert.Equal(second, JoinUtility.SidePreservedByIndex(joinType, 1));
    }

    [Theory]
    [InlineData(0, false, false, false, false, -1)]
    [InlineData(1, false, false, false, false, 0x0e)]
    [InlineData(2, true, false, false, true, 0x13)]
    [InlineData(3, true, false, false, true, 0x14)]
    [InlineData(4, false, true, false, true, 0x15)]
    [InlineData(5, false, true, false, true, 0x16)]
    [InlineData(6, false, false, true, false, 0x11)]
    [InlineData(7, false, false, true, false, 0x12)]
    [InlineData(8, false, false, true, false, 0x10)]
    [InlineData(9, false, false, false, false, -1)]
    public void JoinClasses(int joinType, bool semi, bool anti, bool outer, bool filtering, int classNo)
    {
        Assert.Equal(semi, JoinUtility.SemiJoin(joinType));
        Assert.Equal(anti, JoinUtility.AntiSemiJoin(joinType));
        Assert.Equal(outer, JoinUtility.OuterJoin(joinType));
        Assert.Equal(filtering, JoinUtility.FilteringJoin(joinType));
        Assert.Equal(classNo, JoinUtility.ClassNoOf(joinType));
    }

    [Theory]
    [InlineData(JoinKind.Inner, 1)]
    [InlineData(JoinKind.LeftSemi, 2)]
    [InlineData(JoinKind.RightSemi, 3)]
    [InlineData(JoinKind.LeftAntiSemi, 4)]
    [InlineData(JoinKind.RightAntiSemi, 5)]
    [InlineData(JoinKind.LeftOuter, 6)]
    [InlineData(JoinKind.RightOuter, 7)]
    [InlineData(JoinKind.FullOuter, 8)]
    public void MapsTheToolKinds(JoinKind kind, int joinType) => Assert.Equal(joinType, JoinUtility.TypeOf(kind));
}
