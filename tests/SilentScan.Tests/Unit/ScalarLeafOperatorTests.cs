using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;
using Xunit;

namespace SilentScan.Tests.Unit;

internal static class LeafNodes
{
    public static BindSession Session() =>
        BindSession.For(CatalogBuilder.Build([SqlScriptParser.ParseText("schema.sql", "CREATE TABLE dbo.T (number int);")]));

    public static BoundExpression Constant(object arena, byte xvt, int value = 1, bool isNull = false) =>
        new(new BoundConstant(arena, TypeInfoConstruction.Init(xvt), new RuleConstant(false, isNull, value), 5));

    public static (BoundExpression Node, BoundIntrinsic Operator) Call(object arena, string name, int arguments, params BoundExpression[] children)
    {
        var entry = BuiltinRuleTable.Find(name, arguments) ?? throw new NotSupportedException(name);
        var intrinsic = new BoundIntrinsic(arena, entry);
        return (new BoundExpression(intrinsic, children), intrinsic);
    }
}

public sealed class ConstantOperatorTests
{
    [Theory]
    [InlineData(TdsTypeCode.SqlFloat, 0x62)]
    [InlineData(TdsTypeCode.Real, 0x62)]
    [InlineData(TdsTypeCode.Numeric, 0)]
    [InlineData(TdsTypeCode.SqlInt, 0)]
    public void OnlyApproximateConstantsMakeTheQueryImprecise(byte xvt, int reason)
    {
        var derivation = new ScalarDerivation(LeafNodes.Session());
        var node = LeafNodes.Constant(derivation.Arena, xvt);

        Assert.True(node.Operator.DeriveType(node, derivation, true));

        Assert.Equal(reason, derivation.Query.ImpreciseReason);
        Assert.Equal(0, derivation.Query.NonDeterministicReason);
    }

    [Theory]
    [InlineData(TdsTypeCode.NVarChar, 1)]
    [InlineData(TdsTypeCode.VarChar, 1)]
    [InlineData(TdsTypeCode.SqlInt, 0)]
    public void CoercibilityFollowsWhetherTheConstantIsCharacter(byte xvt, byte coercibility)
    {
        var derivation = new ScalarDerivation(LeafNodes.Session());
        var node = LeafNodes.Constant(derivation.Arena, xvt);

        node.Operator.DeriveType(node, derivation, true);

        Assert.Equal(coercibility, node.Operator.Coercibility);
        Assert.True(node.Operator.TypeDerived);
    }

    [Fact]
    public void CharacterConstantTakesTheDefaultCollation()
    {
        var derivation = new ScalarDerivation(LeafNodes.Session());
        var node = LeafNodes.Constant(derivation.Arena, TdsTypeCode.VarChar);

        node.Operator.DeriveType(node, derivation, true);

        Assert.Equal(derivation.DefaultCollationWord, node.Operator.Type.CollationWord);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public void NullValueClearsTheNotNullFlag(bool isNull, int flag)
    {
        var constant = new BoundConstant(new object(), TypeInfoConstruction.Create(TdsTypeCode.SqlInt, false), new RuleConstant(false, isNull, 0), 0);

        Assert.Equal(flag, constant.Type.Flags & 1);
    }

    [Fact]
    public void NullConstantHasNoCoercibilityAndTheGivenType()
    {
        var constant = BoundConstant.NullOf(new object(), TypeInfoConstruction.Init(TdsTypeCode.BigInt));

        Assert.Equal((TdsTypeCode.BigInt, (byte)0), (constant.Type.Xvt, constant.Coercibility));
        Assert.True(constant.Value.IsNull);
    }

    private sealed class Registry : EncryptionClassRegistry<object, object>
    {
        private readonly HashSet<object> _members = [];

        public override bool SecureEnclaveRulesEnabled => true;

        public override bool RichQueriesEnabled => true;

        protected override long AvailableStackBytes => long.MaxValue;

        protected override bool IsInClass(object expression) => _members.Contains(expression);

        protected override void CreateClass(object expression) => _members.Add(expression);

        protected override object Representative(object expression) => expression;

        protected override object Union(object first, object second) => first;

        protected override IReadOnlyList<object?> Children(object expression) => [];

        protected override void DeduceOperator(object expression) => Register(expression, EncryptionMetadata.Plaintext);

        protected override byte ReferenceKind(object reference) => 0;

        protected override object DefinitionOf(object reference) => reference;

        protected override object NewReferenceExpression(object reference) => reference;

        protected override void Raise(int errorNumber) => throw new InvalidOperationException();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EncryptionClassOfAConstantDependsOnNull(bool isNull)
    {
        var registry = new Registry();
        var expression = new object();

        var representative = ConstantEncryptionDeduction.Deduce(registry, expression, isNull);

        Assert.Equal(isNull ? EncryptionMetadata.Randomized : EncryptionMetadata.Plaintext, registry.DescriptorOf(representative));
    }
}

public sealed class IntrinsicDeterminismTests
{
    private static (ScalarDerivation Derivation, BoundIntrinsic Operator) Check(string name, params int?[] arguments)
    {
        var derivation = new ScalarDerivation(LeafNodes.Session());
        var children = arguments
            .Select(value => value is { } present
                ? BuiltinArguments.IntConstant(derivation.Arena, present)
                : new BoundExpression(new BoundConstant(
                    derivation.Arena,
                    TypeInfoConstruction.Init(0x1f) with { Flags = 1 },
                    new RuleConstant(false, false, 0, 0xff),
                    0)))
            .ToArray();
        var (node, intrinsic) = LeafNodes.Call(derivation.Arena, name, arguments.Count(value => value is not null), children);
        derivation.CheckIntrinsicDeterminism(node, intrinsic);
        return (derivation, intrinsic);
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(10, false)]
    [InlineData(0, true)]
    [InlineData(4, true)]
    public void DatePartDependsOnSettingsOnlyForWeekParts(int part, bool deterministic)
    {
        var (derivation, intrinsic) = Check("datepart", part, 1);

        Assert.Equal(deterministic, intrinsic.Deterministic);
        Assert.Equal(deterministic ? 0 : 0x58, derivation.Query.NonDeterministicReason);
        Assert.Equal(deterministic ? 0x29c : 0xe1, derivation.Query.RecordedBuiltin);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(7, true)]
    public void RandIsDeterministicOnlyWithASeed(int? seed, bool deterministic)
    {
        var (derivation, intrinsic) = Check("rand", seed);

        Assert.Equal(deterministic, intrinsic.Deterministic);
        Assert.Equal(0x58, derivation.Query.ImpreciseReason);
        Assert.Equal(0x104, derivation.Query.RecordedBuiltin);
    }

    [Theory]
    [InlineData("getdate", false, false)]
    [InlineData("newid", false, false)]
    [InlineData("sqrt", true, true)]
    [InlineData("abs", true, false)]
    public void FlagsDecideTheOtherBuiltins(string name, bool deterministic, bool imprecise)
    {
        var arguments = name is "sqrt" or "abs" ? new int?[] { 1 } : [];

        var (derivation, intrinsic) = Check(name, arguments);

        Assert.Equal(deterministic, intrinsic.Deterministic);
        Assert.Equal(imprecise ? 0x58 : 0, derivation.Query.ImpreciseReason);
    }
}

public sealed class IntrinsicArgumentTypeTests
{
    [Theory]
    [InlineData("FORMATMESSAGE(day, 1)", 8116, 1, new[] { "date", "1", "formatmessage" })]
    [InlineData("FORMATMESSAGE('%s', approximate)", 2748, 1, new[] { "float", "1" })]
    [InlineData("FORMATMESSAGE('%s', number, day)", 2748, 1, new[] { "date", "2" })]
    [InlineData("ai_classify(number, 'a')", 8116, 12, new[] { "int", "1", "ai_classify" })]
    [InlineData("ai_classify('x', large)", 8116, 12, new[] { "varchar(max)", "2", "ai_classify" })]
    [InlineData("ai_extract('x', NULL)", 8116, 12, new[] { "NULL", "2", "ai_extract" })]
    public void RefusedArgumentTypesCarryNumberStateAndArguments(string expression, int number, int state, string[] arguments)
    {
        var (derived, raised) = ScalarDerivationFixture.Derive(expression);

        Assert.Equal(number, derived.ErrorNumber);
        Assert.Equal((16, state), (raised[0].Severity, raised[0].State));
        Assert.Equal(arguments, raised[0].Arguments.Select(argument => argument?.ToString()));
    }

    [Theory]
    [InlineData("FORMATMESSAGE(narrow, number, keyed, wide, NULL, bytes)")]
    [InlineData("FORMATMESSAGE(number, fixedText)")]
    [InlineData("FORMATMESSAGE(NULL)")]
    public void FormatMessageReturnsNationalText(string expression)
    {
        var (derived, raised) = ScalarDerivationFixture.Derive(expression);

        Assert.Empty(raised);
        Assert.Equal((SqlTypeCategory.NVarChar, false), (derived.Type!.Category, derived.Type.IsMax));
    }

    [Theory]
    [InlineData("ai_classify(large, 'a')")]
    [InlineData("ai_classify(NULL, 'a', 'b')")]
    [InlineData("ai_extract(wide, narrow)")]
    public void AiClassificationReturnsUnlimitedText(string expression)
    {
        var (derived, raised) = ScalarDerivationFixture.Derive(expression);

        Assert.Empty(raised);
        Assert.Equal((SqlTypeCategory.VarChar, true), (derived.Type!.Category, derived.Type.IsMax));
    }
}

public sealed class IntrinsicFoldTests
{
    private static BoundExpression[] Arguments(int count) =>
        [.. Enumerable.Range(0, count).Select(_ => LeafNodes.Constant(new object(), TdsTypeCode.SqlInt))];

    [Fact]
    public void LikeHidesItsRangeArgumentsWhileFolding()
    {
        var arguments = Arguments(6);
        var (node, intrinsic) = LeafNodes.Call(new object(), "like", 2, arguments);

        var prepared = IntrinsicFold.Prepare(node, intrinsic, false, _ => throw new InvalidOperationException());

        Assert.True(prepared);
        Assert.Equal(3, node.Children.Length);
        IntrinsicFold.Complete(node, intrinsic, prepared);
        Assert.Equal(arguments, node.Children);
    }

    [Fact]
    public void LikeWithThreeArgumentsIsNotPrepared()
    {
        var (node, intrinsic) = LeafNodes.Call(new object(), "like", 2, Arguments(3));

        var prepared = IntrinsicFold.Prepare(node, intrinsic, true, _ => throw new InvalidOperationException());
        IntrinsicFold.Complete(node, intrinsic, prepared);

        Assert.False(prepared);
        Assert.Equal(3, node.Children.Length);
    }

    [Theory]
    [InlineData("datediff", true, 1)]
    [InlineData("datediff_big", true, 1)]
    [InlineData("datediff", false, 0)]
    [InlineData("datepart", true, 0)]
    public void DateDifferenceIsDerivedAgainInNativeModules(string name, bool native, int expected)
    {
        var count = name == "datepart" ? 2 : 3;
        var (node, intrinsic) = LeafNodes.Call(new object(), name, count, Arguments(count));
        var derived = 0;

        var prepared = IntrinsicFold.Prepare(node, intrinsic, native, _ => derived++);

        Assert.False(prepared);
        Assert.Equal(expected, derived);
    }
}

public sealed class BuiltinPlanPreparationTests
{
    private static BoundExpression[] Numbered(int count) =>
        [.. Enumerable.Range(0, count).Select(index => LeafNodes.Constant(new object(), TdsTypeCode.SqlInt, index))];

    private static BuiltinPlanQuery Query(int level = 160, bool keeps = true, int version = 0, uint flags = 0) => new()
    {
        KeepsParameterOrder = keeps,
        OptimizerContext = new BuiltinOptimizerContext { CompatibilityLevel = level, LikeRangeVersion = version, LikeRangeFlags = flags },
    };

    private static void Prepare(BoundExpression node, BoundIntrinsic intrinsic, BuiltinPlanQuery query, bool switched = false, Action<BoundExpression>? identity = null) =>
        BuiltinPlanPreparation.Prepare(node, intrinsic.Entry, query, new SessionContextSwitches(false, false, switched), identity ?? (_ => { }));

    [Theory]
    [InlineData(140, false, true)]
    [InlineData(150, false, false)]
    [InlineData(150, true, true)]
    public void SessionContextForcesASerialPlanBelow150OrWithTheTraceFlag(int level, bool switched, bool serial)
    {
        var (node, intrinsic) = LeafNodes.Call(new object(), "session_context", 1, Numbered(1));
        var query = Query(level);

        Prepare(node, intrinsic, query, switched);

        Assert.Equal(serial, query.OptimizerContext!.NotParallel);
        Assert.Equal(serial ? 11 : 0, query.OptimizerContext.NotParallelReason);
    }

    [Theory]
    [InlineData("object_id", true)]
    [InlineData("abs", false)]
    public void SerialFlaggedBuiltinsForceASerialPlan(string name, bool serial)
    {
        var (node, intrinsic) = LeafNodes.Call(new object(), name, 1, Numbered(1));
        var query = Query();

        Prepare(node, intrinsic, query);

        Assert.Equal(serial, query.OptimizerContext!.NotParallel);
    }

    [Theory]
    [InlineData("checksum", 2, false, true)]
    [InlineData("checksum", 3, false, true)]
    [InlineData("checksum", 3, true, false)]
    [InlineData("abs", 1, false, false)]
    [InlineData("abs", 3, false, true)]
    [InlineData("like", 3, false, false)]
    public void ArgumentsAreReversedUnlessTheQueryKeepsOrder(string name, int count, bool keeps, bool reversed)
    {
        var arguments = Numbered(count);
        var (node, intrinsic) = LeafNodes.Call(new object(), name, name == "like" ? 2 : 1, [.. arguments]);

        Prepare(node, intrinsic, Query(keeps: keeps));

        Assert.Equal(reversed ? arguments.AsEnumerable().Reverse() : arguments, node.Children);
    }

    [Theory]
    [InlineData(200, 0xc0, true, 6)]
    [InlineData(199, 0xc0, true, 3)]
    [InlineData(200, 0x40, true, 3)]
    [InlineData(200, 0x80, true, 3)]
    [InlineData(200, 0xc0, false, 3)]
    public void LikeKeepsItsRangeOnlyWhenSupportedAndPresent(int version, int flags, bool range, int kept)
    {
        var arguments = Numbered(6);
        arguments[0] = new BoundExpression(new IdentifierOperator(new object(), TypeInfoConstruction.Init(TdsTypeCode.VarChar), 0, new VariableValueReference("@v", 1)));
        if (!range)
        {
            arguments[4] = LeafNodes.Constant(new object(), TdsTypeCode.SqlInt, isNull: true);
        }

        var (node, intrinsic) = LeafNodes.Call(new object(), "like", 2, arguments);

        Prepare(node, intrinsic, Query(version: version, flags: (uint)flags));

        Assert.Equal(kept, node.Children.Length);
    }

    [Fact]
    public void JsonBuiltinsMarkTheContext()
    {
        var (node, intrinsic) = LeafNodes.Call(new object(), "json_value", 2, Numbered(2));
        var query = Query();

        Prepare(node, intrinsic, query);

        Assert.True(query.OptimizerContext!.JsonBuiltinSeen);
    }

    [Fact]
    public void IdentityBuiltinsCacheTheirInformation()
    {
        var (node, _) = LeafNodes.Call(new object(), "abs", 1, Numbered(3));
        var cached = 0;

        BuiltinPlanPreparation.Prepare(node, new BuiltinRuleEntry("getidentity", 0x5a, 3, 3, 0, 0), Query(), default, _ => cached++);

        Assert.Equal(1, cached);
    }
}

public sealed class SerialPlanBuiltinTests
{
    [Theory]
    [InlineData("OBJECT_ID", 1, 160, false, true)]
    [InlineData("@@TRANCOUNT", 0, 160, false, true)]
    [InlineData("ENGINEEDITION", 0, 160, false, true)]
    [InlineData("ABS", 1, 160, false, false)]
    [InlineData("SESSION_CONTEXT", 1, 160, false, false)]
    [InlineData("SESSION_CONTEXT", 1, 140, false, true)]
    [InlineData("SESSION_CONTEXT", 1, 160, true, true)]
    [InlineData("NOT_A_BUILTIN", 0, 160, false, false)]
    public void ABuiltinForcesASerialPlanByItsId(string name, int arguments, int level, bool traced, bool serial) =>
        Assert.Equal(serial, BuiltinPlanPreparation.ForcesSerialPlan(name, arguments, level, new SessionContextSwitches(false, traced, false)));
}

public sealed class ScalarShowplanTests
{
    private sealed class Budget(ulong bytes) : IStackBudget
    {
        public ulong AvailableStackBytes => bytes;
    }

    [Fact]
    public void IdentifierShowsItsReferenceAndReportsALowStack()
    {
        var errors = new BindErrors();

        Assert.Equal("column", Assert.Single(ScalarShowplan.Identifier(() => "column", new Budget(0x20000), errors).Elements));
        Assert.Empty(errors.Raised);
        Assert.Empty(ScalarShowplan.Identifier(() => null, new Budget(0x1ffff), errors).Elements);
        Assert.Equal((8630, 17, 34), (errors.Raised[0].Number, errors.Raised[0].Severity, errors.Raised[0].State));
    }

    [Theory]
    [InlineData("abs", 1, 1, 1)]
    [InlineData("like", 2, 3, 2)]
    [InlineData("pwdencrypt", 1, 1, 0)]
    public void IntrinsicShowsItsArguments(string name, int declared, int count, int shown)
    {
        var entry = BuiltinRuleTable.Find(name, declared)!.Value;

        var element = ScalarShowplan.Intrinsic(name, entry, count, index => index);

        Assert.Equal((name, true, shown), (element.FunctionName, element.SingleByteText, element.Elements.Count));
    }
}

public sealed class IdentifierBatchSupportTests
{
    private static IdentifierBatchFacts Facts(byte kind, int level = 160, int mode = 0, uint column = 0, int version = 0, uint flags = 0, byte restriction = 0) =>
        new(kind, level, mode, column, version, flags, restriction);

    [Theory]
    [InlineData(0x01, 0x1f)]
    [InlineData(0x38, 0x1f)]
    [InlineData(0x37, 0)]
    [InlineData(0x24, 0)]
    [InlineData(0x3b, 0)]
    public void InternalReferenceKindsAreRefused(byte kind, int expected) =>
        Assert.Equal(expected, IdentifierBatchSupport.Of(Facts(kind), () => true));

    [Theory]
    [InlineData(120, 0, 0)]
    [InlineData(120, 6, 0x1f)]
    [InlineData(130, 0, 0x1f)]
    public void TableReferenceNeedsCompatibility130OrTheAllowedMode(int level, int mode, int expected) =>
        Assert.Equal(expected, IdentifierBatchSupport.Of(Facts(0x2f, level, mode), () => true));

    [Theory]
    [InlineData(0x23, 0x40000u, 0)]
    [InlineData(0x2e, 0x40000u, 0)]
    [InlineData(0x23, 0u, 0x1f)]
    public void FlaggedColumnMetadataIsRefused(byte kind, uint column, int expected) =>
        Assert.Equal(expected, IdentifierBatchSupport.Of(Facts(kind, column: column), () => true));

    [Theory]
    [InlineData(0x106, 0x20u, 1, 0)]
    [InlineData(0x105, 0x20u, 1, 0x1f)]
    [InlineData(0x106, 0u, 1, 0x1f)]
    [InlineData(0x106, 0x20u, 0, 0x1f)]
    public void RestrictedReferenceNeedsAllConditions(int version, uint flags, byte restriction, int expected) =>
        Assert.Equal(expected, IdentifierBatchSupport.Of(Facts(0x30, version: version, flags: flags, restriction: restriction), () => true));

    [Fact]
    public void TypeThatRefusesScalarExpressionsIsNotSupported() =>
        Assert.Equal(0, IdentifierBatchSupport.Of(Facts(0x01), () => false));
}

public sealed class IdentifierOperatorStateTests
{
    [Fact]
    public void NewIdentifierHasTheSetBitAndCanBeRemapped()
    {
        var replacement = new VariableValueReference("@w", 1);
        var op = new IdentifierOperator(new object(), TypeInfoConstruction.Init(TdsTypeCode.SqlInt), 0, new VariableValueReference("@v", 1));

        op.RemapValue(_ => replacement);

        Assert.Equal((2, 5), (op.IdentifierFlags, op.Coercibility));
        Assert.Same(replacement, op.Value);
    }
}
