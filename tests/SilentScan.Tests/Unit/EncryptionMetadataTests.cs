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
    public void Meet_UsesTheRichRulesOnlyWhenAnEnclaveBitIsSetAndTheyAreOn()
    {
        var rich = Column(2) with { Flags = EncryptionMetadata.RichBit, EffectiveKind = 4 };
        Assert.True(EncryptionMeet.Of(rich, rich, true).Succeeded);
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
        EncryptionDeduction.CompareOperands(Column(columnKind), EncryptionMetadata.Variable, EncryptionDeduction.ForCompare(kind, false, nullOperand, false, true));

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

public sealed class RichMeetTests
{
    private static EncryptionMetadata Exact(byte kind, byte level) =>
        new(7, 3, 0x1234, kind, 2, 1, level >= 4 ? EncryptionMetadata.RichBit : (byte)0, level);

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(0, 1, false)]
    [InlineData(0, 2, false)]
    [InlineData(0, 4, false)]
    [InlineData(1, 0, true)]
    [InlineData(1, 1, true)]
    [InlineData(1, 2, false)]
    [InlineData(1, 4, false)]
    [InlineData(4, 0, true)]
    [InlineData(4, 1, false)]
    [InlineData(4, 2, false)]
    [InlineData(4, 4, true)]
    [InlineData(5, 0, true)]
    [InlineData(5, 1, true)]
    [InlineData(5, 2, false)]
    [InlineData(5, 4, true)]
    public void AFlaggedConstantAgainstAnExactColumnFollowsTheWeakerMatrix(int constantLevel, int columnLevel, bool accepted)
    {
        var constant = constantLevel switch
        {
            0 => EncryptionMetadata.Plaintext,
            1 => EncryptionMetadata.Deterministic,
            4 => EncryptionMetadata.RandomizedForQueries,
            _ => EncryptionMetadata.RandomizedForRichComparison,
        };
        var kind = (byte)(columnLevel is 0 ? 0 : columnLevel is 1 ? 1 : 2);
        var column = Exact(kind, (byte)columnLevel);
        Assert.Equal(accepted, EncryptionMeet.Of(column, constant, true).Succeeded);
        Assert.Equal(accepted, EncryptionMeet.Of(constant, column, true).Succeeded);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void TheFlaggedVariableAcceptsEveryEncryptedColumnLevel(int level) =>
        Assert.True(EncryptionMeet.Of(Exact((byte)(level == 1 ? 1 : 2), (byte)level), EncryptionMetadata.Variable, true).Succeeded);

    [Fact]
    public void TwoFlaggedSidesCombineToTheWeakerLevel()
    {
        var result = EncryptionMeet.Of(EncryptionMetadata.RandomizedForRichComparison, EncryptionMetadata.Variable, true);
        Assert.True(result.Succeeded);
        Assert.Equal(5, result.Result.EffectiveKind);
        var weak = EncryptionMeet.Of(EncryptionMetadata.RandomizedForQueries, EncryptionMetadata.Deterministic, true);
        Assert.Equal(0, weak.Result.EffectiveKind);
    }

    [Theory]
    [InlineData(5, 2, true)]
    [InlineData(0, 3, true)]
    [InlineData(1, 4, true)]
    [InlineData(2, 1, false)]
    [InlineData(3, 1, false)]
    [InlineData(4, 5, true)]
    [InlineData(4, 3, false)]
    [InlineData(1, 1, false)]
    public void IsWeakerFollowsTheLevelRules(int level, int other, bool weaker) => Assert.Equal(weaker, EncryptionMeet.IsWeaker(level, other));
}
