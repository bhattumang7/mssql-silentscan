using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ServerFeatureGatesTests
{
    [Theory]
    [InlineData(0x00, false, false, 1, true)]
    [InlineData(0xef, false, false, 1, true)]
    [InlineData(0x10, false, false, 1, false)]
    [InlineData(0x00, true, true, 1, false)]
    [InlineData(0x00, true, false, 1, true)]
    [InlineData(0x00, false, true, 1, true)]
    [InlineData(0x00, false, false, 0, false)]
    public void DistributedFeaturesNeedEveryCondition(byte block, bool hasFlags, bool hidden, int word, bool expected) =>
        Assert.Equal(expected, ServerFeatureGates.DistributedFeaturesExposed(new DistributedFeatureSettings(block, hasFlags, hidden, word)));

    [Theory]
    [InlineData(true, 0x00, true)]
    [InlineData(false, 0x10, true)]
    [InlineData(false, 0xef, false)]
    public void BlockingStatisticsFollowTheSwitchOrTheOverride(bool blocking, byte overrides, bool expected) =>
        Assert.Equal(expected, ServerFeatureGates.BlockingStatisticsForExternalData(new ExternalStatisticsSettings(blocking, overrides)));

    [Fact]
    public void TheHidingTraceFlagIsTenThousandAndFour() => Assert.Equal(10004, ServerFeatureGates.SessionHideTraceFlag);
}
