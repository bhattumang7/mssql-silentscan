namespace SilentScan.Core.Optimizer.Ir;

public static class TableReferenceCalleeChecks
{
    public const int MemoryOptimizedHint = 10794;

    public const int ParameterlessCall = 216;

    public const int TooFewArguments = 313;

    public const int TooManyArguments = 8144;

    public const int ArgumentTargetNotAllowed = 4421;

    private const ulong AcceptedMemoryOptimizedHints = 0x476001c2;

    private const ulong ReadUncommittedHint = 0x100000;

    private const int StripOnlyMode = 2;

    public static bool CheckMemoryOptimizedHints(TableHintState? hints, int mode, bool isStatisticsQuery, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        var parsed = hints?.ParsedFlags ?? 0;
        var accepted = AcceptedMemoryOptimizedHints + (isStatisticsQuery ? ReadUncommittedHint : 0);
        if (mode == StripOnlyMode && hints is not null)
        {
            hints.EffectiveFlags &= accepted;
            hints.ParsedFlags &= accepted;
            return true;
        }

        if ((parsed & ~accepted) == 0)
        {
            return true;
        }

        for (var bit = 1UL; bit != 0; bit <<= 1)
        {
            if ((parsed & bit) != 0 && (bit & accepted) == 0)
            {
                errors.Report(new EngineError(MemoryOptimizedHint, 16, 82));
            }
        }

        return false;
    }

    public static bool CheckStreamingArguments(int? argumentCount, int declaredCount, bool hasTargetClause, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (argumentCount is null)
        {
            errors.Report(new EngineError(ParameterlessCall, 16, 2));
            errors.Report(new EngineError(ParameterlessCall, 25, 1));
        }

        var supplied = argumentCount ?? 0;
        if (supplied < declaredCount)
        {
            errors.Report(new EngineError(TooFewArguments, 16, 3));
            errors.Report(new EngineError(TooFewArguments, 25, 3));
            return false;
        }

        if (supplied > declaredCount)
        {
            errors.Report(new EngineError(TooManyArguments, 16, 3));
            errors.Report(new EngineError(TooManyArguments, 25, 3));
            return false;
        }

        if (hasTargetClause)
        {
            errors.Report(new EngineError(ArgumentTargetNotAllowed, 16, 1));
            errors.Report(new EngineError(ArgumentTargetNotAllowed, 25, 1));
        }

        return true;
    }
}
