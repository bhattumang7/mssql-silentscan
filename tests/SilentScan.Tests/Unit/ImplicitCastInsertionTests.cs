using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ImplicitCastInsertionTests
{
    private sealed class Environment : IImplicitCastEnvironment
    {
        public bool AnsiPaddingOn { get; init; } = true;

        public bool QueryRestrictsEncryptedTargets { get; init; }

        public bool LargeLiteralOptionOn { get; init; }

        public bool RemoteFlagOn { get; init; }

        public bool DependsOnCollation { get; init; }

        public bool Needs { get; init; } = true;

        public bool NoError { get; init; } = true;

        public bool Discard { get; init; }

        public bool Udt { get; init; }

        public bool ConsultsEncryptionChange => false;

        public bool HasBindEnvironment => true;

        public bool HasExpression => false;

        public bool ExpressionNamesSimpleColumn => false;

        public bool AreUdtsEquivalent(TypeInfo source, TypeInfo target) => false;

        public int VectorDimensionCapacity(TypeInfo vector) => 0;

        public int CodePageOfCollation(int collationWord) => CollationClassification.CodePageOfCollation(collationWord);

        public bool CanCollateNonNChar(int collationWord) => true;

        public bool IsCodePageSupported(int codePage) => true;

        public bool IsLegacyLobTargetEligible(TypeInfo target) => true;

        public bool ConversionDependsOnSourceCollation(TypeInfo source, TypeInfo target) => DependsOnCollation;

        public bool NeedsConversion(TypeInfo source, TypeInfo target, bool ansiPadding) => Needs;

        public bool ConvertsWithoutError(TypeInfo source, TypeInfo target) => NoError;

        public bool SafeToDiscardForRemote(TypeInfo source, TypeInfo target) => Discard;

        public bool UdtNeedsTwoSteps(TypeInfo source, TypeInfo target) => Udt;
    }

    private static TypeInfo Of(byte xvt, ushort length = 4, byte flags = 0) => new(xvt, flags, length, 0, 0, 0x0409);

    private static CastTarget Target(TypeInfo type, byte options = 0, byte coercibility = 0, int style = 0) => new(type, options, coercibility, style);

    private static CastInsertion Plan(TypeInfo source, CastTarget target, Environment? environment = null, bool raise = true, bool exact = false, byte sourceCoercibility = 0) =>
        ImplicitCastInsertion.Plan(source, sourceCoercibility, target, raise, exact, false, environment ?? new Environment());

    [Fact]
    public void Plan_AddsAConversionForAnAllowedImplicitCast()
    {
        var result = Plan(Of(TdsTypeCode.SmallInt, 2), Target(Of(TdsTypeCode.SqlInt)));
        Assert.Equal(CastOutcome.ConversionAdded, result.Outcome);
        Assert.Equal(0, result.ErrorNumber);
    }

    [Fact]
    public void Plan_LeavesTheExpressionWhenNoConversionIsNeeded() =>
        Assert.Equal(CastOutcome.Unchanged, Plan(Of(TdsTypeCode.SqlInt), Target(Of(TdsTypeCode.SqlInt)), new Environment { Needs = false }).Outcome);

    [Fact]
    public void Plan_ConvertsAgainWhenCharacterCollationsDiffer()
    {
        var source = Of(TdsTypeCode.VarChar, 10);
        var target = Target(source with { CollationWord = 0x0809 });
        Assert.Equal(CastOutcome.ConversionAdded, Plan(source, target, new Environment { Needs = false }).Outcome);
    }

    [Fact]
    public void Plan_UsesExactEqualityWhenAsked()
    {
        var type = Of(TdsTypeCode.SqlInt);
        Assert.Equal(CastOutcome.Unchanged, Plan(type, Target(type), exact: true).Outcome);
        Assert.Equal(CastOutcome.ConversionAdded, Plan(Of(TdsTypeCode.SmallInt, 2), Target(type), exact: true).Outcome);
    }

    [Fact]
    public void Plan_RefusesACastTheEngineDoesNotAllowAndReportsTheErrorOnlyWhenRaising()
    {
        var source = Of(TdsTypeCode.UniqueIdentifier, 16);
        var target = Target(Of(TdsTypeCode.SqlInt));
        Assert.Equal(CastOutcome.Unchanged, Plan(source, target).Outcome);
        Assert.Equal(206, Plan(source, target).ErrorNumber);
        Assert.Equal(CastOutcome.Refused, Plan(source, target, raise: false).Outcome);
    }

    [Fact]
    public void Plan_RaisesTheCollationErrorForAnExpressionWhoseConversionDependsOnTheSourceCollation()
    {
        var result = Plan(Of(TdsTypeCode.VarChar, 10), Target(Of(TdsTypeCode.VarChar, 10)), new Environment { DependsOnCollation = true }, sourceCoercibility: 3);
        Assert.Equal(456, result.ErrorNumber);
        Assert.Equal(CastOutcome.Refused, Plan(Of(TdsTypeCode.VarChar, 10), Target(Of(TdsTypeCode.VarChar, 10)), new Environment { DependsOnCollation = true }, raise: false, sourceCoercibility: 3).Outcome);
    }

    [Fact]
    public void Plan_RaisesError457ForANonUnicodeTargetFromText()
    {
        var result = Plan(Of(TdsTypeCode.NVarChar, 20), Target(Of(TdsTypeCode.VarChar, 10), coercibility: 3));
        Assert.Equal(457, result.ErrorNumber);
    }

    [Fact]
    public void Plan_RetypesANullSourceInPlace()
    {
        var result = Plan(Of(0x1f, 0), Target(Of(TdsTypeCode.SqlInt)));
        Assert.Equal(CastOutcome.NullRetyped, result.Outcome);
    }

    [Fact]
    public void Plan_MarksTheQueryWhenAStringIsConvertedToADate()
    {
        Assert.True(Plan(Of(TdsTypeCode.VarChar, 10), Target(Of(TdsTypeCode.Date, 3))).MarksDateParsing);
        Assert.False(Plan(Of(TdsTypeCode.SmallInt, 2), Target(Of(TdsTypeCode.SqlInt))).MarksDateParsing);
    }

    [Fact]
    public void Plan_ClearsTheNoErrorFlagWhenTheConversionCanFail()
    {
        var target = Target(Of(TdsTypeCode.SqlInt, 4, 1));
        Assert.Equal(1, Plan(Of(TdsTypeCode.SmallInt, 2), target).Target.Flags & 1);
        Assert.Equal(0, Plan(Of(TdsTypeCode.SmallInt, 2), target, new Environment { NoError = false }).Target.Flags & 1);
    }

    [Fact]
    public void Plan_BuildsTheFlagWordFromCoercibilityOptionsAndTheRemoteCheck()
    {
        Assert.Equal(1u, Plan(Of(TdsTypeCode.SmallInt, 2), Target(Of(TdsTypeCode.SqlInt), coercibility: 1)).ConversionFlags);
        Assert.Equal(2u, Plan(Of(TdsTypeCode.SmallInt, 2), Target(Of(TdsTypeCode.SqlInt)), new Environment { Discard = true }).ConversionFlags);
        var large = Target(Of(TdsTypeCode.VarChar, 8000), options: 4);
        Assert.Equal(0x10u, Plan(Of(TdsTypeCode.NVarChar, 20), large).ConversionFlags);
        Assert.Equal(0x11u, Plan(Of(TdsTypeCode.NVarChar, 20), Target(Of(TdsTypeCode.VarChar, 10)), new Environment { LargeLiteralOptionOn = true }, exact: true).ConversionFlags);
    }

    [Fact]
    public void Plan_UsesTheDefaultStyleWhenConvertingATimeToAString()
    {
        Assert.Equal(0x79, Plan(Of(TdsTypeCode.Time, 5), Target(Of(TdsTypeCode.VarChar, 30))).Style);
        Assert.Equal(5, Plan(Of(TdsTypeCode.Time, 5), Target(Of(TdsTypeCode.VarChar, 30), style: 5)).Style);
    }

    [Fact]
    public void Plan_ClearsTheNoTrimFlagForABinarySourceWithoutPadding()
    {
        var target = Target(Of(TdsTypeCode.VarBinary, 10, 2));
        var result = Plan(Of(TdsTypeCode.Binary, 4), target, new Environment { AnsiPaddingOn = false });
        Assert.Equal(0, result.Target.Flags & 2);
    }

    [Fact]
    public void Plan_LimitsAnEncryptedTargetByLengthWhenTheQueryRestrictsIt()
    {
        var target = new TypeInfo(TdsTypeCode.VarBinary, 0x12, 30, 0, 0, 0);
        var environment = new Environment { QueryRestrictsEncryptedTargets = true };
        Assert.Equal(0, Plan(new TypeInfo(TdsTypeCode.VarBinary, 0, 30, 0, 0, 0), Target(target), environment).ErrorNumber);
        Assert.Equal(518, Plan(new TypeInfo(TdsTypeCode.VarBinary, 0, 20, 0, 0, 0), Target(target), environment).ErrorNumber);
        Assert.Equal(518, Plan(Of(TdsTypeCode.SqlInt), Target(target), environment).ErrorNumber);
    }
}
