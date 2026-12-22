using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategySeekPrefixInput(
    IndexStrategyContext Context,
    IndexStrategyTableFacts Table,
    IndexStrategyTableHints? Hints,
    int Position,
    bool SamplesTable,
    int StartPosition,
    IndexStrategyConjunctSets Sets,
    IReadOnlyList<IndexStrategyPredicateInfo> Predicates,
    IReadOnlyList<int>? SelectivityOrder,
    IReadOnlyList<IndexStrategyConjunct> Conjuncts,
    IndexStrategyIndexBuildCallees Callees);

public sealed class IndexStrategySeekPrefixResult
{
    public SortedSet<int> SeekConjuncts { get; } = [];

    public SortedSet<int> SecondEqualityConjuncts { get; } = [];

    public int PrefixLength { get; internal set; }

    public int NextColumn { get; internal set; }

    public uint SeekColumnCount { get; internal set; }

    public bool Descending { get; internal set; }

    public bool UsesMultipleSeek { get; internal set; }

    public bool ReferencesSeekSpecification { get; internal set; }

    public ColRefId? FirstColumn { get; internal set; }

    public ColRefId? CompareOperand { get; internal set; }
}

public static class IndexStrategySeekPrefix
{
    private const int EqualityKind = 2;
    private const int MultipleSeekKind = 5;
    private const int ColumnReferenceOperator = 0x63;
    private const uint ForcedSeekProductLimit = 0x40;
    private const ulong ForceScanFlag = 1UL << 28;
    private const ulong ForceSeekFlag = 1UL << 26;

    public static bool DisallowsSeek(
        IndexStrategyContext context,
        IndexStrategyIndexFacts index,
        IndexStrategyTableHints? hints,
        bool samplesTable)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(index);

        return samplesTable
            || hints is not null && (hints.Flags & ForceScanFlag) != 0
            || context.ThreadDisallowsPartitionedSeek && index.HasPartitionScheme;
    }

    public static bool ForcesIndexSeek(IndexStrategyTableHints? hints) =>
        hints is not null && ((hints.Flags & ForceSeekFlag) != 0 || hints.Value30 > 0);

    public static uint DisjunctProductLimit(
        IndexStrategyContext context,
        IndexStrategyTableFacts table,
        IndexStrategyTableHints? hints)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(table);

        if (!context.LimitsDisjunctProduct)
        {
            return ForcedSeekProductLimit;
        }

        var limit = ToUnsignedSaturating(
            CorrelatedExecutionModel.Handle((table.CardinalityObjectRows ?? 0.0) / 10.0));
        return ForcesIndexSeek(hints) ? Math.Max(limit, ForcedSeekProductLimit) : limit;
    }

    public static IndexStrategySeekPrefixResult Find(IndexStrategySeekPrefixInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var index = input.Table.Indexes[input.Position];
        var result = new IndexStrategySeekPrefixResult();
        var prefix = ColRefSet.Empty;
        var marked = ColRefSet.Empty;
        var markedColumn = -1;
        CollectPrefix(input, index, result, ref prefix, ref marked, ref markedColumn);
        if (!input.Callees.StorageAcceptsSeek(input.Position, prefix))
        {
            prefix = ColRefSet.Empty;
            result.PrefixLength = input.StartPosition;
            result.NextColumn = input.StartPosition < index.KeyColumns.Count
                ? index.KeyColumns[input.StartPosition].Value
                : 0;
        }

        if (!prefix.IsEmpty)
        {
            CollectConjuncts(input, result, prefix, marked, markedColumn);
        }

        return result;
    }

    internal static uint ToUnsignedSaturating(double value)
    {
        if (value >= 4294967295.0)
        {
            return uint.MaxValue;
        }

        return value > 0.0 ? (uint)(long)value : 0u;
    }

    private static void CollectPrefix(
        IndexStrategySeekPrefixInput input,
        IndexStrategyIndexFacts index,
        IndexStrategySeekPrefixResult result,
        ref ColRefSet prefix,
        ref ColRefSet marked,
        ref int markedColumn)
    {
        var count = index.KeyColumns.Count;
        var disallowed = DisallowsSeek(input.Context, index, input.Hints, input.SamplesTable);
        var limit = DisjunctProductLimit(input.Context, input.Table, input.Hints);
        var partitioned = index.HasPartitionScheme && count > 0;
        var product = 1u;
        var recordsFirst = true;
        var position = input.StartPosition;
        for (; position < count; position++)
        {
            var column = index.KeyColumns[position];
            result.NextColumn = column.Value;
            if (disallowed && !(partitioned && position == 0))
            {
                break;
            }

            var descending = index.IndexId != 0
                && index.StorageAnswersVirtual8
                && position < index.KeyDescending.Count
                && index.KeyDescending[position];
            if (product > 1 && descending != result.Descending)
            {
                break;
            }

            if (!input.Sets.EqualityColumns.Contains(column))
            {
                if (!input.Sets.KindFiveColumns.Contains(column))
                {
                    break;
                }

                product = unchecked(product * input.Sets.DisjunctCounts.GetValueOrDefault(column.Value));
                if (product > limit)
                {
                    break;
                }

                result.Descending = descending;
            }

            prefix = prefix.Add(column);
            if (recordsFirst)
            {
                if (input.Sets.SecondEqualityColumns.Contains(column))
                {
                    marked = marked.Add(column);
                }
                else
                {
                    result.FirstColumn = column;
                    markedColumn = column.Value;
                    recordsFirst = false;
                }
            }

            if (!index.VirtualKeyColumns.Contains(column))
            {
                result.SeekColumnCount++;
            }
        }

        result.PrefixLength = position;
    }

    private static void CollectConjuncts(
        IndexStrategySeekPrefixInput input,
        IndexStrategySeekPrefixResult result,
        ColRefSet prefix,
        ColRefSet marked,
        int markedColumn)
    {
        var remaining = prefix;
        var order = input.SelectivityOrder;
        for (var i = 0; i < input.Predicates.Count; i++)
        {
            var conjunct = order is null ? i : (i < order.Count ? order[i] : 0);
            var info = input.Predicates[conjunct];
            if (info.Kind is not (EqualityKind or MultipleSeekKind))
            {
                continue;
            }

            var column = new ColRefId(info.Column);
            if (!remaining.Contains(column))
            {
                continue;
            }

            if (info.Kind == MultipleSeekKind)
            {
                if (input.Sets.EqualityColumns.Contains(column))
                {
                    continue;
                }

                result.UsesMultipleSeek = true;
            }

            result.SeekConjuncts.Add(conjunct);
            remaining = remaining.Remove(column);
            result.ReferencesSeekSpecification |=
                (info.Marks & IndexStrategyPredicateInfo.ReferencesSeekSpecification) != 0;
            if ((info.Marks & IndexStrategyPredicateInfo.AddsSecondEquality) != 0 && marked.Contains(column))
            {
                result.SecondEqualityConjuncts.Add(conjunct);
                continue;
            }

            if (column.Value == markedColumn && CompareColumn(input, conjunct) is { } operand)
            {
                result.CompareOperand = operand;
            }
        }
    }

    private static ColRefId? CompareColumn(IndexStrategySeekPrefixInput input, int conjunct)
    {
        var other = IndexStrategySimpleCompare.Match(
            input.Conjuncts[conjunct],
            input.Table,
            input.Callees.ConvertedColumns,
            IndexStrategyCompareMode.Seek)?.Other;
        return other is { OperatorId: ColumnReferenceOperator, Column: { } column } ? column.Column : null;
    }
}
