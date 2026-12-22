namespace SilentScan.Core.Optimizer.Ir;

public interface IHistoryRelation
{
    bool IsEligible { get; }

    byte AttributeByte23 { get; }
}

public interface IHistoryObject
{
    IHistoryRelation? Relation { get; }
}

public static class LockHintChecks
{
    public const int HintOnHistoryTable = 13761;

    private const ulong TableLockGroup = 0x5d;

    private const ulong IsolationGroup = 0x8003c2;

    private const ulong ExclusiveGroup = 0x1060;

    private const ulong HistoryRejectedHints = 0x8000113d;

    private const byte MemoryOptimizedBit = 4;

    public static bool TryAddEffective(TableHintState hints, ulong requested)
    {
        ArgumentNullException.ThrowIfNull(hints);
        var old = hints.EffectiveFlags;
        var added = requested & ~old;
        if ((added & TableLockGroup) != 0 && (old & TableLockGroup) != 0)
        {
            return false;
        }

        if ((added & IsolationGroup) != 0 && (old & IsolationGroup) != 0)
        {
            return false;
        }

        if ((added & ExclusiveGroup) != 0 && (old & ExclusiveGroup) != 0)
        {
            return false;
        }

        hints.EffectiveFlags = old | added;
        return true;
    }

    public static bool TryAdd(TableBinding table, ulong effective, ulong parsed)
    {
        ArgumentNullException.ThrowIfNull(table);
        table.Hints ??= new TableHintState();
        table.Hints.ParsedFlags |= parsed;
        return TryAddEffective(table.Hints, effective);
    }

    public static IReadOnlyList<TableBindError> CheckHistoryTable(
        TableBinding table,
        TableBinding? accessSource,
        Func<ICatalogAccess, uint, uint, IHistoryObject?> findCurrentTable,
        out bool? memoryOptimizedCurrent)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(findCurrentTable);
        memoryOptimizedCurrent = null;
        var access = table.Access
            ?? (accessSource ?? throw new InvalidOperationException("no metadata access")).Access
            ?? throw new InvalidOperationException("no metadata access");
        var current = findCurrentTable(access, table.DatabaseId, table.CurrentTableHistoryLink);
        if (current is null)
        {
            return [];
        }

        var relation = current.Relation ?? throw new InvalidOperationException("current table has no relation");
        if (!relation.IsEligible)
        {
            return [];
        }

        var parsed = (accessSource ?? table).Hints?.ParsedFlags ?? 0;
        var memoryOptimized = (relation.AttributeByte23 & MemoryOptimizedBit) != 0;
        memoryOptimizedCurrent = memoryOptimized;
        if (!memoryOptimized || (parsed & HistoryRejectedHints) == 0)
        {
            return [];
        }

        return [new TableBindError(HintOnHistoryTable, 16, 1)];
    }
}
