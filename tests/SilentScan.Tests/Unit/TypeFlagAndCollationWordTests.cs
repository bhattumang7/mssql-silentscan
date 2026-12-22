using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class TypeFlagAndCollationWordTests
{
    private static TypeInfo Of(byte xvt, ushort length = 0, byte flags = 0, uint dword4 = 0, int word = 0, byte underlying = 0) =>
        new(xvt, flags, length, 0, 0, word) { Dword4 = dword4, UnencryptedXvt = underlying };

    [Theory]
    [InlineData(0x80, true, false)]
    [InlineData(0x100, false, true)]
    [InlineData(0x7f, false, false)]
    [InlineData(0x180, true, true)]
    public void CollationBitsAreRead(int word, bool utf8, bool surrogate)
    {
        Assert.Equal(utf8, CollationWordFlags.IsUtf8(word));
        Assert.Equal(surrogate, CollationWordFlags.IsSurrogateAware(word));
    }

    [Theory]
    [InlineData(0x80, true)]
    [InlineData(0x08, true)]
    [InlineData(0x00, false)]
    [InlineData(0x22, false)]
    [InlineData(0x64, true)]
    [InlineData(30 << 24, true)]
    [InlineData(1 << 24, false)]
    public void NonUnicodeCollationNeedsUtf8OrACodePage(int word, bool expected) =>
        Assert.Equal(expected, CollationWordFlags.CanCollateNonUnicode(word));

    [Fact]
    public void ShortTableEntryBeyondTheTableThrows() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => CollationWordFlags.CanCollateNonUnicode(0x65));

    [Theory]
    [InlineData(TdsTypeCode.VarChar, 0x8, false, false, true, LegacyLobRefusalReport.None)]
    [InlineData(TdsTypeCode.VarChar, 0x100, true, true, false, LegacyLobRefusalReport.Raised)]
    [InlineData(TdsTypeCode.VarChar, 0x80, false, true, false, LegacyLobRefusalReport.Printed)]
    [InlineData(TdsTypeCode.VarChar, 0x80, false, false, false, LegacyLobRefusalReport.None)]
    [InlineData(TdsTypeCode.UserDefined, 0x180, true, true, true, LegacyLobRefusalReport.None)]
    [InlineData(TdsTypeCode.Xml, 0x180, true, true, true, LegacyLobRefusalReport.None)]
    public void LegacyLobTargetIsRefusedForSurrogateOrUtf8Collations(byte xvt, int word, bool raise, bool print, bool eligible, LegacyLobRefusalReport report)
    {
        var result = LegacyLobTargetCheck.Check(Of(xvt, word: word), raise, print);
        Assert.Equal(eligible, result.Eligible);
        Assert.Equal(report, result.Report);
        Assert.Equal(report == LegacyLobRefusalReport.Printed ? 1 : 0, result.State);
    }

    [Theory]
    [InlineData(TdsTypeCode.Binary, 0, 4)]
    [InlineData(TdsTypeCode.SqlChar, 0, 4)]
    [InlineData(TdsTypeCode.VarBinary, 0, 4)]
    [InlineData(TdsTypeCode.VarChar, 1, 5)]
    [InlineData(TdsTypeCode.VarChar, 0x10, 0x10)]
    [InlineData(TdsTypeCode.NVarChar, 0, 0)]
    [InlineData(TdsTypeCode.SqlInt, 0, 0)]
    public void ForceTrimIsSetOnNarrowStringsAndBinariesOnly(byte xvt, byte flags, byte expected) =>
        Assert.Equal(expected, TypeClassPredicates.SetForceTrimOn(Of(xvt, flags: flags)).Flags);

    [Theory]
    [InlineData(TdsTypeCode.UserDefined, 0x81u, true, true)]
    [InlineData(TdsTypeCode.UserDefined, 0x82u, true, true)]
    [InlineData(TdsTypeCode.UserDefined, 0x80u, true, false)]
    [InlineData(TdsTypeCode.UserDefined, 0x100u, true, false)]
    [InlineData(TdsTypeCode.UserDefined, 0x101u, false, false)]
    [InlineData(TdsTypeCode.SqlInt, 0x81u, false, false)]
    public void SystemClrAndSpatialTypesAreRecognised(byte xvt, uint dword4, bool system, bool spatial)
    {
        Assert.Equal(system, TypeClassPredicates.IsSystemClrType(Of(xvt, dword4: dword4)));
        Assert.Equal(spatial, TypeClassPredicates.IsSpatialType(Of(xvt, dword4: dword4)));
    }

    [Theory]
    [InlineData(TdsTypeCode.SqlChar, 0xffff, true)]
    [InlineData(TdsTypeCode.VarChar, 0xffff, true)]
    [InlineData(TdsTypeCode.VarChar, 0xfffe, false)]
    [InlineData(TdsTypeCode.NVarChar, 0xffff, false)]
    [InlineData(TdsTypeCode.VarBinary, 0xffff, false)]
    public void UnlimitedNarrowStringIsCharOrVarCharAtMaximum(byte xvt, int length, bool expected) =>
        Assert.Equal(expected, TypeClassPredicates.IsUnlimitedNarrowString(Of(xvt, (ushort)length)));

    [Theory]
    [InlineData(TdsTypeCode.Text, 0, 0, true)]
    [InlineData(TdsTypeCode.VarChar, 0, 0, true)]
    [InlineData(TdsTypeCode.SqlChar, 0, 0, true)]
    [InlineData(TdsTypeCode.NVarChar, 0, TdsTypeCode.VarChar, false)]
    [InlineData(TdsTypeCode.VarBinary, 0x10, TdsTypeCode.VarChar, true)]
    [InlineData(TdsTypeCode.VarBinary, 0x10, TdsTypeCode.NVarChar, false)]
    [InlineData(TdsTypeCode.UserDefined, 0x10, TdsTypeCode.VarChar, false)]
    public void NonUnicodeStringMayBeHiddenByEncryption(byte xvt, byte flags, byte underlying, bool expected) =>
        Assert.Equal(expected, TypeClassPredicates.IsNonUnicodeStringOrEncryptedNonUnicodeString(Of(xvt, flags: flags, underlying: underlying)));

    [Fact]
    public void UnknownTypeCodeThrows() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => TypeClassPredicates.IsUnlimitedNarrowString(Of(0x02)));

    [Theory]
    [InlineData(TdsTypeCode.VarChar, true, 0, 1)]
    [InlineData(TdsTypeCode.NVarChar, true, 0, 2)]
    [InlineData(TdsTypeCode.NChar, true, 0, 2)]
    [InlineData(TdsTypeCode.Binary, true, 0, 1)]
    [InlineData(TdsTypeCode.SqlInt, true, 0, 0)]
    [InlineData(TdsTypeCode.VarChar, true, 40, 40)]
    [InlineData(TdsTypeCode.SqlVariant, true, 40, 0x1f50)]
    public void SizedConstructionSubstitutesLength(byte xvt, bool nullable, int length, int expected) =>
        Assert.Equal((ushort)expected, SizedTypeConstruction.Create(xvt, nullable, length, 0).Length);

    [Theory]
    [InlineData(TdsTypeCode.SqlChar, 77)]
    [InlineData(TdsTypeCode.NChar, 77)]
    [InlineData(TdsTypeCode.VarChar, 77)]
    [InlineData(TdsTypeCode.NVarChar, 77)]
    [InlineData(TdsTypeCode.Text, 77)]
    [InlineData(TdsTypeCode.NText, 77)]
    [InlineData(TdsTypeCode.VarBinary, 0)]
    [InlineData(TdsTypeCode.Image, 0)]
    public void SizedConstructionKeepsCollationForCharacterTypes(byte xvt, int expected) =>
        Assert.Equal(expected, SizedTypeConstruction.Create(xvt, true, 1, 77).CollationWord);

    [Fact]
    public void SizedConstructionSetsDefaultsAndNotNull()
    {
        var type = SizedTypeConstruction.Create(TdsTypeCode.DateTime, false, 8, 0);
        Assert.Equal((byte)1, type.Flags);
        Assert.Equal((byte)23, type.Precision);
        Assert.Equal((byte)3, type.Scale);
        Assert.Equal((uint)TdsTypeCode.DateTime, type.Dword4);
        Assert.Equal(ulong.MaxValue, type.Qword8);
        Assert.Equal((byte)0, SizedTypeConstruction.Create(TdsTypeCode.DateTime, true, 8, 0).Flags);
        Assert.Equal((byte)0, SizedTypeConstruction.Create(TdsTypeCode.UserDefined, true, 8, 0).Precision);
    }

    [Theory]
    [InlineData(0x00, 0x00)]
    [InlineData(0x07, 0x00)]
    [InlineData(0xff, 0xf8)]
    public void DescriptorClearsTheLowMarks(byte prior, byte expected)
    {
        var descriptor = ConversionDescriptor.FromType(Of(TdsTypeCode.SqlInt), 3, prior);
        Assert.Equal(expected, descriptor.Marks);
        Assert.Equal((byte)3, descriptor.Mode);
        Assert.Equal(0u, descriptor.Trailing);
        Assert.Equal(TdsTypeCode.SqlInt, descriptor.Type.Xvt);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public void SpatialSwitchIsNonZero(byte value, bool expected) =>
        Assert.Equal(expected, SpatialFeatureSwitch.IsEnabledInDerivedContext(value));
}
