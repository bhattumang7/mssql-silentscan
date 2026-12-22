using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class EncryptionFeatureSwitchesTests
{
    [Theory]
    [InlineData(true, 0x00, true)]
    [InlineData(false, 0x04, true)]
    [InlineData(false, 0xfb, false)]
    [InlineData(false, 0x00, false)]
    public void EnclaveRulesFollowTheSwitchOrTheOverride(bool enclaveSwitch, byte overrides, bool expected) =>
        Assert.Equal(expected, new EncryptionFeatureSwitches(enclaveSwitch, false, overrides, 0).EnclaveRulesEnabled);

    [Theory]
    [InlineData(true, 0x00, 0x00, true)]
    [InlineData(false, 0x80, 0x00, true)]
    [InlineData(false, 0x7f, 0x00, false)]
    [InlineData(true, 0x00, 0x02, false)]
    [InlineData(false, 0x80, 0x02, false)]
    [InlineData(true, 0x00, 0xfd, true)]
    public void RichQueriesNeedASourceAndNoBlock(bool richSwitch, byte overrides, byte block, bool expected) =>
        Assert.Equal(expected, new EncryptionFeatureSwitches(false, richSwitch, overrides, block).RichQueriesEnabled);
}
