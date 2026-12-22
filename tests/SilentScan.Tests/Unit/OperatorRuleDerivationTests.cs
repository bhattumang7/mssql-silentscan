using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class OperatorRuleDerivationTests
{
    private const int Comparison = 0x64;

    private const int Arithmetic = 0x57;

    private const int Intrinsic = 0x58;

    private const int Aggregate = 0x5a;

    private const int Equal = 2;

    private const int DefaultCollation = 0x3400d009;

    private const int ComparisonFirst = 0x44;

    private const int ComparisonCount = 0x1c;

    private const int EqualityFirst = 0x253;

    private const int EqualityCount = 0x1f;

    private sealed class Conversion : IConversionTargetEnvironment
    {
        public bool UsesCorrectDateTimeConversion => true;

        public int DefaultCollationWord => DefaultCollation;

        public bool AnsiPaddingOn => true;

        public bool ConsultsEncryptionChange => false;

        public bool HasBindEnvironment => false;

        public bool HasExpression => false;

        public bool ExpressionNamesSimpleColumn => false;

        public bool CanCollateNonNChar(int collationWord) => true;

        public bool IsCodePageSupported(int codePage) => true;

        public bool IsLegacyLobTargetEligible(TypeInfo target) => true;

        public bool AreUdtsEquivalent(TypeInfo source, TypeInfo target) => false;

        public int VectorDimensionCapacity(TypeInfo vector) => vector.Length;

        public int CodePageOfCollation(int collationWord) => 1252;
    }

    private sealed class Derivation(RuleOperator expression, BindErrors errors, RuleOperand[] operands) : OperatorRuleDerivation(expression, operands, errors)
    {
        public Derivation(RuleOperator expression, params RuleOperand[] operands)
            : this(expression, new BindErrors(), operands)
        {
        }

        public IReadOnlyList<EngineError> Errors => errors.Raised;

        public bool AnsiNulls { get; init; } = true;

        public bool AnsiPadding { get; init; } = true;

        public int Compatibility { get; init; } = 160;

        public bool VectorSetting { get; init; }

        public bool CastSucceeds { get; init; } = true;

        public int Question { get; init; }

        public List<int> Casts { get; } = [];

        public List<(int Code, int Score, int Rule)> NoMatches { get; } = [];

        public List<int> OtherCallbacks { get; } = [];

        protected override bool AnsiNullsOn => AnsiNulls;

        protected override bool AnsiPaddingOn => AnsiPadding;

        protected override int CompatibilityLevel => Compatibility;

        protected override bool SessionAllowsVectorComparison => VectorSetting;

        protected override int DefaultCollationWord => DefaultCollation;

        protected override IImplicitConversionEnvironment CompileTimeEnvironment => new Conversion();

        protected override IConversionTargetEnvironment ConversionEnvironment(int? operandIndex) => new Conversion();

        protected override bool AggregateAnswers(int question) => question == Question;

        protected override bool TryCastOperand(int index, AlgTypeInfo target, bool raise)
        {
            Casts.Add(index);
            return CastSucceeds;
        }

        protected override void ReportNoMatch(int bestCode, int bestScore, int bestRule) => NoMatches.Add((bestCode, bestScore, bestRule));

        protected override bool RunOtherCallback(int callback, AlgTypeInfo[] elements, bool raise)
        {
            OtherCallbacks.Add(callback);
            return true;
        }
    }

    private static RuleOperand Operand(byte xvt, byte label = 2, int collation = 1, int operatorClass = ScalarClassNo.Identifier, bool variable = false) =>
        new(TypeInfoConstruction.Init(xvt) with { CollationWord = collation }, label, operatorClass, variable);

    private static RuleOperand Vector(byte scale, ushort length) =>
        new(new TypeInfo(TdsTypeCode.VarBinary, 0, length, 0, scale, 0) { Dword4 = 0xff }, 0, ScalarClassNo.Identifier);

    private static RuleOperator Compare(int kind = Equal) => new(Comparison, kind, 0, 1);

    private static Derivation Run(out bool succeeded, int kind, params RuleOperand[] operands)
    {
        var derivation = new Derivation(Compare(kind), operands);
        succeeded = derivation.Derive(ComparisonFirst, ComparisonCount, true);
        return derivation;
    }

    [Fact]
    public void TheRuleTableHasEveryRow()
    {
        var row = OperatorRule.At(0x4f);
        Assert.Equal((0x68, 1, 2, OperatorRuleDerivation.NumericCallback), (row.ResultTypeCode, row.PairMode, row.ParameterCount, row.Callback));
        Assert.Throws<ArgumentOutOfRangeException>(() => OperatorRule.At(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => OperatorRule.At(OperatorRule.Count));
    }

    [Theory]
    [InlineData(TdsTypeCode.VarChar, TdsTypeCode.SqlInt, 0)]
    [InlineData(TdsTypeCode.SqlInt, TdsTypeCode.VarChar, 1)]
    public void TheLowerOperandIsCastAndTheResultIsBit(byte first, byte second, int cast)
    {
        var derivation = Run(out var succeeded, Equal, Operand(first), Operand(second));
        Assert.True(succeeded);
        Assert.Equal([cast], derivation.Casts);
        Assert.Equal(TdsTypeCode.Bit, derivation.ResultType.Xvt);
        Assert.Equal(0, derivation.ResultType.Flags);
        Assert.All(derivation.Elements, element => Assert.Equal(TdsTypeCode.SqlInt, element.Type.Xvt));
    }

    [Fact]
    public void ARefusedCastStopsTheDerivation()
    {
        var derivation = new Derivation(Compare(), Operand(TdsTypeCode.VarChar), Operand(TdsTypeCode.SqlInt)) { CastSucceeds = false };
        Assert.False(derivation.Derive(ComparisonFirst, ComparisonCount, true));
    }

    [Fact]
    public void TheResultIsNotNullOnlyWhenEveryOperandIs()
    {
        var first = Operand(TdsTypeCode.SqlInt);
        var derivation = Run(out _, Equal, first with { Type = first.Type with { Flags = 1 } }, first with { Type = first.Type with { Flags = 1 } });
        Assert.Equal(1, derivation.ResultType.Flags);
    }

    [Fact]
    public void ANumericPairRunsTheNumericCallback()
    {
        var derivation = Run(out var succeeded, Equal, Operand(TdsTypeCode.Numeric), Operand(TdsTypeCode.VarChar));
        Assert.True(succeeded);
        Assert.Equal(TdsTypeCode.Numeric, derivation.Elements[1].Type.Xvt);
        Assert.Equal(derivation.Elements[0].Type.Precision, derivation.Elements[1].Type.Precision);
    }

    [Fact]
    public void ASmallIntegerVariableAgainstAStringWidensBothToInteger()
    {
        var derivation = Run(out var succeeded, Equal, Operand(TdsTypeCode.SmallInt, variable: true), Operand(TdsTypeCode.VarChar));
        Assert.True(succeeded);
        Assert.All(derivation.Elements, element => Assert.Equal(TdsTypeCode.SqlInt, element.Type.Xvt));
    }

    [Theory]
    [InlineData(TdsTypeCode.Xml, TdsTypeCode.Xml, 305, true)]
    [InlineData(TdsTypeCode.Json, TdsTypeCode.Json, 13636, true)]
    public void XmlAndJsonEqualityIsReported(byte first, byte second, int error, bool succeeded)
    {
        var derivation = Run(out var result, Equal, Operand(first), Operand(second));
        Assert.Equal(succeeded, result);
        Assert.Equal([new EngineError(error, null, 1)], derivation.Errors);
    }

    [Fact]
    public void TextAgainstTheUntypedNullIsRefusedUnderAnsiNulls()
    {
        var derivation = new Derivation(Compare(), Operand(0x1f, operatorClass: ScalarClassNo.Constant), Operand(TdsTypeCode.Text));
        Assert.False(derivation.Derive(EqualityFirst, EqualityCount, true));
        Assert.Equal([new EngineError(306, null, 1)], derivation.Errors);
        var lenient = new Derivation(Compare(), Operand(0x1f, operatorClass: ScalarClassNo.Constant), Operand(TdsTypeCode.Text)) { AnsiNulls = false };
        Assert.True(lenient.Derive(EqualityFirst, EqualityCount, true));
    }

    [Fact]
    public void DifferentImplicitCollationsOfNarrowStringsConflict()
    {
        var derivation = new Derivation(Compare(), Operand(TdsTypeCode.VarChar, collation: 5), Operand(TdsTypeCode.VarChar, collation: 6));
        Assert.False(derivation.Derive(EqualityFirst, EqualityCount, true));
        Assert.Equal([new EngineError(468, null, 9)], derivation.Errors);
    }

    [Fact]
    public void TheStrongerCollationIsCastOntoTheOtherOperand()
    {
        var derivation = Run(out var succeeded, Equal, Operand(TdsTypeCode.NVarChar, 2, 5), Operand(TdsTypeCode.NVarChar, 1, 6));
        Assert.True(succeeded);
        Assert.Equal([1], derivation.Casts);
        Assert.All(derivation.Elements, element => Assert.Equal((5, (byte)2), (element.Type.CollationWord, element.CharacterFlag)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NoMatchingRuleIsReportedOnlyWhenRaising(bool raise)
    {
        var derivation = new Derivation(Compare(), Operand(TdsTypeCode.SqlInt), Operand(TdsTypeCode.SqlInt), Operand(TdsTypeCode.SqlInt));
        Assert.False(derivation.Derive(ComparisonFirst, ComparisonCount, raise));
        Assert.Equal(raise ? 1 : 0, derivation.NoMatches.Count);
        Assert.Empty(derivation.Errors);
    }

    [Theory]
    [InlineData(0x10, TdsTypeCode.SqlInt, true)]
    [InlineData(0x10, TdsTypeCode.UserDefined, false)]
    [InlineData(0, TdsTypeCode.SqlInt, false)]
    public void NoMatchWithAnEncryptedOperandRaises(byte flags, byte xvt, bool raises)
    {
        var encrypted = Operand(xvt) with { Type = TypeInfoConstruction.Init(xvt) with { Flags = flags } };
        var derivation = new Derivation(Compare(), encrypted, encrypted);
        Assert.False(derivation.Derive(ComparisonFirst, 0, false));
        Assert.Equal(raises ? [new EngineError(33276, null, 3)] : [], derivation.Errors);
    }

    [Fact]
    public void TheBestPartialMatchIsRemembered()
    {
        var derivation = new Derivation(Compare(), Operand(TdsTypeCode.Date), Operand(TdsTypeCode.BigInt));
        Assert.False(derivation.Derive(0x4e, 1, true));
        Assert.Equal([(3, 1, 0x4e)], derivation.NoMatches.Select(match => (match.Code, match.Score % 0x64, match.Rule)));
    }

    [Fact]
    public void ADifferentChildCountScoresByWhetherThereAreTooMany()
    {
        var score = -1;
        Assert.Equal(1, new Derivation(Compare(), Operand(TdsTypeCode.SqlInt)).Matches(0x44, ref score));
        Assert.Equal(0, score);
        var three = Operand(TdsTypeCode.SqlInt);
        Assert.Equal(1, new Derivation(Compare(), three, three, three).Matches(0x44, ref score));
        Assert.Equal(1, score);
    }

    [Theory]
    [InlineData(TdsTypeCode.Numeric, TdsTypeCode.Numeric, 4, 2)]
    [InlineData(TdsTypeCode.Numeric, TdsTypeCode.Date, 3, 101)]
    [InlineData(TdsTypeCode.Date, TdsTypeCode.Numeric, 3, 1)]
    [InlineData(TdsTypeCode.Date, TdsTypeCode.Date, 2, 0)]
    public void PerPositionMatchingBonusesAMatchedFirstOperand(byte first, byte second, int code, int score)
    {
        var actual = -1;
        Assert.Equal(code, new Derivation(Compare(), Operand(first), Operand(second)).Matches(0x4e, ref actual));
        Assert.Equal(score, actual);
    }

    [Theory]
    [InlineData(TdsTypeCode.SqlInt, TdsTypeCode.BigInt, 4)]
    [InlineData(TdsTypeCode.BigInt, TdsTypeCode.SqlInt, 4)]
    [InlineData(TdsTypeCode.SqlInt, TdsTypeCode.SqlInt, 2)]
    [InlineData(TdsTypeCode.BigInt, TdsTypeCode.Date, 4)]
    [InlineData(TdsTypeCode.Date, TdsTypeCode.Date, 2)]
    public void PairMatchingTriesBothOrders(byte first, byte second, int code)
    {
        var score = -1;
        Assert.Equal(code, new Derivation(Compare(), Operand(first), Operand(second)).Matches(0x52, ref score));
    }

    [Fact]
    public void APartialPairMatchGetsTheBonus()
    {
        var score = -1;
        Assert.Equal(3, new Derivation(Compare(), Operand(TdsTypeCode.Date), Operand(TdsTypeCode.SqlInt)).Matches(0x45, ref score));
        Assert.Equal(101, score);
    }

    [Theory]
    [InlineData(Intrinsic, 0x275, 0, TdsTypeCode.VarBinary, 8116, 5)]
    [InlineData(Intrinsic, 0x278, 0, TdsTypeCode.VarBinary, 0, 0)]
    [InlineData(Aggregate, 0, 0x44, TdsTypeCode.Binary, 8116, 5)]
    [InlineData(Aggregate, 0, 0x49, TdsTypeCode.Binary, 8116, 5)]
    [InlineData(Aggregate, 0, 4, TdsTypeCode.Binary, 0, 0)]
    public void SomeFunctionsRefuseBinaryOperands(int operatorClass, int intrinsic, int question, byte xvt, int error, int state)
    {
        var derivation = new Derivation(new RuleOperator(operatorClass, 0, intrinsic, 1), Operand(xvt)) { Question = question };
        var score = 0;
        Assert.Equal(4, derivation.Matches(0x9f, ref score));
        Assert.Equal(error == 0 ? [] : [new EngineError(error, null, state)], derivation.Errors);
    }

    [Theory]
    [InlineData(Intrinsic, 0x18e, 0, false)]
    [InlineData(Intrinsic, 0x18f, 0, true)]
    [InlineData(Aggregate, 0, 4, false)]
    [InlineData(Aggregate, 0, 0x24, false)]
    [InlineData(Aggregate, 0, 5, true)]
    [InlineData(Comparison, 0, 0, true)]
    public void VectorOperandsAreRefusedOutsideTheListedFunctions(int operatorClass, int intrinsic, int question, bool refused)
    {
        var derivation = new Derivation(new RuleOperator(operatorClass, 0, intrinsic, 1), Vector(0, 3)) { Question = question };
        var score = 0;
        derivation.Matches(0x9f, ref score);
        Assert.Equal(refused ? [new EngineError(8116, null, 6)] : [], derivation.Errors);
    }

    [Theory]
    [InlineData(0, 3, 0, 3, true, Comparison, 2, false)]
    [InlineData(0, 3, 0, 3, false, Comparison, 2, true)]
    [InlineData(0, 3, 0, 3, true, Arithmetic, 2, true)]
    [InlineData(0, 3, 0, 3, true, Comparison, 3, true)]
    [InlineData(0, 3, 1, 3, true, Comparison, 2, true)]
    [InlineData(0, 3, 0, 4, true, Comparison, 2, true)]
    public void TwoVectorsNeedTheSameShapeAndTheSetting(byte scale1, ushort length1, byte scale2, ushort length2, bool setting, int operatorClass, int kind, bool invalid)
    {
        var derivation = new Derivation(new RuleOperator(operatorClass, kind, 0, 1), Vector(scale1, length1), Vector(scale2, length2)) { VectorSetting = setting };
        Assert.Equal(invalid, derivation.IsInvalidVectorOperation());
    }

    [Theory]
    [InlineData(0x1f, Comparison, 0x42, false)]
    [InlineData(0x1f, Comparison, 0x25, false)]
    [InlineData(0x1f, Comparison, 2, true)]
    [InlineData(0x1f, Arithmetic, 0x25, true)]
    [InlineData(TdsTypeCode.SqlInt, Comparison, 0x25, true)]
    public void OneVectorIsValidOnlyInANullTest(byte other, int operatorClass, int kind, bool invalid)
    {
        var expression = new RuleOperator(operatorClass, kind, 0, 1);
        Assert.Equal(invalid, new Derivation(expression, Vector(0, 3), Operand(other)).IsInvalidVectorOperation());
        Assert.Equal(invalid, new Derivation(expression, Operand(other), Vector(0, 3)).IsInvalidVectorOperation());
    }

    [Fact]
    public void TwoPlainOperandsAreValidAndAnInvalidVectorPairMatchesNothing()
    {
        Assert.False(new Derivation(Compare(), Operand(TdsTypeCode.SqlInt), Operand(TdsTypeCode.SqlInt)).IsInvalidVectorOperation());
        var score = -1;
        Assert.Equal(2, new Derivation(Compare(), Vector(0, 3), Operand(TdsTypeCode.SqlInt)).Matches(0x52, ref score));
    }

    [Theory]
    [InlineData(2u, true)]
    [InlineData(5u, true)]
    [InlineData(0x25u, true)]
    [InlineData(0x42u, true)]
    [InlineData(3u, false)]
    [InlineData(0x43u, false)]
    public void EqualityKinds(uint kind, bool equal) => Assert.Equal(equal, OperatorRuleDerivation.IsEqualComparison(kind));

    [Theory]
    [InlineData(0x6c, 0x6a, 0, 0x6a)]
    [InlineData(0x6c, 0x6c, 0, 0x6c)]
    [InlineData(0x6c, 0x38, 0x6a, 0x6a)]
    [InlineData(0x6c, 0x38, 0x6c, 0x6c)]
    [InlineData(0xad, 0xad, 0, 0xad)]
    [InlineData(0xad, 0xaf, 0, 0xa5)]
    [InlineData(0xaf, 0xaf, 0, 0xaf)]
    [InlineData(0xaf, 0xef, 0, 0xaf)]
    [InlineData(0xaf, 0xa7, 0, 0xa7)]
    [InlineData(0xef, 0xaf, 0, 0xef)]
    [InlineData(0xef, 0xef, 0, 0xef)]
    [InlineData(0xef, 0xe7, 0, 0xe7)]
    [InlineData(0x38, 0xaf, 0, 0x38)]
    public void ParameterClassMarkersFollowTheOperand(byte target, byte own, byte other, byte expected) =>
        Assert.Equal(expected, OperatorRuleDerivation.FinalizeParameterType(target, own, other));

    private static AlgTypeInfo Element(byte xvt, byte flags = 0) => new(new TypeInfo(xvt, flags, 1, 0, 0, 0), 0, 0);

    [Theory]
    [InlineData(0x6c, 0x6a, 0x6a, true, 0x6a)]
    [InlineData(0x6c, 0x6a, 0x6c, true, 0x6c)]
    [InlineData(0x6c, 0x6c, 0x6a, true, 0x6c)]
    [InlineData(0x6c, 0x6a, 0x6c, false, 0x6a)]
    [InlineData(0x6c, 0x38, 0x6a, false, 0x6c)]
    [InlineData(0xad, 0xa5, 0, false, 0xa5)]
    [InlineData(0xad, 0xad, 0, false, 0xad)]
    [InlineData(0xaf, 0xa7, 0, false, 0xa7)]
    [InlineData(0xaf, 0xaf, 0, false, 0xaf)]
    [InlineData(0xef, 0xe7, 0, false, 0xe7)]
    [InlineData(0xef, 0xef, 0, false, 0xef)]
    [InlineData(0x68, 0xa7, 0, false, 0x68)]
    public void ResultClassMarkersFollowTheFirstOperand(byte code, byte first, byte second, bool arithmetic, byte expected) =>
        Assert.Equal(expected, OperatorRuleDerivation.FinalizeResultType(code, [Element(first), Element(second)], arithmetic));

    [Fact]
    public void AResultMarkerWithoutOperandsIsKept() =>
        Assert.Equal(TdsTypeCode.Numeric, OperatorRuleDerivation.FinalizeResultType(TdsTypeCode.Numeric, [], false));

    [Theory]
    [InlineData(TdsTypeCode.UserDefined, 0, true)]
    [InlineData(TdsTypeCode.UserDefined, 0x10, false)]
    [InlineData(TdsTypeCode.VarChar, 0, true)]
    [InlineData(TdsTypeCode.SqlChar, 0, false)]
    public void VariableTypes(byte xvt, byte flags, bool variable) =>
        Assert.Equal(variable, OperatorRuleDerivation.IsVariable(Element(xvt, flags).Type));

    [Theory]
    [InlineData(0, 1)]
    [InlineData(9, 1)]
    [InlineData(10, 2)]
    [InlineData(99, 2)]
    [InlineData(100, 3)]
    [InlineData(999, 3)]
    [InlineData(1000, 4)]
    [InlineData(9999, 4)]
    [InlineData(10000, 5)]
    [InlineData(99999, 5)]
    [InlineData(100000, 6)]
    [InlineData(999999, 6)]
    [InlineData(1000000, 7)]
    [InlineData(10000000, 8)]
    [InlineData(100000000, 9)]
    [InlineData(1000000000, 10)]
    [InlineData(-9, 1)]
    [InlineData(-10000, 6)]
    [InlineData(int.MinValue, 10)]
    public void ConstantDigits(int value, int digits) => Assert.Equal(digits, OperatorRuleDerivation.IntegerConstantPrecision(value));

    [Theory]
    [InlineData(TdsTypeCode.SqlInt, false, false, 1234, 4)]
    [InlineData(TdsTypeCode.SqlInt, false, true, 1234, 1)]
    [InlineData(TdsTypeCode.SqlInt, true, false, 1234, 10)]
    [InlineData(TdsTypeCode.SmallInt, false, false, 0x10007, 1)]
    [InlineData(TdsTypeCode.TinyInt, false, false, 0x105, 1)]
    public void AnIntegerConstantTakesItsOwnPrecision(byte xvt, bool keeps, bool isNull, int value, int precision)
    {
        var constant = Operand(xvt, operatorClass: ScalarClassNo.Constant) with { Constant = new RuleConstant(keeps, isNull, value) };
        var derivation = new Derivation(new RuleOperator(Arithmetic, 0, 0, 1), constant, Operand(TdsTypeCode.Numeric));
        Assert.True(derivation.Derive(0xe8, 1, true));
        Assert.Equal(precision, derivation.Elements[0].Type.Precision);
    }

    [Fact]
    public void AVariableOperandIsMadeACharacterResultByTheRule()
    {
        var derivation = new Derivation(new RuleOperator(Intrinsic, 0, 0, 1), Operand(TdsTypeCode.VarBinary), Operand(TdsTypeCode.SqlInt));
        Assert.True(derivation.Derive(0, 1, true));
        Assert.Equal(TdsTypeCode.VarChar, derivation.ResultType.Xvt);
        Assert.Equal(0x1f40, derivation.ResultType.Length);
    }

    [Fact]
    public void XmlResultsUnifyOrStop()
    {
        var xml = Element(TdsTypeCode.Xml);
        Assert.True(OperatorRuleDerivation.TryUnifyXml([xml, Element(TdsTypeCode.SqlInt), xml], true, out var unified));
        Assert.Equal(xml.Type, unified);
        Assert.False(OperatorRuleDerivation.TryUnifyXml([xml, xml with { Type = xml.Type with { Word2 = 3 } }], true, out _));
        Assert.True(OperatorRuleDerivation.TryUnifyXml([Element(TdsTypeCode.SqlInt)], false, out var fresh));
        Assert.Equal((TdsTypeCode.Xml, (byte)1), (fresh.Xvt, fresh.Flags));
    }

    [Theory]
    [InlineData(TdsTypeCode.SqlInt, 0, true)]
    [InlineData(TdsTypeCode.UniqueIdentifier, 0, false)]
    [InlineData(TdsTypeCode.SqlInt, 0x10, false)]
    public void AConvertibleEntryTakesWhatConvertsImplicitly(byte xvt, byte flags, bool matches)
    {
        var parameter = OperatorRule.At(0x153).FirstParameter;
        var operand = TypeInfoConstruction.Init(xvt) with { Flags = flags };
        var derivation = new Derivation(Compare(), Operand(xvt));
        Assert.Equal(matches, derivation.ParameterMatches(operand, parameter));
    }

    [Theory]
    [InlineData(4, 4, 0)]
    [InlineData(2, 0, 2)]
    [InlineData(6, 4, 2)]
    [InlineData(0, 0, 0)]
    public void AStringResultTakesTheOperandCollationAndTrimFlags(byte flags, int forced, int noTrim)
    {
        var operand = Operand(TdsTypeCode.SqlChar, collation: 7);
        operand = operand with { Type = operand.Type with { Flags = flags } };
        var derivation = new Derivation(new RuleOperator(Aggregate, 0, 0, 1), operand);
        Assert.True(derivation.Derive(0x8c, 1, true));
        Assert.Equal(7, derivation.ResultType.CollationWord);
        Assert.Equal(forced, derivation.ResultType.Flags & 4);
        Assert.Equal(noTrim, derivation.ResultType.Flags & 2);
        Assert.Equal(2, derivation.ResultCoercibility);
    }

    [Theory]
    [InlineData(Intrinsic, 0x178, 90, 0)]
    [InlineData(Intrinsic, 0x178, 100, 2)]
    [InlineData(Intrinsic, 0x179, 90, 2)]
    [InlineData(Comparison, 0x178, 90, 2)]
    public void OneFunctionKeepsPaddingBelowTheNewerLevel(int operatorClass, int intrinsic, int level, int noTrim)
    {
        var derivation = new Derivation(new RuleOperator(operatorClass, Equal, intrinsic, 1), Operand(TdsTypeCode.NVarChar), Operand(TdsTypeCode.VarChar)) { Compatibility = level };
        Assert.True(derivation.Derive(0x59, 1, true));
        Assert.Equal(noTrim, derivation.Elements[1].Type.Flags & 2);
    }

    [Theory]
    [InlineData(TdsTypeCode.NVarChar)]
    [InlineData(TdsTypeCode.NChar)]
    public void AnUntypedNullTakesTheOtherStringCollation(byte peer)
    {
        var derivation = new Derivation(Compare(), Operand(peer, collation: 42), Operand(0x1f, 1, 0, ScalarClassNo.Constant));
        Assert.True(derivation.Derive(0x59, 1, true));
        Assert.Equal(42, derivation.Elements[1].Type.CollationWord);
    }

    [Fact]
    public void ARuleWithoutParametersMatchesWithoutOperands()
    {
        var score = -1;
        Assert.Equal(OperatorRuleDerivation.FullMatch, new Derivation(Compare()).Matches(0x20, ref score));
        Assert.Equal(-1, score);
    }

    [Theory]
    [InlineData(0xffff, TdsTypeCode.VarBinary, 8000, 4)]
    [InlineData(10, TdsTypeCode.VarBinary, 10, 0)]
    public void AnEntryWithoutATargetConvertsOnlyUnlimitedOperandsOfUnlimitedRules(int length, byte xvt, int held, int unlimited)
    {
        var operand = Operand(xvt);
        operand = operand with { Type = operand.Type with { Length = (ushort)length } };
        var derivation = new Derivation(new RuleOperator(Intrinsic, 0, 0, 1), Operand(TdsTypeCode.SqlInt), operand, Operand(TdsTypeCode.NVarChar));
        derivation.Derive(0x1c9, 1, true);
        Assert.Equal(xvt, derivation.Elements[1].Type.Xvt);
        Assert.Equal(held, derivation.Elements[1].Type.Length);
        Assert.Equal(unlimited, derivation.Elements[1].ConversionFlags & 4);
    }

    [Fact]
    public void AnXmlResultComesFromTheXmlOperand()
    {
        var operand = Operand(TdsTypeCode.Xml);
        var derivation = new Derivation(new RuleOperator(Intrinsic, 0, 0, 1), operand);
        Assert.True(derivation.Derive(0x32, 1, true));
        Assert.Equal(TdsTypeCode.Xml, derivation.ResultType.Xvt);
        Assert.Equal(0, derivation.ResultCoercibility);
    }

    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(1, 0, 0)]
    [InlineData(0, 1, 0)]
    public void SomeResultsAreNotNullOnlyWhenEveryOperandIs(byte first, byte second, int notNull)
    {
        var left = Operand(TdsTypeCode.VarBinary);
        var right = Operand(TdsTypeCode.VarBinary);
        var derivation = new Derivation(
            new RuleOperator(Intrinsic, 0, 0, 1),
            left with { Type = left.Type with { Flags = first } },
            right with { Type = right.Type with { Flags = second } });
        Assert.True(derivation.Derive(0x1a, 1, true));
        Assert.Equal(notNull, derivation.ResultType.Flags & 1);
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 0)]
    public void AStringResultWithoutStringOperandsFollowsThePaddingSetting(bool padding, int noTrim)
    {
        var derivation = new Derivation(new RuleOperator(Intrinsic, 0, 0, 1), Operand(TdsTypeCode.SqlInt)) { AnsiPadding = padding };
        Assert.True(derivation.DeriveResult(OperatorRule.At(0x21) with { ResultTypeCode = TdsTypeCode.VarChar }, true));
        Assert.Equal(noTrim, derivation.ResultType.Flags & 6);
    }

    [Fact]
    public void AWideStringResultKeepsTrailingBlanks()
    {
        var derivation = new Derivation(new RuleOperator(Intrinsic, 0, 0, 1), Operand(TdsTypeCode.NChar));
        Assert.True(derivation.Derive(0x18, 1, true));
        Assert.Equal(2, derivation.ResultType.Flags & 6);
    }

    [Fact]
    public void OtherCallbacksAreLeftToTheCaller()
    {
        var derivation = new Derivation(new RuleOperator(Intrinsic, 0, 0, 1), Operand(TdsTypeCode.SqlChar));
        Assert.True(derivation.Derive(1, 1, true));
        Assert.Single(derivation.OtherCallbacks);
    }
}
