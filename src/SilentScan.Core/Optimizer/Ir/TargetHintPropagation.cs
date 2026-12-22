namespace SilentScan.Core.Optimizer.Ir;

public static class TargetHintPropagation
{
    private const int ConflictingViewHints = 4138;

    private const int ErrorSeverity = 16;

    private const int FatalSeverity = 25;

    private const ulong SnapshotHint = 0x80;

    private const uint ReadCursorState = 2;

    public static void Propagate(
        TableHintState? targetHints,
        TableBinding write,
        TableBinding read,
        Func<bool> queryHasErrors,
        IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(queryHasErrors);
        ArgumentNullException.ThrowIfNull(errors);
        var effective = targetHints?.EffectiveFlags ?? 0;
        var parsed = targetHints?.ParsedFlags ?? 0;
        if (!LockHintChecks.TryAdd(write, effective, parsed))
        {
            ReportConflict(write, write, errors);
        }

        if (queryHasErrors())
        {
            return;
        }

        CheckEngineKind(write, effective, errors);
        if (queryHasErrors())
        {
            return;
        }

        if (!LockHintChecks.TryAdd(read, effective, parsed))
        {
            ReportConflict(read, write, errors);
        }

        CheckEngineKind(read, effective, errors);
    }

    public static void LinkReadCursor(TableBinding write, TableBinding read)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(read);
        TableBinding? reader = read;
        TableBinding? writer = write;
        while (reader is not null && writer is not null)
        {
            reader.UnionCursorState = (int)ReadCursorState;
            writer.CursorPeer = reader;
            reader.CursorPeer = writer;
            reader = reader.Enclosing;
            writer = writer.Enclosing;
        }
    }

    internal static void ReportConflict(TableBinding named, TableBinding fatalLine, IEngineErrorSink errors)
    {
        errors.Report(new EngineError(ConflictingViewHints, ErrorSeverity, 1, named.DisplayName) { Line = (uint)named.ErrorLine });
        errors.Report(new EngineError(ConflictingViewHints, FatalSeverity, 1, named.DisplayName) { Line = (uint)fatalLine.ErrorLine });
    }

    internal static void ReportSnapshot(TableBinding table, IEngineErrorSink errors) =>
        errors.Report(new EngineError(TableReferenceBinding.SnapshotOnNonHekaton, ErrorSeverity, 1, "snapshot") { Line = (uint)table.ErrorLine });

    private static void CheckEngineKind(TableBinding table, ulong effective, IEngineErrorSink errors)
    {
        if (table.IsMemoryOptimized)
        {
            TableReferenceCalleeChecks.CheckMemoryOptimizedHints(table.Hints, 0, false, errors);
        }
        else if (table.IsTable && (effective & SnapshotHint) != 0)
        {
            ReportSnapshot(table, errors);
        }
    }
}
