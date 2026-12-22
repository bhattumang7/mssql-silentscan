using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class QueryAlgebrizationTests
{
    private sealed class BindContext : IAlgebrizationBindContext
    {
        public bool MatchesGraph { get; set; }
    }

    private sealed class Environment : IQueryAlgebrizationEnvironment
    {
        public List<string> Calls { get; } = [];

        public List<int> Raised { get; } = [];

        public BindContext Context { get; } = new();

        public bool ExposesWarehouseFeatures { get; init; }

        public bool HasSessionTraceFlags { get; init; } = true;

        public uint SessionFlag { get; init; }

        public int ExpandError { get; init; }

        public int BindError { get; init; }

        public int LoadError { get; init; }

        public bool StatementIsInCreate { get; init; }

        public List<int> Dismissed { get; } = [];

        public bool Graph { get; init; }

        public bool WarehouseSkipsAutoParameterization { get; init; }

        public bool IsWarehouseFrontend { get; init; }

        public bool RecompilesMorphedQueries { get; init; }

        public bool Native { get; init; }

        public bool EncryptionDeductionEnabled { get; init; }

        public bool IsSessionTraceOn(uint flag) => flag == SessionFlag;

        public void CheckTracePermission(string command, int mode) => Calls.Add($"permission {command} {mode}");

        public void SetSessionTrace(uint flag) => Calls.Add($"set {flag}");

        public void ClearSessionTrace(uint flag) => Calls.Add($"clear {flag}");

        public void ExpandQueryTree(AlgebrizedStatementQuery query, BoundExpression expr) => Throw(ExpandError);

        public IAlgebrizationBindContext CreateBindContext(AlgebrizedStatementQuery query, object? sequenceContext) => Context;

        public bool ContainsGraphMatch(BoundExpression expr, IAlgebrizationBindContext context) => Graph;

        public BoundExpression BindTree(BoundExpression expr, IAlgebrizationBindContext context)
        {
            Calls.Add($"bind {context.MatchesGraph}");
            Throw(BindError);
            return new BoundExpression(expr.Operator);
        }

        public void DismissError(int errorNumber) => Dismissed.Add(errorNumber);

        private static void Throw(int number)
        {
            if (number != 0)
            {
                throw new EngineErrorException(number);
            }
        }

        public void AddQueryHint(object target, uint hint) => Calls.Add($"hint {hint}");

        public bool IsNativelyCompiled(AlgebrizedStatementQuery query) => Native;

        public void CheckNativeTree(BoundExpression expr, AlgebrizedStatementQuery query) => Calls.Add("native");

        public void CheckInliningThresholds(AlgebrizedStatementQuery query, BoundExpression expr) => Calls.Add("inlining");

        public bool ReadsSecurityPolicy(AlgebrizedStatementQuery query) => true;

        public void ApplyDataMasking(AlgebrizedStatementQuery query, BoundExpression expr, IAlgebrizationBindContext context, bool securityPolicy, string level) => Calls.Add($"mask {level}");

        public void DeduceEncryptionTypes(BoundExpression expr, object sources) => Calls.Add("encryption");

        public void LoadRemoteStatistics(AlgebrizedStatementQuery query)
        {
            Calls.Add("statistics");
            Throw(LoadError);
        }

        public void Report(EngineError raised) => Raised.Add(raised.Number);
    }

    private static BoundExpression Node() => new(new FakeOperator(1));

    private static List<string> Run(Environment environment, AlgebrizedStatementQuery? query = null, AlgebrizationContext? context = null, int objectType = 0, Action<BoundExpression>? replacement = null)
    {
        Assert.True(QueryAlgebrization.Run(query ?? new AlgebrizedStatementQuery(), Node(), context ?? new AlgebrizationContext(), objectType, replacement, environment));
        return environment.Calls;
    }

    [Fact]
    public void APlainQueryBindsMasksAndLoadsStatistics() =>
        Assert.Equal(["bind False", "mask Normal", "statistics"], Run(new Environment()));

    [Fact]
    public void RequestedTraceFlagsAreSetAroundTheBind()
    {
        var context = new AlgebrizationContext { TraceOptions = new StatementTraceOptions(true, [1u, 2u]) };
        var calls = Run(new Environment { SessionFlag = 2 }, context: context);
        Assert.Equal(["permission TRACEON 7", "set 1", "bind False", "mask Normal", "statistics", "clear 1"], calls);
    }

    [Fact]
    public void ThePermissionCheckDependsOnTheOptionAndThePlatform()
    {
        var none = new AlgebrizationContext { TraceOptions = new StatementTraceOptions(true, null) };
        Assert.Equal("permission RULEOFF 7", Run(new Environment(), context: none)[0]);
        Assert.Equal("bind False", Run(new Environment { ExposesWarehouseFeatures = true }, context: none)[0]);
        var unprotected = new AlgebrizationContext { TraceOptions = new StatementTraceOptions(false, [2u]) };
        Assert.Equal("set 2", Run(new Environment { HasSessionTraceFlags = false, SessionFlag = 2 }, context: unprotected)[0]);
    }

    [Theory]
    [InlineData(440, 0)]
    [InlineData(0, 440)]
    public void AStackOverflowRaises(int expandError, int bindError)
    {
        var environment = new Environment { ExpandError = expandError, BindError = bindError };
        Run(environment);
        Assert.Equal(8631, Assert.Single(environment.Raised));
        Assert.Equal([440], environment.Dismissed);
    }

    [Theory]
    [InlineData(274, false, false)]
    [InlineData(208, true, false)]
    [InlineData(4121, true, false)]
    [InlineData(4860, true, false)]
    [InlineData(4861, true, false)]
    [InlineData(342, true, false)]
    [InlineData(5313, true, false)]
    [InlineData(4406, true, true)]
    public void SomeErrorsAreDismissed(int number, bool result, bool inCreate)
    {
        var environment = new Environment { BindError = number, StatementIsInCreate = inCreate };
        var query = new AlgebrizedStatementQuery();
        var context = new AlgebrizationContext { TraceOptions = new StatementTraceOptions(false, [1u]) };
        Assert.Equal(result, QueryAlgebrization.Run(query, Node(), context, 0, null, environment));
        Assert.Equal([number], environment.Dismissed);
        Assert.Equal(["set 1", "bind False", "clear 1"], environment.Calls);
        Assert.Null(query.ExecutionContext);
    }

    [Theory]
    [InlineData(4406)]
    [InlineData(207)]
    [InlineData(4862)]
    [InlineData(102)]
    public void OtherErrorsPropagateAndStillClearTheTraceFlags(int number)
    {
        var environment = new Environment { LoadError = number };
        var context = new AlgebrizationContext { TraceOptions = new StatementTraceOptions(false, [1u]) };
        Assert.Equal(number, Assert.Throws<EngineErrorException>(() => Run(environment, context: context)).Number);
        Assert.Equal("clear 1", environment.Calls[^1]);
        Assert.Empty(environment.Dismissed);
    }

    [Theory]
    [InlineData(0x4649, 5u, 7u)]
    [InlineData(0x4648, 0u, 5u)]
    public void OneObjectTypeRenumbersTheFirstSequence(int objectType, uint id, uint next)
    {
        var nodes = new[] { new SequenceNode(), new SequenceNode() };
        var query = new AlgebrizedStatementQuery { NextNodeId = 5 };
        Run(new Environment(), query, new AlgebrizationContext { FirstSequence = nodes }, objectType);
        Assert.Equal((id, next), (nodes[0].Id, query.NextNodeId));
        Assert.Null(query.ExecutionContext);
    }

    [Theory]
    [InlineData(true, 0xfffe)]
    [InlineData(false, 0xffff)]
    public void StatementInfoClearsTheFirstSequenceBit(bool hasInfo, int flags)
    {
        var first = new SequenceNode { Flags = 0xffff };
        var second = new SequenceNode { Flags = 0xffff };
        Run(new Environment(), context: new AlgebrizationContext { FirstSequence = [first], SecondSequence = [second], StatementInfo = hasInfo ? new AlgebrizationStatementInfo(null) : null });
        Assert.Equal((flags, flags), ((int)first.Flags, (int)second.Flags));
    }

    [Fact]
    public void AGraphMatchIsMarkedForTheBindAndClearedAfterwards()
    {
        var environment = new Environment { Graph = true };
        Assert.Contains("bind True", Run(environment));
        Assert.False(environment.Context.MatchesGraph);
    }

    [Theory]
    [InlineData(true, 0x20, 1u, null, true)]
    [InlineData(false, 0x20, 1u, null, false)]
    [InlineData(true, 0, 1u, null, false)]
    [InlineData(true, 0x20, 0u, null, false)]
    [InlineData(true, 0x20, null, null, false)]
    [InlineData(true, 0x20, 1u, 0x9du, false)]
    [InlineData(true, 0x20, 1u, 1u, true)]
    public void WarehouseHintConditions(bool skips, byte options, uint? count, uint? kind, bool hinted)
    {
        var query = new AlgebrizedStatementQuery { OptionFlags = options, HintRestrictionCount = count };
        var environment = new Environment { WarehouseSkipsAutoParameterization = skips };
        var calls = Run(environment, query, new AlgebrizationContext { StatementInfo = new AlgebrizationStatementInfo(kind) });
        Assert.Equal(hinted ? 1 : 0, calls.Count(c => c == "hint 16"));
    }

    [Theory]
    [InlineData(true, true, 2)]
    [InlineData(false, true, 1)]
    [InlineData(true, false, 1)]
    public void TheMorphedQueryHintNeedsBothSwitches(bool frontend, bool recompiles, int hints)
    {
        var query = new AlgebrizedStatementQuery { OptionFlags = 0x20, HintRestrictionCount = 1 };
        var environment = new Environment { WarehouseSkipsAutoParameterization = true, IsWarehouseFrontend = frontend, RecompilesMorphedQueries = recompiles };
        Assert.Equal(hints, Run(environment, query).Count(c => c == "hint 16"));
    }

    [Fact]
    public void AReplacementTreeIsHandedBackWhenAsked()
    {
        var tree = Node();
        BoundExpression? received = null;
        Run(new Environment(), new AlgebrizedStatementQuery { ReplacementTree = tree }, replacement: e => received = e);
        Assert.Same(tree, received);
    }

    [Fact]
    public void PostBindChecksRunWhenTheirConditionsHold()
    {
        var environment = new Environment { Native = true, EncryptionDeductionEnabled = true };
        var calls = Run(environment, new AlgebrizedStatementQuery { Sources = new object() }, new AlgebrizationContext { ExecutionFlags = 2 });
        Assert.Equal(["bind False", "native", "inlining", "mask Normal", "encryption", "statistics"], calls);
    }

    [Fact]
    public void ErrorsSkipTheCheckedSteps()
    {
        var query = new AlgebrizedStatementQuery
        {
            Sources = new object(),
            Binding = new QueryBindState { StatementErrors = new StatementErrorState { Failed = true } },
        };
        var environment = new Environment { Native = true, EncryptionDeductionEnabled = true };
        Assert.Equal(["bind False", "mask Normal", "statistics"], Run(environment, query, new AlgebrizationContext { ExecutionFlags = 2 }));
    }

    [Theory]
    [InlineData(0x800000u, 0)]
    [InlineData(0u, 0x10)]
    public void EitherBitTurnsMaskingOff(uint database, byte options)
    {
        var calls = Run(new Environment(), new AlgebrizedStatementQuery { OptionFlags = options }, new AlgebrizationContext { DatabaseOptionBits = database });
        Assert.DoesNotContain("mask Normal", calls);
    }
}
