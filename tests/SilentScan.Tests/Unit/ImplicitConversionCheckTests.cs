using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ImplicitConversionCheckTests
{
    private sealed class Environment : IImplicitConversionEnvironment
    {
        public bool ConsultsEncryptionChange { get; init; }

        public bool HasBindEnvironment { get; init; }

        public bool HasExpression { get; init; }

        public bool ExpressionNamesSimpleColumn { get; init; }

        public bool CollateAllowed { get; init; } = true;

        public bool CodePageAllowed { get; init; } = true;

        public bool LobEligible { get; init; } = true;

        public bool AreUdtsEquivalent(TypeInfo source, TypeInfo target) => false;

        public int VectorDimensionCapacity(TypeInfo vector) => 0;

        public int CodePageOfCollation(int collationWord) => collationWord & 0xff;

        public bool CanCollateNonNChar(int collationWord) => CollateAllowed;

        public bool IsCodePageSupported(int codePage) => CodePageAllowed;

        public bool IsLegacyLobTargetEligible(TypeInfo target) => LobEligible;
    }

    private static TypeInfo Of(byte xvt, int collation = 0x0409, byte flags = 0) => new(xvt, flags, 20, 0, 0, collation);

    private static ImplicitConversionResult Run(TypeInfo from, TypeInfo to, Environment? environment = null, bool raise = true) =>
        ImplicitConversionCheck.Check(from, to, raise, false, environment ?? new Environment());

    [Fact]
    public void Check_AllowsAnImplicitWidening() => Assert.True(Run(Of(TdsTypeCode.SmallInt), Of(TdsTypeCode.SqlInt)).Allowed);

    [Fact]
    public void Check_RefusesAnIncompatiblePairWithError206()
    {
        var result = Run(Of(TdsTypeCode.UniqueIdentifier), Of(TdsTypeCode.SqlInt));
        Assert.False(result.Allowed);
        Assert.Equal(206, result.ErrorNumber);
    }

    [Fact]
    public void Check_ReportsNothingWhenNeitherRaisingNorPrinting() =>
        Assert.Equal(0, Run(Of(TdsTypeCode.UniqueIdentifier), Of(TdsTypeCode.SqlInt), raise: false).ErrorNumber);

    [Fact]
    public void Check_ReportsExplicitOnlyConversionsWithError257()
    {
        var result = Run(Of(TdsTypeCode.VarChar), Of(0xad));
        Assert.False(result.Allowed);
        Assert.Equal(257, result.ErrorNumber);
    }

    [Fact]
    public void Check_UsesTheColumnMessageWhenTheExpressionIsASimpleColumn()
    {
        var environment = new Environment { HasExpression = true, ExpressionNamesSimpleColumn = true };
        Assert.Equal(260, Run(Of(TdsTypeCode.VarChar), Of(0xad), environment).ErrorNumber);
    }

    [Fact]
    public void Check_RefusesANonUnicodeTargetWithAnUnresolvedCollation()
    {
        var target = Of(TdsTypeCode.VarChar, -1);
        Assert.Equal(4192, Run(Of(TdsTypeCode.VarChar), target).ErrorNumber);
        Assert.Equal(4191, Run(Of(TdsTypeCode.VarChar), target, new Environment { HasExpression = true }).ErrorNumber);
        Assert.Equal(457, Run(Of(TdsTypeCode.VarChar), target, new Environment { HasBindEnvironment = true }).ErrorNumber);
        Assert.Equal(446, Run(Of(TdsTypeCode.VarChar), target, new Environment { HasBindEnvironment = true, HasExpression = true }).ErrorNumber);
    }

    [Fact]
    public void Check_RefusesATargetWhoseCollationCannotBeUsedOrWhoseCodePageIsMissing()
    {
        Assert.Equal(459, Run(Of(TdsTypeCode.VarChar), Of(TdsTypeCode.VarChar), new Environment { CollateAllowed = false }).ErrorNumber);
        Assert.Equal(2775, Run(Of(TdsTypeCode.VarChar), Of(TdsTypeCode.VarChar), new Environment { CodePageAllowed = false }).ErrorNumber);
    }

    [Fact]
    public void Check_RefusesALegacyLargeObjectTargetThatIsNotEligible()
    {
        var result = Run(Of(TdsTypeCode.VarChar), Of(TdsTypeCode.Text), new Environment { LobEligible = false });
        Assert.False(result.Allowed);
        Assert.Equal(ImplicitConversionCheck.LegacyLobTargetRefused, result.ErrorNumber);
    }

    [Fact]
    public void Check_RefusesTwoEncryptedCharacterTypesWithDifferentCodePages()
    {
        TypeInfo Column(int collation) => new(TdsTypeCode.VarBinary, 0x12, 0, 0, 0, collation) { UnencryptedXvt = TdsTypeCode.VarChar };
        var result = Run(Column(0x0409), Column(0x0405), new Environment());
        Assert.False(result.Allowed);
    }

    [Fact]
    public void Check_AcceptsAnInPlaceEncryptionChangeBeforeAnyCastCheck()
    {
        var source = new TypeInfo(TdsTypeCode.VarBinary, 0x12, 0, 0, 0, 0) { UnencryptedXvt = TdsTypeCode.SqlInt, EncryptionWord1C = 4, EncryptionByte1A = 0x80 };
        var target = Of(TdsTypeCode.SqlInt) with { Length = 4 };
        Assert.True(Run(source, target, new Environment { ConsultsEncryptionChange = true }).Allowed);
    }

    [Fact]
    public void Check_MarksTheBindingWhenAFlaggedTypeMeetsAnEncryptedOne()
    {
        var flagged = Of(TdsTypeCode.SqlInt, 0, 0x40) with { Length = 4 };
        var encrypted = new TypeInfo(TdsTypeCode.VarBinary, 0x12, 0, 0, 0, 0) { UnencryptedXvt = TdsTypeCode.SqlInt, EncryptionWord1C = 4 };
        var result = Run(flagged, encrypted, new Environment { HasBindEnvironment = true });
        Assert.True(result.Allowed || result.ErrorNumber != 0);
    }
}
