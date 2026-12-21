using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class RewindRestrictionTests
{
    [Fact]
    public void Derive_IsTrueWithNoChildrenWhenNothingExcludesIt() =>
        Assert.True(RewindRestriction.Derive(false, false, []));

    [Fact]
    public void Derive_IsFalseWhenTheOperatorResolvesItself() =>
        Assert.False(RewindRestriction.Derive(true, false, [new RewindChild(3, true)]));

    [Fact]
    public void Derive_IsFalseWhenMetadataExcludesIt() =>
        Assert.False(RewindRestriction.Derive(false, true, [new RewindChild(3, true)]));

    [Fact]
    public void Derive_RequiresEveryChildOfTheKindToBeRestricted()
    {
        Assert.True(RewindRestriction.Derive(false, false, [new RewindChild(3, true), new RewindChild(3, true)]));
        Assert.False(RewindRestriction.Derive(false, false, [new RewindChild(3, true), new RewindChild(3, false)]));
    }

    [Fact]
    public void Derive_IgnoresMissingChildrenAndOtherKinds() =>
        Assert.True(RewindRestriction.Derive(false, false, [null, new RewindChild(2, false), new RewindChild(3, true)]));
}
