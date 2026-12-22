using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class EncryptionMetadataTests
{
    private static EncryptionMetadata Column(byte kind, bool weak = false) =>
        EncryptionMetadata.FromType(new TypeInfo(TdsTypeCode.VarBinary, (byte)(0x12 | (weak ? 0x40 : 0)), 0, 0, 0, 0)
        {
            Qword8 = 7,
            Word2 = 3,
            EncryptionWord18 = 5,
            EncryptionByte1A = (byte)((kind << 4) | 2),
        });

    [Fact]
    public void FromType_ReadsTheKindAlgorithmAndKeyIdentityOfAnEncryptedType()
    {
        var metadata = Column(1);
        Assert.Equal(7, metadata.Identity);
        Assert.Equal(3, metadata.KeyId);
        Assert.Equal(5, metadata.KeyWord);
        Assert.Equal(1, metadata.Kind);
        Assert.Equal(2, metadata.Algorithm);
        Assert.False(metadata.IsFlagged);
        Assert.True(metadata.IsEncrypted);
    }

    [Fact]
    public void FromType_GivesAPlainTypeNoIdentityAndTheFlagForAWeakOne()
    {
        var plain = EncryptionMetadata.FromType(new TypeInfo(TdsTypeCode.VarChar, 0x40, 20, 0, 0, 0));
        Assert.Equal(-1, plain.Identity);
        Assert.Equal(0, plain.KeyId);
        Assert.True(plain.IsFlagged);
        Assert.Equal(EncryptionMetadata.PlaintextKind, plain.Kind);
    }

    [Fact]
    public void Meet_AcceptsTwoEqualPlaintextTypes() =>
        Assert.True(EncryptionMeet.Of(EncryptionMetadata.Plaintext, EncryptionMetadata.Plaintext, false).Succeeded);

    [Fact]
    public void Meet_RefusesAPlaintextTypeAgainstAnEncryptedOneWhenNeitherIsFlagged()
    {
        var result = EncryptionMeet.Of(EncryptionMetadata.Plaintext with { Flags = 0 }, Column(1), false);
        Assert.False(result.Succeeded);
        Assert.Equal(4 | 8 | 0x20 | 0x40 | 0x80, result.Code & ~0x10);
    }

    [Fact]
    public void Meet_AcceptsTwoIdenticalEncryptedTypes()
    {
        var result = EncryptionMeet.Of(Column(1), Column(1), false);
        Assert.True(result.Succeeded);
        Assert.Equal(Column(1), result.Result);
    }

    [Fact]
    public void Meet_OrdersAFlaggedTypeAgainstAnUnflaggedOne()
    {
        var flaggedRandomized = Column(2, true);
        var strong = Column(1);
        Assert.True(EncryptionMeet.Of(strong, flaggedRandomized, false).Succeeded);
        Assert.Equal(EncryptionMeet.WeakOrderViolated, EncryptionMeet.Of(flaggedRandomized, Column(2).Kind == 2 ? Column(2) with { Kind = 3 } : strong, false).Code);
    }

    [Fact]
    public void Meet_TakesTheWeakerKindWhenBothAreFlagged()
    {
        var result = EncryptionMeet.Of(Column(2, true), Column(1, true), false);
        Assert.True(result.Succeeded);
        Assert.True(result.Result.IsFlagged);
        Assert.Equal(1, result.Result.Kind);
    }

    [Fact]
    public void Meet_LeavesTheRichRulesToTheCallerWhenAnEnclaveBitIsSet()
    {
        var rich = Column(2) with { Flags = EncryptionMetadata.RichBit };
        Assert.Equal(EncryptionMeet.RichRuleNotRead, EncryptionMeet.Of(rich, rich, true).Code);
        Assert.True(EncryptionMeet.Of(rich, rich, false).Succeeded);
    }

    [Theory]
    [InlineData(2, false, false, false, false, 1, 1)]
    [InlineData(2, false, false, false, true, 2, 5)]
    [InlineData(2, false, false, true, true, 1, 1)]
    [InlineData(5, true, false, false, true, 2, 2)]
    [InlineData(0x42, false, false, false, true, 1, 1)]
    [InlineData(0x42, false, true, false, true, 2, 2)]
    [InlineData(8, false, false, false, false, 2, 2)]
    [InlineData(1, false, false, false, true, 2, 4)]
    [InlineData(1, false, false, true, true, 0, 0)]
    [InlineData(7, false, false, false, true, 0, 0)]
    public void ForCompare_ChoosesTheMetadataByComparisonKind(int kind, bool leftNull, bool rightNull, bool restrict, bool rich, byte expectedKind, byte expectedEffective)
    {
        var result = EncryptionDeduction.ForCompare(kind, leftNull, rightNull, restrict, rich);
        Assert.Equal(expectedKind, result.Kind);
        Assert.Equal(expectedEffective, result.EffectiveKind);
    }
}

public sealed class EncryptionDeductionScenarioTests
{
    private static EncryptionMetadata Column(byte kind) =>
        new(7, 3, 0x1234, kind, 2, 1, 0, kind);

    private static int Compare(int kind, byte columnKind, bool nullOperand = false) =>
        EncryptionDeduction.CompareOperands(Column(columnKind), EncryptionMetadata.Variable, EncryptionDeduction.ForCompare(kind, false, nullOperand, true, false));

    [Fact]
    public void ADeterministicColumnCanBeComparedForEqualityWithAVariable() => Assert.Equal(0, Compare(EncryptionDeduction.Equal, EncryptionMetadata.DeterministicKind));

    [Fact]
    public void ARandomizedColumnCannotBeComparedForEquality() => Assert.Equal(33277, Compare(EncryptionDeduction.Equal, EncryptionMetadata.RandomizedKind));

    [Fact]
    public void AnOrderingOrPatternComparisonOfAnEncryptedColumnFails()
    {
        Assert.Equal(33277, Compare(4, EncryptionMetadata.DeterministicKind));
        Assert.Equal(33277, Compare(1, EncryptionMetadata.DeterministicKind));
        Assert.Equal(33277, Compare(4, EncryptionMetadata.RandomizedKind));
    }

    [Fact]
    public void NullTestsAcceptEitherKindOfColumn()
    {
        Assert.Equal(0, Compare(EncryptionDeduction.IsNull, EncryptionMetadata.DeterministicKind, true));
        Assert.Equal(0, Compare(EncryptionDeduction.IsNull, EncryptionMetadata.RandomizedKind, true));
    }
}
