using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class AssignmentTypeCheckTests
{
    private sealed class Environment : IAssignmentEnvironment
    {
        public bool CollationsDiffer { get; init; }

        public bool CollectionEqual { get; init; } = true;

        public bool UdtsEquivalent { get; init; }

        public bool ConsultsEncryptionChange => false;

        public bool HasBindEnvironment => true;

        public bool HasExpression => false;

        public bool ExpressionNamesSimpleColumn => false;

        public bool UsesCorrectDateTimeConversion => true;

        public bool AreUdtsEquivalent(TypeInfo source, TypeInfo target) => UdtsEquivalent;

        public int VectorDimensionCapacity(TypeInfo vector) => 0;

        public int CodePageOfCollation(int collationWord) => CollationClassification.CodePageOfCollation(collationWord);

        public bool CanCollateNonNChar(int collationWord) => true;

        public bool IsCodePageSupported(int codePage) => true;

        public bool IsLegacyLobTargetEligible(TypeInfo target) => true;

        public bool CollectionsEqual(TypeInfo first, TypeInfo second) => CollectionEqual;

        public bool CharacterCollationsDiffer(TypeInfo first, TypeInfo second) => CollationsDiffer;
    }

    private static TypeInfo Of(byte xvt, ushort length = 4, byte flags = 0) => new(xvt, flags, length, 10, 2, 0x0409);

    private static int Error(TypeInfo column, TypeInfo variable, Environment? environment = null) =>
        AssignmentTypeCheck.Check(column, variable, environment ?? new Environment()).ErrorNumber;

    [Fact]
    public void EqualTypesAreAccepted() => Assert.Equal(0, Error(Of(TdsTypeCode.SqlInt), Of(TdsTypeCode.SqlInt)));

    [Fact]
    public void ANullVariableTypeIsNotChecked() => Assert.Equal(0, Error(Of(TdsTypeCode.SqlInt), Of(0)));

    [Fact]
    public void DifferentTypesRaise425() => Assert.Equal(425, Error(Of(TdsTypeCode.SqlInt), Of(TdsTypeCode.SmallInt, 2)));

    [Fact]
    public void ANumericOrTimeTypeThatFailsTheSafetyCheckRaise4187()
    {
        Assert.Equal(4187, Error(Of(0x6a, 9) with { Precision = 20 }, Of(0x6a, 9) with { Precision = 5 }));
        Assert.Equal(0, Error(Of(0x6a, 9) with { Precision = 5 }, Of(0x6a, 9) with { Precision = 20 }));
    }

    [Fact]
    public void ALongerTargetThanSourceIsFineButAShorterOneRaises426()
    {
        Assert.Equal(0, Error(Of(TdsTypeCode.VarChar, 10), Of(TdsTypeCode.VarChar, 20)));
        var result = AssignmentTypeCheck.Check(Of(TdsTypeCode.VarChar, 20), Of(TdsTypeCode.VarChar, 10), new Environment());
        Assert.Equal(426, result.ErrorNumber);
        Assert.Equal(20, result.ColumnLength);
        Assert.Equal(10, result.VariableLength);
    }

    [Fact]
    public void ALargeObjectTargetFromABoundedSourceRaises426()
    {
        Assert.Equal(426, Error(Of(TdsTypeCode.VarChar, ushort.MaxValue), Of(TdsTypeCode.VarChar, 10)));
        Assert.Equal(0, Error(Of(TdsTypeCode.VarChar, ushort.MaxValue), Of(TdsTypeCode.VarChar, ushort.MaxValue)));
    }

    [Fact]
    public void ACollationConflictRaises549AfterTheLengthCheckPasses()
    {
        var environment = new Environment { CollationsDiffer = true };
        Assert.Equal(426, Error(Of(TdsTypeCode.VarChar, 20), Of(TdsTypeCode.VarChar, 10), environment));
        Assert.Equal(549, Error(Of(TdsTypeCode.VarChar, 10), Of(TdsTypeCode.VarChar, 20), environment));
    }

    [Fact]
    public void UserDefinedAndXmlTypesNeedEquivalenceAndEqualCollections()
    {
        Assert.Equal(425, Error(Of(TdsTypeCode.UserDefined, 100), Of(TdsTypeCode.UserDefined, 100)));
        Assert.Equal(0, Error(Of(TdsTypeCode.UserDefined, 100), Of(TdsTypeCode.UserDefined, 100), new Environment { UdtsEquivalent = true }));
        Assert.Equal(425, Error(Of(TdsTypeCode.Xml, 0), Of(TdsTypeCode.Xml, 0), new Environment { CollectionEqual = false }));
    }

    [Fact]
    public void EncryptedSidesSkipTheSameTypeTestsAndTheLengthCheck()
    {
        var encrypted = Of(TdsTypeCode.VarBinary, 40, 0x10);
        Assert.NotEqual(AssignmentTypeCheck.Truncation, Error(encrypted, Of(TdsTypeCode.VarBinary, 20, 0x10)));
    }
}
