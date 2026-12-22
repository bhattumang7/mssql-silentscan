namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class TableBinding
{
    private const int ConflictingViewHints = 4138;

    private const int WriteUnionCursor = 1;

    private const int ReadUnionCursor = 2;

    private const ulong WriteCursorDroppedHints = 0x840;

    public void MergeHints(TableHintState? incoming, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (incoming is null)
        {
            return;
        }

        if (Hints is null)
        {
            Hints = incoming;
        }
        else
        {
            Hints.MergeWith(incoming, errors);
        }

        if (incoming.IndexHintWord != 0)
        {
            HasIndexHint = true;
        }
    }

    public void AddHints(TableHintState source, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(errors);
        if (Hints is null)
        {
            Hints = source;
            return;
        }

        if (UnionCursorState == ReadUnionCursor)
        {
            Hints.TakeIndexHintsOf(source);
        }

        var added = UnionCursorState == WriteUnionCursor ? source.EffectiveFlags & ~WriteCursorDroppedHints : source.EffectiveFlags;
        if ((added & TableHintState.CardinalityFlag) != 0 || source.TargetIndexId != -1 || source.TargetPartitionOrdinal != 0)
        {
            Hints.TryAddHint(source, errors);
        }

        if (!LockHintChecks.TryAddEffective(Hints, added))
        {
            errors.Report(new EngineError(ConflictingViewHints, 16, 1, DisplayName) { Line = (uint)ErrorLine });
            errors.Report(new EngineError(ConflictingViewHints, 25, 1, DisplayName) { Line = (uint)ErrorLine });
        }
    }

    public void AddSampleHint(TableHintState source, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(errors);
        if (Hints is null)
        {
            Hints = new TableHintState();
        }
        else if ((Hints.EffectiveFlags & TableHintState.SampleFlag) != 0)
        {
            errors.Report(new EngineError(TableHintState.ConflictingLockHints, 15, 1) { Line = (uint)ErrorLine });
            errors.Report(new EngineError(TableHintState.ConflictingLockHints, 25, 1) { Line = (uint)ErrorLine });
        }

        Hints.BecomeSample(source.SampleSize);
    }
}
