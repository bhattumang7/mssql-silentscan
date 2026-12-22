namespace SilentScan.Core.Optimizer.Ir;

public sealed class SequenceNode
{
    public uint Id { get; set; }

    public ushort Flags { get; set; }
}

public sealed class AlgebrizedStatementQuery
{
    public QueryBindState Binding { get; init; } = new();

    public byte OptionFlags { get; set; }

    public int ObjectType { get; set; }

    public object? ExecutionContext { get; set; }

    public uint NextNodeId { get; set; }

    public object? Sources { get; init; }

    public uint? HintRestrictionCount { get; init; }

    public BoundExpression? ReplacementTree { get; init; }
}

public sealed record StatementTraceOptions(bool RequiresPermission, IReadOnlyList<uint>? TraceFlags);

public sealed record AlgebrizationStatementInfo(uint? TargetKind);

public sealed record AlgebrizationContext
{
    public StatementTraceOptions? TraceOptions { get; init; }

    public IReadOnlyList<SequenceNode> FirstSequence { get; init; } = [];

    public IReadOnlyList<SequenceNode> SecondSequence { get; init; } = [];

    public AlgebrizationStatementInfo? StatementInfo { get; init; }

    public byte ExecutionFlags { get; init; }

    public uint DatabaseOptionBits { get; init; }

    public object? SequenceContext { get; init; }
}

public interface IAlgebrizationBindContext
{
    bool MatchesGraph { get; set; }
}

public interface IQueryAlgebrizationEnvironment : IEngineErrorSink
{
    bool ExposesWarehouseFeatures { get; }

    bool HasSessionTraceFlags { get; }

    bool IsSessionTraceOn(uint flag);

    void CheckTracePermission(string command, int mode);

    void SetSessionTrace(uint flag);

    void ClearSessionTrace(uint flag);

    void ExpandQueryTree(AlgebrizedStatementQuery query, BoundExpression expr);

    IAlgebrizationBindContext CreateBindContext(AlgebrizedStatementQuery query, object? sequenceContext);

    bool ContainsGraphMatch(BoundExpression expr, IAlgebrizationBindContext context);

    BoundExpression BindTree(BoundExpression expr, IAlgebrizationBindContext context);

    bool WarehouseSkipsAutoParameterization { get; }

    bool IsWarehouseFrontend { get; }

    bool RecompilesMorphedQueries { get; }

    void AddQueryHint(object target, uint hint);

    bool IsNativelyCompiled(AlgebrizedStatementQuery query);

    void CheckNativeTree(BoundExpression expr, AlgebrizedStatementQuery query);

    void CheckInliningThresholds(AlgebrizedStatementQuery query, BoundExpression expr);

    bool ReadsSecurityPolicy(AlgebrizedStatementQuery query);

    void ApplyDataMasking(AlgebrizedStatementQuery query, BoundExpression expr, IAlgebrizationBindContext context, bool securityPolicy, string level);

    bool EncryptionDeductionEnabled { get; }

    void DeduceEncryptionTypes(BoundExpression expr, object sources);

    void LoadRemoteStatistics(AlgebrizedStatementQuery query);

    void DismissError(int errorNumber);

    bool StatementIsInCreate { get; }
}

public static class QueryAlgebrization
{
    public const int RenumberingObjectType = 0x4649;

    public const int StackOverflowError = 8631;

    public const string TraceOnCommand = "TRACEON";

    public const string RuleOffCommand = "RULEOFF";

    public const string MaskingLevel = "Normal";

    private const int ViewAnchorError = 274;

    private const int UpdateDerivedColumnMajor = 44;

    private const int UpdateDerivedColumnMinor = 6;

    private const int PermissionMode = 7;

    private const uint RecompileHint = 0x10;

    private const uint ExemptTargetKind = 0x9d;

    private const byte NoAutoParameterizationOption = 0x20;

    private const byte NoMaskingOption = 0x10;

    private const byte InliningThresholdFlag = 0x02;

    private const uint NoMaskingDatabaseBit = 0x800000;

    private const ushort SequenceFlagCleared = 0x0001;

    public static bool Run(
        AlgebrizedStatementQuery query,
        BoundExpression expr,
        AlgebrizationContext context,
        int objectType,
        Action<BoundExpression>? replacement,
        IQueryAlgebrizationEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(environment);
        var applied = ApplyTraceFlags(context.TraceOptions, environment);
        try
        {
            query.ExecutionContext = context;
            query.ObjectType = objectType;
            if (objectType == RenumberingObjectType)
            {
                foreach (var node in context.FirstSequence)
                {
                    node.Id = query.NextNodeId;
                    query.NextNodeId++;
                }
            }

            var result = true;
            try
            {
                BindAndCheck(query, expr, context, replacement, environment);
            }
            catch (EngineErrorException caught) when (Dismisses(caught.Number, environment))
            {
                environment.DismissError(caught.Number);
                result = caught.Number != ViewAnchorError;
            }

            query.ExecutionContext = null;
            return result;
        }
        finally
        {
            foreach (var flag in applied)
            {
                environment.ClearSessionTrace(flag);
            }
        }
    }

    public static bool IsDeferrable(int major, int minor) => (major, minor) is (2, 8) or (41, 21) or (48, 60) or (48, 61) or (3, 42) or (53, 13);

    private static bool Dismisses(int number, IQueryAlgebrizationEnvironment environment)
    {
        var major = number / 100;
        var minor = number % 100;
        return number == ViewAnchorError
            || IsDeferrable(major, minor)
            || (major == UpdateDerivedColumnMajor && minor == UpdateDerivedColumnMinor && environment.StatementIsInCreate);
    }

    private static void BindAndCheck(
        AlgebrizedStatementQuery query,
        BoundExpression expr,
        AlgebrizationContext context,
        Action<BoundExpression>? replacement,
        IQueryAlgebrizationEnvironment environment)
    {
        var overflowed = false;
        try
        {
            environment.ExpandQueryTree(query, expr);
        }
        catch (EngineErrorException caught) when (caught.Number == ExpressionCopier.StackExhaustedError)
        {
            environment.DismissError(caught.Number);
            overflowed = true;
        }

        if (overflowed)
        {
            RaiseStackOverflow(environment);
        }

        var bindContext = environment.CreateBindContext(query, context.SequenceContext);
        if (!bindContext.MatchesGraph && environment.ContainsGraphMatch(expr, bindContext))
        {
            bindContext.MatchesGraph = true;
        }

        var current = expr;
        overflowed = false;
        try
        {
            if (context.StatementInfo is not null)
            {
                ClearSequenceFlags(context.FirstSequence);
                ClearSequenceFlags(context.SecondSequence);
            }

            current = environment.BindTree(current, bindContext);
            AddWarehouseHints(query, current, context.StatementInfo, environment);
            if (replacement is not null && query.ReplacementTree is { } tree)
            {
                replacement(tree);
                current = tree;
            }
        }
        catch (EngineErrorException caught) when (caught.Number == ExpressionCopier.StackExhaustedError)
        {
            environment.DismissError(caught.Number);
            overflowed = true;
        }

        if (overflowed)
        {
            RaiseStackOverflow(environment);
        }

        bindContext.MatchesGraph = false;
        RunPostBindSteps(query, current, context, bindContext, environment);
    }

    private static List<uint> ApplyTraceFlags(StatementTraceOptions? options, IQueryAlgebrizationEnvironment environment)
    {
        var added = new List<uint>();
        if (options is null)
        {
            return added;
        }

        if (options.RequiresPermission && !environment.ExposesWarehouseFeatures)
        {
            environment.CheckTracePermission(options.TraceFlags is not null ? TraceOnCommand : RuleOffCommand, PermissionMode);
        }

        foreach (var flag in options.TraceFlags ?? [])
        {
            if (environment.HasSessionTraceFlags && environment.IsSessionTraceOn(flag))
            {
                continue;
            }

            added.Add(flag);
        }

        foreach (var flag in added)
        {
            environment.SetSessionTrace(flag);
        }

        return added;
    }

    private static void ClearSequenceFlags(IReadOnlyList<SequenceNode> nodes)
    {
        foreach (var node in nodes)
        {
            node.Flags = (ushort)(node.Flags & ~SequenceFlagCleared);
        }
    }

    private static void AddWarehouseHints(AlgebrizedStatementQuery query, BoundExpression bound, AlgebrizationStatementInfo? statement, IQueryAlgebrizationEnvironment environment)
    {
        if (!environment.WarehouseSkipsAutoParameterization
            || (query.OptionFlags & NoAutoParameterizationOption) == 0
            || query.HintRestrictionCount is null or 0
            || statement is { TargetKind: ExemptTargetKind })
        {
            return;
        }

        environment.AddQueryHint(query, RecompileHint);
        if (environment.IsWarehouseFrontend && environment.RecompilesMorphedQueries)
        {
            environment.AddQueryHint(bound.Operator, RecompileHint);
        }
    }

    private static void RunPostBindSteps(
        AlgebrizedStatementQuery query,
        BoundExpression expr,
        AlgebrizationContext context,
        IAlgebrizationBindContext bindContext,
        IQueryAlgebrizationEnvironment environment)
    {
        if (!query.Binding.HasErrors && environment.IsNativelyCompiled(query))
        {
            environment.CheckNativeTree(expr, query);
        }

        if (!query.Binding.HasErrors && (context.ExecutionFlags & InliningThresholdFlag) != 0)
        {
            environment.CheckInliningThresholds(query, expr);
        }

        if ((context.DatabaseOptionBits & NoMaskingDatabaseBit) == 0 && (query.OptionFlags & NoMaskingOption) == 0)
        {
            var policy = environment.ReadsSecurityPolicy(query);
            environment.ApplyDataMasking(query, expr, bindContext, policy, MaskingLevel);
        }

        var sources = query.Sources;
        if (!query.Binding.HasErrors && environment.EncryptionDeductionEnabled && sources is not null)
        {
            environment.DeduceEncryptionTypes(expr, sources);
        }

        environment.LoadRemoteStatistics(query);
    }

    private static void RaiseStackOverflow(IQueryAlgebrizationEnvironment environment) =>
        environment.Report(new EngineError(StackOverflowError));
}
