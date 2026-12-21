using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ComparisonOperandCheckTests
{
    private sealed class Environment : IComparisonEnvironment
    {
        public bool UsesAlternateCollationRule { get; init; }

        public bool ConsultsEncryptionChange => false;

        public bool HasBindEnvironment => false;

        public bool HasExpression => false;

        public bool ExpressionNamesSimpleColumn => false;

        public bool AreUdtsEquivalent(TypeInfo source, TypeInfo target) => false;

        public int VectorDimensionCapacity(TypeInfo vector) => 0;

        public int CodePageOfCollation(int collationWord) => CollationClassification.CodePageOfCollation(collationWord);

        public bool CanCollateNonNChar(int collationWord) => true;

        public bool IsCodePageSupported(int codePage) => true;

        public bool IsLegacyLobTargetEligible(TypeInfo target) => true;
    }

    private static readonly Environment Default = new();

    private static ComparisonOperand Plain(byte xvt, ushort length = 20) =>
        new(new TypeInfo(xvt, 0, length, 0, 0, 0x0409), false, 0, false);

    private static ComparisonOperand Column(byte underlying, byte label, ushort length = 20, int collation = 0x0409) =>
        new(
            new TypeInfo(TdsTypeCode.VarBinary, 0x12, 0, 0, 0, collation) { UnencryptedXvt = underlying, EncryptionWord1C = length, EncryptionByte1A = 0xa0 },
            true,
            label,
            true);

    [Fact]
    public void Check_ContinuesForTwoPlainOperands() =>
        Assert.Equal(ComparisonCheckOutcome.Continue, ComparisonOperandCheck.Check(Plain(TdsTypeCode.SqlInt, 4), Plain(TdsTypeCode.SqlInt, 4), true, Default).Outcome);

    [Fact]
    public void Check_RaisesError402WhenAnEncryptedCharacterColumnMeetsADifferentType()
    {
        var column = Column(TdsTypeCode.VarChar, 2);
        var result = ComparisonOperandCheck.Check(column, Plain(TdsTypeCode.NVarChar, 40), true, Default);
        Assert.Equal(ComparisonCheckOutcome.IncompatibleTypes, result.Outcome);
        Assert.Equal(402, result.ErrorNumber);
    }

    [Fact]
    public void Check_RaisesError402ForAnIntegerOperand()
    {
        var column = Column(TdsTypeCode.VarChar, 2);
        Assert.Equal(402, ComparisonOperandCheck.Check(column, Plain(TdsTypeCode.SqlInt, 4), true, Default).ErrorNumber);
    }

    [Fact]
    public void Check_ReportsNothingWhenNotRaising()
    {
        var result = ComparisonOperandCheck.Check(Column(TdsTypeCode.VarChar, 2), Plain(TdsTypeCode.NVarChar, 40), false, Default);
        Assert.Equal(ComparisonCheckOutcome.IncompatibleTypes, result.Outcome);
        Assert.Equal(0, result.ErrorNumber);
    }

    [Fact]
    public void Check_GivesTheBitResultWhenAnEncryptedOperandMeetsAFlaggedOne()
    {
        var flagged = new ComparisonOperand(new TypeInfo(TdsTypeCode.VarChar, 0x40, 20, 0, 0, 0x0409), false, 0, false);
        var column = Column(TdsTypeCode.VarChar, 2);
        var result = ComparisonOperandCheck.Check(column, flagged, true, Default);
        Assert.NotEqual(ComparisonCheckOutcome.IncompatibleTypes, result.Outcome);
    }

    [Fact]
    public void IsValidCollation_RefusesADeterministicColumnAgainstARandomizedOneWhenItsSortIsNotBinary()
    {
        var deterministic = Column(TdsTypeCode.VarChar, 2);
        var randomized = Column(TdsTypeCode.VarChar, 0xc);
        Assert.False(ComparisonOperandCheck.IsValidCollation(deterministic, randomized, true));
        Assert.False(ComparisonOperandCheck.IsValidCollation(randomized, deterministic, true));
    }

    [Fact]
    public void IsValidCollation_AcceptsAUtf8CollationUnderTheBinaryRule()
    {
        var deterministic = Column(TdsTypeCode.VarChar, 2, collation: 0x0409 | 0x80);
        var randomized = Column(TdsTypeCode.VarChar, 0xc);
        Assert.True(ComparisonOperandCheck.IsValidCollation(deterministic, randomized, true));
    }

    [Fact]
    public void IsValidCollation_AcceptsOperandsThatAreNotBothIdentifiers()
    {
        var deterministic = Column(TdsTypeCode.VarChar, 2);
        var randomized = Column(TdsTypeCode.VarChar, 0xc) with { IsIdentifier = false };
        Assert.True(ComparisonOperandCheck.IsValidCollation(deterministic, randomized, true));
    }

    [Fact]
    public void IsWindowsSortUnencrypted_ReadsTheCollationBitsForANonSqlSortOrder()
    {
        Assert.True(ComparisonOperandCheck.IsWindowsSortUnencrypted(new TypeInfo(TdsTypeCode.VarBinary, 0x12, 0, 0, 0, 0x0409) { UnencryptedXvt = TdsTypeCode.VarChar }));
        Assert.False(ComparisonOperandCheck.IsWindowsSortUnencrypted(new TypeInfo(TdsTypeCode.VarBinary, 0x12, 0, 0, 0, 0x0409 | 0x10000) { UnencryptedXvt = TdsTypeCode.VarChar }));
    }
}
