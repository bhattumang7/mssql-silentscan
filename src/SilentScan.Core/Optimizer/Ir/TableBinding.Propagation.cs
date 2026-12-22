namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class TableBinding
{
    public const int ClrFunctionHintThroughView = 4139;

    private const ulong NoExpandPropagationHint = 0x4000;

    private const ulong PropagationStopHint = 0x40000;

    private const ulong SnapshotPropagationHint = 0x80;

    private const ulong LockPropagationHints = 0x8013ff;

    private const byte InheritedByte21ABit = 1;

    public byte AttributeByte21A { get; set; }

    public byte AttributeByte21C { get; set; }

    public byte AttributeByte70 { get; set; }

    public bool IsPartitionedViewTarget { get; set; }

    public IList<TableBinding> UnionWriteMembers { get; } = [];

    public TableBinding? CursorPeer { get; set; }

    public TableBinding? UnionCursorCopy { get; set; }

    public void PropagateHints(
        TableBinding source,
        Func<ICatalogAccess, uint, uint, ICatalogObject?> findCurrentTable,
        IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(findCurrentTable);
        ArgumentNullException.ThrowIfNull(errors);
        var incoming = source.Hints;
        var effective = (incoming?.EffectiveFlags ?? 0) & ~NoExpandPropagationHint;
        var parsed = (incoming?.ParsedFlags ?? 0) & ~NoExpandPropagationHint;
        if (incoming is not null
            && ((effective & TableHintState.CardinalityFlag) != 0 || source.TargetIndexId != -1 || source.TargetPartitionOrdinal != 0))
        {
            AddHints(incoming, errors);
        }

        if (incoming is not null && (effective & TableHintState.SampleFlag) != 0)
        {
            AddSampleHint(incoming, errors);
        }

        if ((EffectiveHintFlags & PropagationStopHint) == 0)
        {
            PropagateLockHints(source, effective, parsed, findCurrentTable, errors);
        }

        AttributeByte21A = (byte)((AttributeByte21A & ~InheritedByte21ABit) | (source.AttributeByte21A & InheritedByte21ABit));
    }

    private void PropagateLockHints(
        TableBinding source,
        ulong effective,
        ulong parsed,
        Func<ICatalogAccess, uint, uint, ICatalogObject?> findCurrentTable,
        IEngineErrorSink errors)
    {
        var skipsLocks = false;
        if (IsTemporalHistory)
        {
            LockHintChecks.CheckHistoryTable(this, source, findCurrentTable, errors, out var memoryOptimizedCurrent);
            skipsLocks = memoryOptimizedCurrent == true;
        }

        if (!skipsLocks
            && !(TypeCode == TableObjectKinds.InternalTable && CurrentTableHistoryLink != 0)
            && !LockHintChecks.TryAdd(this, effective, parsed))
        {
            TargetHintPropagation.ReportConflict(this, this, errors);
        }

        if (TypeCode is TableObjectKinds.UserTable or TableObjectKinds.SystemTable or TableObjectKinds.InternalTable && IsMemoryOptimized)
        {
            TableReferenceCalleeChecks.CheckMemoryOptimizedHints(Hints, unchecked((int)DatabaseId), false, errors);
        }
        else if (IsTable && (effective & SnapshotPropagationHint) != 0)
        {
            TargetHintPropagation.ReportSnapshot(this, errors);
        }

        if ((effective & LockPropagationHints) != 0 && TypeCode == TableObjectKinds.ClrFunction)
        {
            errors.Report(new EngineError(ClrFunctionHintThroughView, 16, 1, DisplayName, source.DisplayName) { Line = (uint)ErrorLine });
        }
    }
}
