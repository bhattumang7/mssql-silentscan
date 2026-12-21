using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class CastRequirementsTests
{
    private sealed class Environment : ISafeConversionEnvironment
    {
        public bool UsesCorrectDateTimeConversion => true;

        public int CodePageOfCollation(int collationWord) => CollationClassification.CodePageOfCollation(collationWord);
    }

    private static readonly Environment Default = new();

    private static TypeInfo Of(byte xvt, ushort length = 10, int collation = 0x0409) => new(xvt, 0, length, 0, 0, collation);

    [Fact]
    public void ConversionDependsOnSourceCollation_IsTrueForANarrowStringToANumberOrAnotherString()
    {
        Assert.True(CastRequirements.ConversionDependsOnSourceCollation(Of(TdsTypeCode.VarChar), Of(TdsTypeCode.SqlInt, 4)));
        Assert.True(CastRequirements.ConversionDependsOnSourceCollation(Of(TdsTypeCode.VarChar), Of(TdsTypeCode.NVarChar, 20)));
        Assert.True(CastRequirements.ConversionDependsOnSourceCollation(Of(TdsTypeCode.NVarChar, 20), Of(TdsTypeCode.SqlVariant, 8)));
        Assert.False(CastRequirements.ConversionDependsOnSourceCollation(Of(TdsTypeCode.NVarChar, 20), Of(TdsTypeCode.SqlInt, 4)));
        Assert.False(CastRequirements.ConversionDependsOnSourceCollation(Of(TdsTypeCode.SqlInt, 4), Of(TdsTypeCode.VarChar)));
    }

    [Fact]
    public void ConvertsWithoutError_AcceptsASafeConversion() =>
        Assert.True(CastRequirements.ConvertsWithoutError(Of(TdsTypeCode.SmallInt, 2), Of(TdsTypeCode.SqlInt, 4), Default));

    [Fact]
    public void ConvertsWithoutError_ChecksTheDataLengthOfCharacterTypes()
    {
        Assert.True(CastRequirements.ConvertsWithoutError(Of(TdsTypeCode.VarChar, 10), Of(TdsTypeCode.VarChar, 40, 0x0809), Default));
        Assert.False(CastRequirements.ConvertsWithoutError(Of(TdsTypeCode.VarChar, 40), Of(TdsTypeCode.VarChar, 10, 0x0809), Default));
        Assert.True(CastRequirements.ConvertsWithoutError(Of(TdsTypeCode.VarChar, 40), Of(TdsTypeCode.VarChar, ushort.MaxValue, 0x0809), Default));
    }

    [Fact]
    public void ConvertsWithoutError_NeedsDoubleTheRoomFromNarrowToWideWhenNotSafe()
    {
        Assert.True(CastRequirements.ConvertsWithoutError(Of(TdsTypeCode.VarChar, 10), Of(TdsTypeCode.NVarChar, 20, 0x0809), Default));
        Assert.False(CastRequirements.ConvertsWithoutError(Of(TdsTypeCode.VarChar, 10), Of(TdsTypeCode.NVarChar, 15, 0x0809), Default));
    }

    [Fact]
    public void ConvertsWithoutError_IsFalseForANonCharacterPairThatIsNotSafe() =>
        Assert.False(CastRequirements.ConvertsWithoutError(Of(TdsTypeCode.SqlInt, 4), Of(TdsTypeCode.SmallInt, 2), Default));

    [Fact]
    public void SafeToDiscardForRemote_ReadsTheMatrixAndAsksTheStringRuleForStringPairs()
    {
        Assert.True(CastRequirements.SafeToDiscardForRemote(Of(TdsTypeCode.VarBinary, 8), Of(TdsTypeCode.Binary, 8), (_, _) => false));
        Assert.False(CastRequirements.SafeToDiscardForRemote(Of(TdsTypeCode.VarChar), Of(TdsTypeCode.SqlInt, 4), (_, _) => true));
        Assert.True(CastRequirements.SafeToDiscardForRemote(Of(TdsTypeCode.VarChar), Of(TdsTypeCode.SqlChar), (_, _) => true));
        Assert.False(CastRequirements.SafeToDiscardForRemote(Of(TdsTypeCode.VarChar), Of(TdsTypeCode.SqlChar), (_, _) => false));
        Assert.False(CastRequirements.SafeToDiscardForRemote(Of(TdsTypeCode.SqlInt, 4), Of(TdsTypeCode.Real, 4), (_, _) => true));
    }
}
