using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyIntervalProbe(int KeyPosition, uint MaxColumns);

public sealed record IndexStrategyIntervalRequest(IndexStrategyConjunct Disjunction, int Position, int PrefixLength);

public sealed record IndexStrategyIntervalFacts
{
    public required Func<IndexStrategyIntervalRequest, IndexStrategyIntervalProbe?> Probe { get; init; }

    public required Func<IndexStrategyConjunct, bool> Extracts { get; init; }

    public required Func<IReadOnlyList<IndexStrategyConjunct>, int, bool> SortsAfterPrevious { get; init; }
}

public static class IndexStrategyDisjointIntervals
{
    private const int ComparisonOperator = 0x64;
    private const int LogicalOperator = 0x59;
    private const int AndKind = 0;
    private const int OrKind = 2;

    public static bool OutsidePartitionColumn(
        IndexStrategyConjunct disjunction,
        ColRefSet tableColumns,
        ColRefId? partitionColumn)
    {
        ArgumentNullException.ThrowIfNull(disjunction);

        var columns = partitionColumn is { } partition ? tableColumns.Remove(partition) : tableColumns;
        return disjunction.Operands.All(disjunct =>
            disjunct.UsedColumns.Any(column => columns.Contains(column.Column)));
    }

    public static IndexStrategyIntervalProbe? Probe(
        IndexStrategyConjunct disjunction,
        ColRefSet tableColumns,
        IReadOnlyList<ColRefId> sortColumns,
        int start)
    {
        ArgumentNullException.ThrowIfNull(disjunction);
        ArgumentNullException.ThrowIfNull(sortColumns);

        if (disjunction is not { OperatorId: LogicalOperator, LogicalKind: OrKind })
        {
            return null;
        }

        var wanted = ColRefSet.From(disjunction.UsedColumns.Select(static column => column.Column)).Intersect(tableColumns);
        var count = wanted.Count;
        if (count <= 1)
        {
            return null;
        }

        var first = -1;
        for (var i = start; i < sortColumns.Count; i++)
        {
            if (wanted.Contains(sortColumns[i]))
            {
                first = first < 0 ? i : first;
                wanted = wanted.Remove(sortColumns[i]);
            }
            else if (first >= 0)
            {
                break;
            }
        }

        return wanted.IsEmpty ? new IndexStrategyIntervalProbe(first, (uint)count) : null;
    }

    public static IndexStrategyDisjunctSeek? Check(
        IndexStrategyIntervalRequest request,
        IndexStrategyIndexFacts index,
        IndexStrategyIntervalFacts facts)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(facts);

        if (Choose(request, facts) is not { } chosen)
        {
            return null;
        }

        var (disjuncts, probe) = chosen;
        var position = probe.KeyPosition;
        if (request.PrefixLength != position && (index.PartitionIdColumn is null ? 0 : 1) != position)
        {
            return null;
        }

        var added = probe.MaxColumns;
        foreach (var disjunct in disjuncts)
        {
            var count = disjunct.OperatorId == ComparisonOperator ? 1u : (uint)disjunct.Operands.Count;
            if (count > probe.MaxColumns)
            {
                return null;
            }

            added = Math.Min(added, count);
        }

        if (!SharesDirection(index, position, probe.MaxColumns))
        {
            return null;
        }

        for (var i = 0; i < disjuncts.Count; i++)
        {
            if (!facts.Extracts(disjuncts[i]) || i > 0 && !facts.SortsAfterPrevious(disjuncts, i))
            {
                return null;
            }
        }

        return new IndexStrategyDisjunctSeek(position, added);
    }

    private static (IReadOnlyList<IndexStrategyConjunct> Disjuncts, IndexStrategyIntervalProbe Probe)? Choose(
        IndexStrategyIntervalRequest request,
        IndexStrategyIntervalFacts facts)
    {
        var expression = request.Disjunction;
        IReadOnlyList<IndexStrategyConjunct> candidates =
            expression is { OperatorId: LogicalOperator, LogicalKind: AndKind } ? expression.Operands : [expression];
        foreach (var candidate in candidates)
        {
            if (facts.Probe(request with { Disjunction = candidate }) is { } probe)
            {
                return (candidate.Operands, probe);
            }
        }

        return null;
    }

    private static bool Descends(IndexStrategyIndexFacts index, int position) =>
        position < index.KeyDescending.Count && index.KeyDescending[position];

    private static bool SharesDirection(IndexStrategyIndexFacts index, int position, uint columns)
    {
        for (var i = 0; i < columns; i++)
        {
            if (position + i >= index.KeyColumns.Count || Descends(index, position + i) != Descends(index, position))
            {
                return false;
            }
        }

        return true;
    }
}
