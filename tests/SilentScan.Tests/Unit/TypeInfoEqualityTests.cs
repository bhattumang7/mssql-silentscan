using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class TypeInfoEqualityTests
{
    private static TypeInfo Of(byte xvt, byte flags = 0, ushort length = 0, byte precision = 0, byte scale = 0, int collation = 0) =>
        new(xvt, flags, length, precision, scale, collation);

    [Fact]
    public void IsEqual_RejectsDifferentTypeBytes() =>
        Assert.False(TypeInfoEquality.IsEqual(Of(TdsTypeCode.SqlInt), Of(TdsTypeCode.SmallInt)));

    [Fact]
    public void IsEqual_ComparesLengthForEveryTypeButTheLegacyLargeObjects()
    {
        Assert.False(TypeInfoEquality.IsEqual(Of(TdsTypeCode.VarBinary, length: 8), Of(TdsTypeCode.VarBinary, length: 16)));
        Assert.True(TypeInfoEquality.IsEqual(Of(TdsTypeCode.Image, length: 8), Of(TdsTypeCode.Image, length: 16)));
        Assert.False(TypeInfoEquality.IsEqual(Of(TdsTypeCode.SqlInt, length: 4), Of(TdsTypeCode.SqlInt, length: 5)));
    }

    [Fact]
    public void IsEqual_ComparesPrecisionAndScaleOfDecimalAndNumeric()
    {
        Assert.False(TypeInfoEquality.IsEqual(Of(TdsTypeCode.SqlDecimal, length: 9, precision: 10, scale: 2), Of(TdsTypeCode.SqlDecimal, length: 9, precision: 10, scale: 3)));
        Assert.False(TypeInfoEquality.IsEqual(Of(TdsTypeCode.Numeric, length: 9, precision: 10, scale: 2), Of(TdsTypeCode.Numeric, length: 9, precision: 12, scale: 2)));
        Assert.True(TypeInfoEquality.IsEqual(Of(TdsTypeCode.SqlDecimal, length: 9, precision: 10, scale: 2), Of(TdsTypeCode.SqlDecimal, length: 9, precision: 10, scale: 2)));
    }

    [Fact]
    public void IsEqual_ComparesScaleOfTheVariableTimeTypes()
    {
        Assert.False(TypeInfoEquality.IsEqual(Of(TdsTypeCode.Time, scale: 3), Of(TdsTypeCode.Time, scale: 7)));
        Assert.True(TypeInfoEquality.IsEqual(Of(TdsTypeCode.DateTime2, scale: 7), Of(TdsTypeCode.DateTime2, scale: 7)));
    }

    [Fact]
    public void IsEqual_ComparesFlagsUnderTheMaskForStringsAndBinaries()
    {
        Assert.False(TypeInfoEquality.IsEqual(Of(TdsTypeCode.VarBinary, flags: 0x02, length: 8), Of(TdsTypeCode.VarBinary, flags: 0, length: 8)));
        Assert.True(TypeInfoEquality.IsEqual(Of(TdsTypeCode.VarBinary, flags: 0x01, length: 8), Of(TdsTypeCode.VarBinary, flags: 0, length: 8)));
    }

    [Fact]
    public void IsEqual_RequiresFlagBitZeroOnlyWhenAsked()
    {
        var first = Of(TdsTypeCode.SqlInt, flags: 1, length: 4);
        var second = Of(TdsTypeCode.SqlInt, flags: 0, length: 4);
        Assert.True(TypeInfoEquality.IsEqual(first, second));
        Assert.False(TypeInfoEquality.IsEqual(first, second, requireFlagBit0: true));
    }

    [Fact]
    public void IsEqual_ComparesCollationForCharacterTypes()
    {
        Assert.True(TypeInfoEquality.IsEqual(Of(TdsTypeCode.VarChar, length: 20, collation: 0xD008), Of(TdsTypeCode.VarChar, length: 20, collation: 0xD008)));
        Assert.False(TypeInfoEquality.IsEqual(Of(TdsTypeCode.VarChar, length: 20, collation: 0xD008), Of(TdsTypeCode.VarChar, length: 20, collation: 0xC008)));
        Assert.False(TypeInfoEquality.IsEqual(Of(TdsTypeCode.VarChar, length: 20, collation: -1), Of(TdsTypeCode.VarChar, length: 20, collation: -1)));
    }

    [Fact]
    public void IsEqualCollation_IgnoresBitSevenOnlyWhenBothTypesAreNational()
    {
        Assert.True(TypeInfoEquality.IsEqualCollation(Of(TdsTypeCode.NVarChar, collation: 0x80 | 0xD008), Of(TdsTypeCode.NChar, collation: 0xD008)));
        Assert.False(TypeInfoEquality.IsEqualCollation(Of(TdsTypeCode.VarChar, collation: 0x80 | 0xD008), Of(TdsTypeCode.VarChar, collation: 0xD008)));
        Assert.False(TypeInfoEquality.IsEqualCollation(Of(TdsTypeCode.NVarChar, collation: 0xD008), Of(TdsTypeCode.VarChar, collation: 0x80 | 0xD008)));
    }

    [Fact]
    public void IsEqual_ComparesUserDefinedIdentityOnlyAboveTheThreshold()
    {
        var small = new TypeInfo(TdsTypeCode.UserDefined, 0, 0, 0, 0, 0) { Dword4 = 0x100, Word2 = 1, Qword8 = 1 };
        var smallOther = new TypeInfo(TdsTypeCode.UserDefined, 0, 0, 0, 0, 0) { Dword4 = 0x100, Word2 = 2, Qword8 = 2 };
        Assert.True(TypeInfoEquality.IsEqual(small, smallOther));
        var large = new TypeInfo(TdsTypeCode.UserDefined, 0, 0, 0, 0, 0) { Dword4 = 0x101, Word2 = 1, Qword8 = 1 };
        var largeOther = new TypeInfo(TdsTypeCode.UserDefined, 0, 0, 0, 0, 0) { Dword4 = 0x101, Word2 = 1, Qword8 = 2 };
        Assert.False(TypeInfoEquality.IsEqual(large, largeOther));
        Assert.True(TypeInfoEquality.IsEqual(large, largeOther, compareIdentity: false));
        Assert.False(TypeInfoEquality.IsEqual(large, large with { Dword4 = 5 }));
    }

    [Fact]
    public void IsAliasType_IsTrueOnlyAboveTheThresholdAndNeverForTheTableAndUserDefinedTypes()
    {
        Assert.True(TypeInfoEquality.IsAliasType(new TypeInfo(TdsTypeCode.SqlInt, 0, 0, 0, 0, 0) { Dword4 = 0x100 }));
        Assert.False(TypeInfoEquality.IsAliasType(new TypeInfo(TdsTypeCode.SqlInt, 0, 0, 0, 0, 0) { Dword4 = 0xff }));
        Assert.False(TypeInfoEquality.IsAliasType(new TypeInfo(TdsTypeCode.UserDefined, 0, 0, 0, 0, 0) { Dword4 = 0x1000 }));
        Assert.False(TypeInfoEquality.IsAliasType(new TypeInfo(0xf3, 0, 0, 0, 0, 0) { Dword4 = 0x1000 }));
    }

    [Fact]
    public void IsEqual_ComparesIdentityOfAliasTypesOnlyWhenAsked()
    {
        var first = new TypeInfo(TdsTypeCode.SqlInt, 0, 4, 0, 0, 0) { Dword4 = 0x200, Word2 = 1, Qword8 = 1 };
        var second = first with { Word2 = 9 };
        Assert.True(TypeInfoEquality.IsEqual(first, second));
        Assert.False(TypeInfoEquality.IsEqual(first, second, includeAliasTypes: true));
    }

    [Fact]
    public void IsEqual_ComparesCollectionIdentityAndFlagForXml()
    {
        var first = new TypeInfo(TdsTypeCode.Xml, 0x08, 5, 0, 0, 0) { Word2 = 1, Qword8 = 2 };
        Assert.True(TypeInfoEquality.IsEqual(first, first));
        Assert.False(TypeInfoEquality.IsEqual(first, first with { Qword8 = 3 }));
        Assert.False(TypeInfoEquality.IsEqual(first, first with { Flags = 0 }));
    }

    [Fact]
    public void IsEqual_ReturnsTrueAsSoonAsEitherSideCarriesTheIgnoreFlag()
    {
        var first = Of(TdsTypeCode.SqlInt, flags: 0x40, length: 4);
        var second = Of(TdsTypeCode.SqlInt, flags: 0x10, length: 4);
        Assert.True(TypeInfoEquality.IsEqual(first, second));
        Assert.True(TypeInfoEquality.IsEqual(second, first));
    }

    [Fact]
    public void IsEqual_RequiresMatchingEncryptionState()
    {
        var plain = Of(TdsTypeCode.SqlInt, length: 4);
        var encrypted = Of(TdsTypeCode.SqlInt, flags: 0x10, length: 4);
        Assert.False(TypeInfoEquality.IsEqual(plain, encrypted));
        Assert.False(TypeInfoEquality.IsEqual(encrypted, plain));
        Assert.True(TypeInfoEquality.IsEqual(encrypted, encrypted));
    }

    [Fact]
    public void IsEqual_ComparesEncryptionDetailsForTwoEncryptedTypes()
    {
        var first = new TypeInfo(TdsTypeCode.SqlInt, 0x10, 4, 0, 0, 0) { UnencryptedXvt = TdsTypeCode.SqlInt, EncryptionWord18 = 1, EncryptionByte1A = 3 };
        Assert.True(TypeInfoEquality.IsEqual(first, first with { }));
        Assert.False(TypeInfoEquality.IsEqual(first, first with { EncryptionWord18 = 2 }));
        Assert.False(TypeInfoEquality.IsEqual(first, first with { EncryptionByte1A = 4 }));
        Assert.False(TypeInfoEquality.IsEqual(first, first with { Qword8 = 7 }));
    }

    [Fact]
    public void IsEqualEncryptionInfo_ComparesNumericAndTimeFacetsOfTheUnderlyingType()
    {
        var numeric = new TypeInfo(TdsTypeCode.VarBinary, 0x10, 8, 0, 0, 0) { UnencryptedXvt = TdsTypeCode.SqlDecimal, EncryptionByte1E = 5, EncryptionByte1F = 2 };
        Assert.False(TypeInfoEquality.IsEqualEncryptionInfo(numeric, numeric with { EncryptionByte1E = 6 }));
        Assert.False(TypeInfoEquality.IsEqualEncryptionInfo(numeric, numeric with { EncryptionByte1F = 3 }));
        var time = numeric with { UnencryptedXvt = TdsTypeCode.Time };
        Assert.True(TypeInfoEquality.IsEqualEncryptionInfo(time, time with { EncryptionByte1E = 9 }));
        Assert.False(TypeInfoEquality.IsEqualEncryptionInfo(time, time with { EncryptionByte1F = 9 }));
    }

    [Fact]
    public void IsEqualEncryptionInfo_ComparesCollationWhenTheUnderlyingTypeIsCharacter()
    {
        var first = new TypeInfo(TdsTypeCode.VarBinary, 0x10, 8, 0, 0, 0xD008) { UnencryptedXvt = TdsTypeCode.VarChar };
        Assert.True(TypeInfoEquality.IsEqualEncryptionInfo(first, first with { }));
        Assert.False(TypeInfoEquality.IsEqualEncryptionInfo(first, first with { CollationWord = 0xC008 }));
    }

    [Fact]
    public void IsEqual_TreatsAnUnmappedTypeByteAsHavingNoTableFlags()
    {
        Assert.True(TypeInfoEquality.IsEqual(Of(0x02, length: 3), Of(0x02, length: 3)));
        Assert.False(TypeInfoEquality.IsEqual(Of(0x02, length: 3), Of(0x02, length: 4)));
    }
}
