namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct StreamingArgumentResult(bool Transformed, IReadOnlyList<TableBindError> Errors);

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

    public static bool CheckMemoryOptimizedHints(TableHintState? hints, int mode, bool isStatisticsQuery, ICollection<TableBindError> errors)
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
                errors.Add(new TableBindError(MemoryOptimizedHint, 16, 82));
            }
        }

        return false;
    }

    public static StreamingArgumentResult CheckStreamingArguments(int? argumentCount, int declaredCount, bool hasTargetClause)
    {
        var errors = new List<TableBindError>();
        if (argumentCount is null)
        {
            errors.Add(new TableBindError(ParameterlessCall, 16, 2));
            errors.Add(new TableBindError(ParameterlessCall, 25, 1));
        }

        var supplied = argumentCount ?? 0;
        if (supplied < declaredCount)
        {
            errors.Add(new TableBindError(TooFewArguments, 16, 3));
            errors.Add(new TableBindError(TooFewArguments, 25, 3));
            return new StreamingArgumentResult(false, errors);
        }

        if (supplied > declaredCount)
        {
            errors.Add(new TableBindError(TooManyArguments, 16, 3));
            errors.Add(new TableBindError(TooManyArguments, 25, 3));
            return new StreamingArgumentResult(false, errors);
        }

        if (hasTargetClause)
        {
            errors.Add(new TableBindError(ArgumentTargetNotAllowed, 16, 1));
            errors.Add(new TableBindError(ArgumentTargetNotAllowed, 25, 1));
        }

        return new StreamingArgumentResult(true, errors);
    }
}
