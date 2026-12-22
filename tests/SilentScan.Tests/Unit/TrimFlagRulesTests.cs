using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class TrimFlagRulesTests
{
    private static TypeInfo Of(byte xvt, byte flags = 0) => new(xvt, flags, 4, 0, 0, 0);

    [Theory]
    [InlineData(TdsTypeCode.Binary, true)]
    [InlineData(TdsTypeCode.SqlChar, true)]
    [InlineData(TdsTypeCode.NChar, true)]
    [InlineData(TdsTypeCode.VarBinary, true)]
    [InlineData(TdsTypeCode.VarChar, true)]
    [InlineData(TdsTypeCode.NVarChar, true)]
    [InlineData(TdsTypeCode.Text, false)]
    [InlineData(TdsTypeCode.SqlInt, false)]
    public void NoTrimOnlyGoesOntoStringAndBinaryTypes(byte xvt, bool expected) =>
        Assert.Equal(expected, (TrimFlagRules.SetNoTrimOn(Of(xvt)).Flags & 2) != 0);

    [Theory]
    [InlineData(TdsTypeCode.VarBinary, true)]
    [InlineData(TdsTypeCode.VarChar, true)]
    [InlineData(TdsTypeCode.Binary, true)]
    [InlineData(TdsTypeCode.SqlChar, true)]
    [InlineData(TdsTypeCode.NVarChar, false)]
    [InlineData(TdsTypeCode.NChar, false)]
    public void NoTrimOffOnlyClearsOnNarrowTypes(byte xvt, bool cleared) =>
        Assert.Equal(!cleared, (TrimFlagRules.SetNoTrimOff(Of(xvt, 2)).Flags & 2) != 0);

    [Fact]
    public void NoTrimOffLeavesAnEncryptedTypeAlone() =>
        Assert.Equal(0x12, TrimFlagRules.SetNoTrimOff(Of(TdsTypeCode.VarChar, 0x12)).Flags);

    [Theory]
    [InlineData(TdsTypeCode.VarChar, 4, true)]
    [InlineData(TdsTypeCode.VarChar, 0, false)]
    [InlineData(TdsTypeCode.NVarChar, 4, false)]
    public void ForceTrimNeedsTheFlagAndANarrowType(byte xvt, byte flags, bool expected) =>
        Assert.Equal(expected, TrimFlagRules.ForcesTrim(Of(xvt, flags)));

    [Fact]
    public void AForcedTrimSourceClearsNoTrimWhateverTheAnsiSetting()
    {
        var source = Of(TdsTypeCode.VarChar, 4);
        Assert.Equal(0, TrimFlagRules.SetAnsiTrimming(Of(TdsTypeCode.VarChar, 2), source, true).Flags);
    }

    [Fact]
    public void WithAnsiPaddingOnNothingElseChanges()
    {
        var target = Of(TdsTypeCode.VarChar, 2);
        Assert.Equal(target, TrimFlagRules.SetAnsiTrimming(target, Of(TdsTypeCode.SqlChar, 1), true));
    }

    [Fact]
    public void ACharSourceWithItsFirstBitClearsNoTrimWhenPaddingIsOff()
    {
        var target = Of(TdsTypeCode.VarChar, 2);
        Assert.Equal(0, TrimFlagRules.SetAnsiTrimming(target, Of(TdsTypeCode.SqlChar, 1), false).Flags);
        Assert.Equal(2, TrimFlagRules.SetAnsiTrimming(target, Of(TdsTypeCode.SqlChar, 0), false).Flags);
    }

    [Fact]
    public void ABinarySourceClearsNoTrimUnlessTheTargetIsCharOrVarchar()
    {
        var binary = Of(TdsTypeCode.Binary);
        Assert.Equal(0, TrimFlagRules.SetAnsiTrimming(Of(TdsTypeCode.VarBinary, 2), binary, false).Flags);
        Assert.Equal(2, TrimFlagRules.SetAnsiTrimming(Of(TdsTypeCode.VarChar, 2), binary, false).Flags);
        Assert.Equal(2, TrimFlagRules.SetAnsiTrimming(Of(TdsTypeCode.SqlChar, 2), binary, false).Flags);
    }

    [Fact]
    public void OtherSourcesChangeNothingWhenPaddingIsOff()
    {
        var target = Of(TdsTypeCode.VarChar, 2);
        Assert.Equal(target, TrimFlagRules.SetAnsiTrimming(target, Of(TdsTypeCode.SqlInt), false));
    }
}
