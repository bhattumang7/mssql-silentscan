using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class EncryptionMapAndAnalysisTests
{
    private static readonly EncryptionMetadata Column = new(7, 1, 1, 1, 2, 1, 0, 1);

    [Theory]
    [InlineData(DeclarationTraits.Parameter, true)]
    [InlineData(DeclarationTraits.ReturnValue, true)]
    [InlineData(DeclarationTraits.None, false)]
    public void TheMapHoldsDeducedVariables(DeclarationTraits traits, bool parameter)
    {
        var map = ParameterEncryptionMapBuilder.Build(
            null,
            [new DeducedVariable("@a", 0x0c, 3, traits, Column), new DeducedVariable("@b", 0x01, 4, traits, Column)],
            StringComparer.Ordinal);
        Assert.Equal(new ParameterEncryption("@a", 3, Column, parameter, false), Assert.Single(map).Value);
    }

    [Fact]
    public void AFlaggedDescriptorIsMarked()
    {
        var map = ParameterEncryptionMapBuilder.Build([], [new DeducedVariable("@a", 0x0c, 0, DeclarationTraits.None, EncryptionMetadata.Randomized)], StringComparer.Ordinal);
        Assert.True(map["@a"].Defaulted);
    }

    [Theory]
    [InlineData(DeclarationTraits.Parameter, true)]
    [InlineData(DeclarationTraits.ReturnValue, false)]
    public void ADeclaredVariableThatWasNotDeducedGetsTheDefault(DeclarationTraits traits, bool parameter)
    {
        var declared = new DeclaredVariable { Name = "@a", Traits = traits, Ordinal = 2 };
        var map = ParameterEncryptionMapBuilder.Build([declared], [], StringComparer.Ordinal);
        Assert.Equal(new ParameterEncryption("@a", 2, EncryptionMetadata.Randomized, parameter, true), map["@a"]);
    }

    private sealed class Signature : IStoredModuleSignature
    {
        public TypeInfo? Parameter { get; init; }

        public bool HasReturnType { get; init; }

        public TypeInfo? Return { get; init; }

        public List<int> Ordinals { get; } = [];

        public bool TryGetParameterType(int ordinal, out TypeInfo type)
        {
            Ordinals.Add(ordinal);
            type = Parameter ?? default;
            return Parameter is not null;
        }

        public bool TryGetReturnType(out TypeInfo type)
        {
            type = Return ?? default;
            return Return is not null;
        }
    }

    private sealed class Analysis : EncryptionAnalysisState<string>
    {
        public bool Trusted { get; init; }

        public bool Shared { get; init; }

        public bool Statements { get; init; } = true;

        public bool Stored { get; init; }

        public bool Deducing { get; init; }

        public TypeInfo Compiled { get; init; }

        public TypeInfo? Returned { get; init; }

        public Signature? Module { get; init; }

        public List<int> Errors { get; } = [];

        public int Marked { get; private set; }

        protected override bool TrustedHostConfigured => Trusted;

        protected override bool PlanUsesSharedMemory => Shared;

        protected override bool PlanHasStatements => Statements;

        protected override bool ExecutesStoredProcedure => Stored;

        protected override bool InModuleDeduction => Deducing;

        protected override IReadOnlyList<CompiledParameter> Parameters => [new CompiledParameter("@a", 0, Compiled)];

        protected override TypeInfo? ReturnType => Returned;

        protected override void MarkVariablesKnown() => Marked++;

        protected override Dictionary<string, ParameterEncryption> DeduceMap() => new() { ["@a"] = new ParameterEncryption("@a", 0, Column, true, false) };

        protected override string DeduceKeys() => "keys";

        protected override string CopyKeys(string? keys) => keys + " copy";

        protected override IStoredModuleSignature? StoredSignature() => Module;

        protected override void Raise(int errorNumber) => Errors.Add(errorNumber);
    }

    [Theory]
    [InlineData(true, 3, false, true, "keys")]
    [InlineData(true, 3, true, true, null)]
    [InlineData(true, 3, false, false, null)]
    [InlineData(false, 3, false, true, null)]
    public void AFinishedStateOnlyCollectsKeysOnATrustedHost(bool trusted, int state, bool shared, bool statements, string? keys)
    {
        var analysis = new Analysis { Trusted = trusted, State = state, Shared = shared, Statements = statements };
        Assert.False(analysis.Advance());
        Assert.Equal(keys, analysis.PlanKeys);
        Assert.Equal(3, analysis.State);
        Assert.Null(analysis.PlanMap);
    }

    [Fact]
    public void TheMapPassKeepsItsStateAndAsksForARecompile()
    {
        var analysis = new Analysis { State = 1, Trusted = true };
        Assert.True(analysis.Advance());
        Assert.Equal(1, analysis.State);
        Assert.Single(analysis.Map!);
        Assert.Equal("keys", analysis.Keys);
        Assert.Null(analysis.PlanMap);
    }

    [Fact]
    public void TheRecompilePassCopiesIntoThePlan()
    {
        var analysis = new Analysis { State = 2, Keys = "k", Map = new Dictionary<string, ParameterEncryption> { ["@a"] = default } };
        Assert.False(analysis.Advance());
        Assert.Single(analysis.PlanMap!);
        Assert.Equal("k copy", analysis.PlanKeys);
        Assert.Equal(3, analysis.State);
    }

    private static TypeInfo Type(bool encrypted, byte word = 1, byte xvt = TdsTypeCode.VarBinary) =>
        new(xvt, (byte)(encrypted ? 0x10 : 0), 0, 0, 0, 0) { EncryptionWord18 = word, UnencryptedXvt = TdsTypeCode.SqlInt };

    [Theory]
    [InlineData(false, false, 1, false)]
    [InlineData(true, true, 1, false)]
    [InlineData(true, true, 2, true)]
    [InlineData(true, false, 1, true)]
    [InlineData(false, true, 1, true)]
    public void StoredParameterEncryptionMustMatch(bool compiled, bool stored, byte word, bool raised)
    {
        var module = new Signature { Parameter = Type(stored, word) };
        var analysis = new Analysis { Stored = true, Compiled = Type(compiled), Module = module };
        Assert.False(analysis.Advance());
        Assert.Equal(raised ? [33515] : [], analysis.Errors);
        Assert.Equal([1], module.Ordinals);
        Assert.Equal(1, analysis.Marked);
        Assert.Equal(3, analysis.State);
    }

    [Theory]
    [InlineData(false, false, true, false)]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, false, false)]
    public void TheComparisonNeedsAStoredProcedureOutsideModuleDeduction(bool stored, bool deducing, bool hasModule, bool raised)
    {
        var analysis = new Analysis { Stored = stored, Deducing = deducing, Module = hasModule ? new Signature() : null };
        analysis.Advance();
        Assert.Equal(raised, analysis.Errors.Count > 0);
    }

    [Fact]
    public void AMissingStoredParameterRaises()
    {
        var analysis = new Analysis { Stored = true, Module = new Signature() };
        analysis.Advance();
        Assert.Equal([33515], analysis.Errors);
    }

    [Theory]
    [InlineData(false, null, 0)]
    [InlineData(true, null, 1)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 1)]
    public void TheReturnTypeIsComparedWhenStored(bool hasStored, bool? storedEncrypted, int errors)
    {
        var module = new Signature { Parameter = Type(false), HasReturnType = hasStored, Return = storedEncrypted is { } e ? Type(e) : null };
        var analysis = new Analysis { Stored = true, Compiled = Type(false), Returned = Type(false), Module = module };
        analysis.Advance();
        Assert.Equal(errors, analysis.Errors.Count);
    }

    private static ModuleDeductionSituation Situation => new() { DeductionSwitchOn = true, ModuleTypeCode = 0x2050 };

    private static ModuleDeductionResult<string> Deduce(ModuleDeductionSituation situation, List<int> errors, List<bool> compiles, SideCompilation<string>? result = null) =>
        ModuleEncryptionDeduction.Deduce(
            situation,
            (procedure, _) =>
            {
                compiles.Add(procedure);
                return result ?? new SideCompilation<string>(0, true, new Dictionary<string, ParameterEncryption>(), "k");
            },
            keys => keys + " copy",
            errors.Add);

    [Fact]
    public void ACompiledModuleReturnsCopies()
    {
        var compiles = new List<bool>();
        var result = Deduce(Situation, [], compiles);
        Assert.True(result.Succeeded);
        Assert.NotNull(result.Map);
        Assert.Equal("k copy", result.Keys);
        Assert.Equal([true], compiles);
    }

    public static TheoryData<ModuleDeductionSituation, bool> Situations => new()
    {
        { Situation with { DeductionSwitchOn = false }, false },
        { Situation with { DeductionTurnedOffByTrace = true }, false },
        { Situation with { IsSystemObject = true }, false },
        { Situation with { Depth = 1 }, true },
        { Situation with { Depth = 2 }, false },
        { Situation with { ModuleAttributes = 0x7f }, true },
        { Situation with { ModuleAttributes = 0x80 }, false },
        { Situation with { CountedFrames = [true, true, false] }, true },
        { Situation with { CountedFrames = [true, true, true] }, false },
        { Situation with { CountedFrames = [true, true, true], DeepNestingAllowedForServer = true }, true },
        { Situation with { CountedFrames = [true, true, true], HasWorker = true, HasSessionTraceFlags = true, DeepNestingAllowedForSession = true }, true },
        { Situation with { CountedFrames = [true, true, true], HasSessionTraceFlags = true, DeepNestingAllowedForSession = true }, false },
        { Situation with { CountedFrames = [true, true, true], HasWorker = true, DeepNestingAllowedForSession = true }, false },
        { Situation with { CountedFrames = [true, true, true], HasWorker = true, HasSessionTraceFlags = true }, false },
        { Situation with { ModuleTypeCode = 0x5346 }, false },
        { Situation with { ModuleTypeCode = 0x5446 }, false },
        { Situation with { ModuleTypeCode = 0x4641 }, false },
        { Situation with { ModuleTypeCode = 0x4350 }, false },
        { Situation with { ModuleTypeCode = 0x2058 }, false },
        { Situation with { ModuleTypeCode = 0x4e46 }, true },
    };

    [Theory]
    [MemberData(nameof(Situations))]
    public void ModulesAreSkippedWithoutCompiling(ModuleDeductionSituation situation, bool compiled)
    {
        var compiles = new List<bool>();
        Assert.True(Deduce(situation, [], compiles).Succeeded);
        Assert.Equal(compiled, compiles.Count == 1);
    }

    [Fact]
    public void ARecursiveModuleRaises()
    {
        var errors = new List<int>();
        Assert.False(Deduce(Situation with { AlreadyOnCallStack = true }, errors, []).Succeeded);
        Assert.Equal([208], errors);
    }

    [Theory]
    [InlineData(8, true, true)]
    [InlineData(0, false, true)]
    [InlineData(0, true, false)]
    public void AnUnusableCompilationGivesNoMaps(int state, bool header, bool hasMap)
    {
        var compiled = new SideCompilation<string>(state, header, hasMap ? new Dictionary<string, ParameterEncryption>() : null, "k");
        var result = Deduce(Situation, [], [], compiled);
        Assert.True(result.Succeeded);
        Assert.Null(result.Map);
        Assert.Null(result.Keys);
    }
}
