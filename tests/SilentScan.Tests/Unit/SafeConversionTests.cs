using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class SafeConversionTests
{
    private sealed class Environment : ISafeConversionEnvironment
    {
        public bool UsesCorrectDateTimeConversion { get; init; }

        public int CodePageOfCollation(int collationWord) => CollationClassification.CodePageOfCollation(collationWord);
    }

    private static readonly Environment Default = new();

    private static int Word(string name)
    {
        Assert.True(CollationWords.TryGet(name, out var word));
        return word;
    }

    private static TypeInfo Fixed(byte xvt, ushort length = 0, byte precision = 0, byte scale = 0) => new(xvt, 0, length, precision, scale, 0);

    private static TypeInfo Text(byte xvt, ushort length, string collation = "Latin1_General_CI_AS") => new(xvt, 0, length, 0, 0, Word(collation));

    [Fact]
    public void Check_AcceptsWideningIntegers()
    {
        Assert.True(SafeConversion.Check(Fixed(TdsTypeCode.SmallInt, 2), Fixed(TdsTypeCode.SqlInt, 4), Default));
        Assert.False(SafeConversion.Check(Fixed(TdsTypeCode.SqlInt, 4), Fixed(TdsTypeCode.SmallInt, 2), Default));
    }

    [Fact]
    public void Check_ComparesPrecisionAndScaleForFixedPoint()
    {
        var narrow = Fixed(TdsTypeCode.SqlDecimal, 9, 10, 2);
        var wide = Fixed(TdsTypeCode.SqlDecimal, 9, 18, 4);
        Assert.True(SafeConversion.Check(narrow, wide, Default));
        Assert.False(SafeConversion.Check(wide, narrow, Default));
        Assert.False(SafeConversion.Check(narrow, Fixed(TdsTypeCode.SqlDecimal, 9, 10, 1), Default));
    }

    [Fact]
    public void Check_ConvertsIntegersToFloatingPointOnlyWithinTheirDigits()
    {
        Assert.True(SafeConversion.Check(Fixed(TdsTypeCode.SmallInt, 2, 5), Fixed(TdsTypeCode.Real, 4), Default));
        Assert.False(SafeConversion.Check(Fixed(TdsTypeCode.SqlInt, 4, 10), Fixed(TdsTypeCode.Real, 4), Default));
        Assert.True(SafeConversion.Check(Fixed(TdsTypeCode.SqlInt, 4, 10), Fixed(TdsTypeCode.SqlFloat, 8), Default));
    }

    [Fact]
    public void Check_ComparesBinaryLengths()
    {
        Assert.True(SafeConversion.Check(Fixed(TdsTypeCode.VarBinary, 8), Fixed(TdsTypeCode.VarBinary, 16), Default));
        Assert.False(SafeConversion.Check(Fixed(TdsTypeCode.VarBinary, 16), Fixed(TdsTypeCode.VarBinary, 8), Default));
        Assert.False(SafeConversion.Check(Fixed(TdsTypeCode.VarBinary, ushort.MaxValue), Fixed(TdsTypeCode.VarBinary, 8000), Default));
    }

    [Fact]
    public void Check_RequiresTheSameCollationAndRoomForTheCharacters()
    {
        Assert.True(SafeConversion.Check(Text(TdsTypeCode.VarChar, 10), Text(TdsTypeCode.VarChar, 40), Default));
        Assert.False(SafeConversion.Check(Text(TdsTypeCode.VarChar, 40), Text(TdsTypeCode.VarChar, 10), Default));
        Assert.False(SafeConversion.Check(Text(TdsTypeCode.VarChar, 10), Text(TdsTypeCode.VarChar, 40, "Latin1_General_BIN2"), Default));
        Assert.True(SafeConversion.Check(Text(TdsTypeCode.VarChar, 10), Text(TdsTypeCode.VarChar, ushort.MaxValue), Default));
    }

    [Fact]
    public void Check_NeedsDoubleTheLengthFromNarrowToWide()
    {
        Assert.True(SafeConversion.Check(Text(TdsTypeCode.VarChar, 10), Text(TdsTypeCode.NVarChar, 20), Default));
        Assert.False(SafeConversion.Check(Text(TdsTypeCode.VarChar, 10), Text(TdsTypeCode.NVarChar, 10), Default));
    }

    [Fact]
    public void Check_RefusesNarrowToWideUnderASqlSortOrder()
    {
        var sql = "SQL_Latin1_General_CP1_CI_AS";
        Assert.False(SafeConversion.Check(Text(TdsTypeCode.VarChar, 10, sql), Text(TdsTypeCode.NVarChar, 20, sql), Default));
    }

    [Fact]
    public void Check_ComparesTimeScalesAndTheDateTimeSemantics()
    {
        Assert.True(SafeConversion.Check(Fixed(TdsTypeCode.Time, 5, 0, 3), Fixed(TdsTypeCode.Time, 5, 0, 7), Default));
        Assert.False(SafeConversion.Check(Fixed(TdsTypeCode.Time, 5, 0, 7), Fixed(TdsTypeCode.Time, 5, 0, 3), Default));
        Assert.True(SafeConversion.Check(Fixed(TdsTypeCode.DateTime, 8), Fixed(TdsTypeCode.DateTime2, 8, 0, 7), Default));
        Assert.False(SafeConversion.Check(Fixed(TdsTypeCode.DateTime, 8), Fixed(TdsTypeCode.DateTime2, 8, 0, 7), new Environment { UsesCorrectDateTimeConversion = true }));
    }

    [Fact]
    public void Check_SendsAnEncryptedTypeToTheEncryptedCastCheck()
    {
        var encrypted = new TypeInfo(TdsTypeCode.VarBinary, 0x12, 30, 0, 0, 0) { UnencryptedXvt = TdsTypeCode.SqlInt, EncryptionWord1C = 4, EncryptionByte1A = 0x10 };
        Assert.True(SafeConversion.Check(encrypted, encrypted, Default));
        Assert.False(SafeConversion.Check(Fixed(TdsTypeCode.SqlInt, 4), encrypted, Default));
    }

    [Fact]
    public void Scale_UsesTheDefaultsOfTheOrdinalForCollectionsAndUserDefinedTypes() =>
        Assert.Equal(0, SafeConversion.Scale(Fixed(TdsTypeCode.Xml)));
}
