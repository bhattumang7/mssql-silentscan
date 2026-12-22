namespace SilentScan.Core.Optimizer.Ir;

public sealed record ModuleDeductionSituation
{
    public bool DeductionSwitchOn { get; init; }

    public bool DeductionTurnedOffByTrace { get; init; }

    public bool IsSystemObject { get; init; }

    public int Depth { get; init; }

    public byte? ModuleAttributes { get; init; }

    public bool AlreadyOnCallStack { get; init; }

    public IReadOnlyList<bool> CountedFrames { get; init; } = [];

    public bool DeepNestingAllowedForServer { get; init; }

    public bool HasWorker { get; init; }

    public bool HasSessionTraceFlags { get; init; }

    public bool DeepNestingAllowedForSession { get; init; }

    public int ModuleTypeCode { get; init; }

    public bool ModuleTypeOption { get; init; }
}

public sealed record SideCompilation<TKeys>(int State, bool HasHeader, IReadOnlyDictionary<string, ParameterEncryption>? Map, TKeys? Keys)
    where TKeys : class;

public sealed record ModuleDeductionResult<TKeys>(bool Succeeded, Dictionary<string, ParameterEncryption>? Map, TKeys? Keys)
    where TKeys : class;

public static class ModuleEncryptionDeduction
{
    public const int RecursiveModule = 208;

    public const int ClrScalarFunction = 0x5346;

    public const int ClrTableFunction = 0x5446;

    public const int ClrAggregate = 0x4641;

    public const int ClrProcedure = 0x4350;

    public const int ExtendedProcedure = 0x2058;

    public const int SqlProcedure = 0x2050;

    private const byte SkippedModuleAttribute = 0x80;

    private const int DeepestDepth = 1;

    private const int FrameLimit = 4;

    private const int AbortedState = 8;

    public static bool IsEnabled(bool switchOn, bool turnedOffByTrace) => switchOn && !turnedOffByTrace;

    public static ModuleDeductionResult<TKeys> Deduce<TKeys>(
        ModuleDeductionSituation situation,
        Func<bool, bool, SideCompilation<TKeys>> compile,
        Func<TKeys?, TKeys> copyKeys,
        Action<int> raise)
        where TKeys : class
    {
        ArgumentNullException.ThrowIfNull(situation);
        ArgumentNullException.ThrowIfNull(compile);
        ArgumentNullException.ThrowIfNull(copyKeys);
        ArgumentNullException.ThrowIfNull(raise);
        var nothing = new ModuleDeductionResult<TKeys>(true, null, null);
        if (!IsEnabled(situation.DeductionSwitchOn, situation.DeductionTurnedOffByTrace)
            || situation.IsSystemObject
            || situation.Depth > DeepestDepth
            || (situation.ModuleAttributes is { } attributes && (attributes & SkippedModuleAttribute) != 0))
        {
            return nothing;
        }

        if (situation.AlreadyOnCallStack)
        {
            raise(RecursiveModule);
            return new ModuleDeductionResult<TKeys>(false, null, null);
        }

        if (situation.CountedFrames.Count(counted => counted) + 1 >= FrameLimit
            && !situation.DeepNestingAllowedForServer
            && !(situation.HasWorker && situation.HasSessionTraceFlags && situation.DeepNestingAllowedForSession))
        {
            return nothing;
        }

        if (situation.ModuleTypeCode is ClrScalarFunction or ClrTableFunction or ClrAggregate or ClrProcedure or ExtendedProcedure)
        {
            return nothing;
        }

        var compiled = compile(situation.ModuleTypeCode == SqlProcedure, situation.ModuleTypeOption);
        if (compiled.State == AbortedState || !compiled.HasHeader || compiled.Map is null)
        {
            return nothing;
        }

        return new ModuleDeductionResult<TKeys>(true, new Dictionary<string, ParameterEncryption>(compiled.Map), copyKeys(compiled.Keys));
    }
}
