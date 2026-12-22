using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ConversionTargetTypeTests
{
    private const int DefaultCollation = 0x3400d009;

    private const int SourceCollation = 0x0409d000;

    private sealed class Environment : IConversionTargetEnvironment
    {
        public bool UsesCorrectDateTimeConversion => true;

        public int DefaultCollationWord => DefaultCollation;

        public bool AnsiPaddingOn { get; init; } = true;

        public bool ConsultsEncryptionChange => false;

        public bool HasBindEnvironment => false;

        public bool HasExpression => false;

        public bool ExpressionNamesSimpleColumn => false;

        public bool CanCollateNonNChar(int collationWord) => true;

        public bool IsCodePageSupported(int codePage) => true;

        public bool IsLegacyLobTargetEligible(TypeInfo target) => true;

        public bool AreUdtsEquivalent(TypeInfo source, TypeInfo target) => false;

        public int VectorDimensionCapacity(TypeInfo vector) => 0;

        public int CodePageOfCollation(int collationWord) => 1252;
    }

    private static readonly ConversionTargetOptions Plain = new(false, 0, false, false, ConversionTargetType.NoCollationOverride);

    private static AlgTypeInfo Source(byte xvt, ushort length = 0, byte precision = 0, byte scale = 0, byte flags = 0, int collation = 0) =>
        new(new TypeInfo(xvt, flags, length, precision, scale, collation) { Dword4 = xvt }, 0, 0);

    private static ConversionTargetResult Convert(AlgTypeInfo source, byte target, ConversionTargetOptions? options = null, bool ansiPadding = true) =>
        ConversionTargetType.Convert(source, target, options ?? Plain, new Environment { AnsiPaddingOn = ansiPadding });

    [Fact]
    public void ACompatibleTypeIsKeptAndOnlyTheEntryFlagsAreCleared()
    {
        var source = Source(TdsTypeCode.SqlDecimal, 9, 10, 2) with { ConversionFlags = 7, CharacterFlag = 1 };
        var result = Convert(source, TdsTypeCode.Numeric);
        Assert.True(result.Succeeded);
        Assert.Equal(source.Type, result.Type.Type);
        Assert.Equal(4, result.Type.ConversionFlags);
        Assert.Equal(1, result.Type.CharacterFlag);
    }

    [Theory]
    [InlineData(TdsTypeCode.SqlInt, TdsTypeCode.SqlInt, true)]
    [InlineData(TdsTypeCode.SqlDecimal, TdsTypeCode.Numeric, true)]
    [InlineData(TdsTypeCode.VarBinary, TdsTypeCode.Binary, true)]
    [InlineData(TdsTypeCode.VarChar, TdsTypeCode.SqlChar, true)]
    [InlineData(TdsTypeCode.NVarChar, TdsTypeCode.NChar, true)]
    [InlineData(TdsTypeCode.Numeric, TdsTypeCode.SqlDecimal, false)]
    [InlineData(TdsTypeCode.VarChar, TdsTypeCode.NChar, false)]
    [InlineData(0x02, TdsTypeCode.NChar, true)]
    [InlineData(0x02, TdsTypeCode.SqlChar, false)]
    public void CompatibilityFollowsTheFourTargetGroups(byte source, byte target, bool expected) =>
        Assert.Equal(expected, ConversionTargetType.TypesCompatible(source, target));

    [Theory]
    [InlineData(TdsTypeCode.TinyInt, 3, 5)]
    [InlineData(TdsTypeCode.SmallInt, 5, 5)]
    [InlineData(TdsTypeCode.SqlInt, 10, 9)]
    public void AnIntegerSourceGivesANumericOfItsPrecision(byte source, byte precision, int length)
    {
        var result = Convert(Source(source, 4, precision), TdsTypeCode.Numeric);
        Assert.Equal((precision, (byte)0, length), (result.Type.Type.Precision, result.Type.Type.Scale, (int)result.Type.Type.Length));
        Assert.Equal(2, result.Type.ConversionFlags);
        Assert.Equal(0, result.Type.CharacterFlag);
    }

    [Fact]
    public void APrecisionOverrideReplacesAnIntegerPrecision()
    {
        var result = Convert(Source(TdsTypeCode.SqlInt, 4, 10), TdsTypeCode.Numeric, Plain with { PrecisionOverride = 20 });
        Assert.Equal(20, result.Type.Type.Precision);
        Assert.Equal(13, result.Type.Type.Length);
    }

    [Fact]
    public void AMoneySourceKeepsItsPrecisionAndScale()
    {
        var result = Convert(Source(TdsTypeCode.Money, 8, 19, 4), TdsTypeCode.Numeric, Plain with { PrecisionOverride = 30 });
        Assert.Equal((19, 4), ((int)result.Type.Type.Precision, (int)result.Type.Type.Scale));
    }

    [Fact]
    public void AnyOtherNumericSourceTakesTheDefaultAndMarksTheFlag()
    {
        var result = Convert(Source(TdsTypeCode.Bit, 1, 1), TdsTypeCode.Numeric);
        Assert.Equal((18, 0), ((int)result.Type.Type.Precision, (int)result.Type.Type.Scale));
        Assert.Equal(3, result.Type.ConversionFlags);
    }

    [Fact]
    public void ACharacterTargetTakesTheDefaultCollationAndHeldLengthFromANumber()
    {
        var result = Convert(Source(TdsTypeCode.SqlInt, 4, 10), TdsTypeCode.VarChar);
        Assert.Equal((12, DefaultCollation), ((int)result.Type.Type.Length, result.Type.Type.CollationWord));
        Assert.Equal(1, result.Type.CharacterFlag);
    }

    [Fact]
    public void ACharacterSourceKeepsItsCollation()
    {
        var result = Convert(Source(TdsTypeCode.VarChar, 20, collation: SourceCollation), TdsTypeCode.NVarChar);
        Assert.Equal((40, SourceCollation), ((int)result.Type.Type.Length, result.Type.Type.CollationWord));
        Assert.Equal(0, result.Type.CharacterFlag);
    }

    [Fact]
    public void ACollationOverrideAppliesOnlyWhenTheSourceIsNotCharacter()
    {
        var options = Plain with { CollationOverride = 0x1234 };
        Assert.Equal(0x1234, Convert(Source(TdsTypeCode.SqlInt, 4), TdsTypeCode.VarChar, options).Type.Type.CollationWord);
        Assert.Equal(SourceCollation, Convert(Source(TdsTypeCode.NVarChar, 20, collation: SourceCollation), TdsTypeCode.VarChar, options).Type.Type.CollationWord);
    }

    [Fact]
    public void UnlimitedModeCapsAnUnlimitedSource()
    {
        var options = Plain with { UnlimitedLength = true };
        var result = Convert(Source(TdsTypeCode.VarChar, TypeInfo.UnlimitedLength, collation: SourceCollation), TdsTypeCode.VarChar, options);
        Assert.Equal(8000, result.Type.Type.Length);
        Assert.Equal(6, result.Type.ConversionFlags);
    }

    [Fact]
    public void ABinaryTargetTakesTheSourceLength()
    {
        var result = Convert(Source(TdsTypeCode.VarChar, 20), TdsTypeCode.VarBinary);
        Assert.Equal(20, result.Type.Type.Length);
        Assert.Equal(0, result.Type.CharacterFlag);
    }

    [Theory]
    [InlineData(TdsTypeCode.SmallDateTime, 0, 0)]
    [InlineData(TdsTypeCode.DateTime, 0, 3)]
    [InlineData(TdsTypeCode.DateTimeOffset, 4, 4)]
    [InlineData(TdsTypeCode.Date, 0, 7)]
    public void ATimeTargetTakesItsScaleFromTheSource(byte source, byte sourceScale, int expected) =>
        Assert.Equal(expected, Convert(Source(source, 8, scale: sourceScale), TdsTypeCode.DateTime2).Type.Type.Scale);

    [Fact]
    public void ARefusedConversionLeavesTheTypeAlone()
    {
        var source = Source(TdsTypeCode.Date, 3, 10);
        var result = Convert(source, TdsTypeCode.SqlInt);
        Assert.False(result.Succeeded);
        Assert.Equal(source.Type, result.Type.Type);
    }
}
