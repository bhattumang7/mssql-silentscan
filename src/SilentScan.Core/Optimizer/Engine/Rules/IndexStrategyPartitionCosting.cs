using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyOuterPartitionRange(uint? LowId, uint? HighId, uint FunctionPartitions);

public sealed record IndexStrategyCoveredPartitions(uint First, uint Second);

public sealed record IndexStrategyPartitionFacts
{
    public required Func<IReadOnlySet<int>, uint?> SimplePartitionCount { get; init; }

    public required Func<IReadOnlySet<int>, double> EvaluatedPartitionCount { get; init; }

    public required bool HasOuterInput { get; init; }

    public required Func<IndexStrategyOperand, ColRefId?> PartitionFunctionArgument { get; init; }

    public required Func<ColRefId, IndexStrategyOuterPartitionRange?> OuterValueRange { get; init; }

    public required Func<IReadOnlyList<ColRefId>, IReadOnlySet<int>, IndexStrategyCoveredPartitions> CoveredByOuterReference { get; init; }
}

public sealed record IndexStrategyPartitionQuery(
    IndexStrategyTableFacts Table,
    IReadOnlyList<IndexStrategyConjunct> Conjuncts,
    IReadOnlyList<IndexStrategyPredicateInfo> Predicates,
    IndexStrategyConvertedColumns ConvertedColumns,
    ColRefId PartitionColumn,
    int PartitionCount,
    IReadOnlySet<int> SeekConjuncts);

public static class IndexStrategyPartitionCosting
{
    private const int EqualityKind = 2;
    private const int LowerBoundKind = 3;
    private const int UpperBoundKind = 4;
    private const int MultipleSeekKind = 5;
    private const int EqualityType = 0;
    private const int PredicateType = 1;
    private const int OuterEqualityType = 2;
    private const int OuterRangeType = 3;
    private const int IntrinsicOperator = 0x58;
    private const int PartitionFunctionIntrinsic = 0x18;

    public static IndexStrategyPartitionsUsed Compute(IndexStrategyPartitionQuery query, IndexStrategyPartitionFacts facts)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(facts);

        var sets = Classify(query, facts);
        if (sets.Equality.Count > 0)
        {
            return new IndexStrategyPartitionsUsed(EqualityType, 1, 1.0);
        }

        if (sets.Other.Count > 0)
        {
            var count = facts.SimplePartitionCount(sets.Other)
                ?? IndexStrategySeekPrefix.ToUnsignedSaturating(Math.Ceiling(facts.EvaluatedPartitionCount(sets.Other)));
            return new IndexStrategyPartitionsUsed(PredicateType, unchecked((int)count), count);
        }

        if (sets.OuterEquality.Count > 0)
        {
            return new IndexStrategyPartitionsUsed(OuterEqualityType, OuterEqualityCount(query, facts, sets), 1.0);
        }

        if (sets.OuterRange.Count == 0)
        {
            return new IndexStrategyPartitionsUsed(-1, 0, 0.0);
        }

        var covered = facts.CoveredByOuterReference(sets.RangeColumns, sets.OuterRange);
        return new IndexStrategyPartitionsUsed(
            OuterRangeType,
            unchecked((int)(covered.First + covered.Second)),
            unchecked((covered.Second * 2) - 1 + covered.First) >> 1);
    }

    private static int OuterEqualityCount(
        IndexStrategyPartitionQuery query,
        IndexStrategyPartitionFacts facts,
        PartitionSets sets)
    {
        if (!facts.HasOuterInput || facts.OuterValueRange(sets.EqualityOuterColumns[0]) is not { } range)
        {
            return query.PartitionCount;
        }

        return unchecked((int)((range.HighId ?? range.FunctionPartitions) - (range.LowId ?? 1) + 1));
    }

    private static PartitionSets Classify(IndexStrategyPartitionQuery query, IndexStrategyPartitionFacts facts)
    {
        var sets = new PartitionSets();
        var outerFound = false;
        for (var i = 0; i < query.Predicates.Count; i++)
        {
            var info = query.Predicates[i];
            if (info.Column != query.PartitionColumn.Value || !query.SeekConjuncts.Contains(i))
            {
                continue;
            }

            if ((info.Marks & IndexStrategyPredicateInfo.ReferencesSeekSpecification) == 0)
            {
                (info.Kind is EqualityKind or MultipleSeekKind ? sets.Equality : sets.Other).Add(i);
                continue;
            }

            var other = IndexStrategySimpleCompare.Match(
                query.Conjuncts[i],
                query.Table,
                query.ConvertedColumns,
                IndexStrategyCompareMode.Seek)?.Other;
            if (outerFound
                || other is not { OperatorId: IntrinsicOperator, IntrinsicId: PartitionFunctionIntrinsic }
                || facts.PartitionFunctionArgument(other) is not { } argument)
            {
                continue;
            }

            if (info.Kind == EqualityKind)
            {
                sets.OuterEquality.Add(i);
                sets.EqualityOuterColumns.Add(argument);
                outerFound = true;
            }
            else if (info.Kind is LowerBoundKind or UpperBoundKind)
            {
                sets.OuterRange.Add(i);
                sets.RangeColumns.Add(argument);
                outerFound = true;
            }
        }

        return sets;
    }

    private sealed class PartitionSets
    {
        public SortedSet<int> Equality { get; } = [];

        public SortedSet<int> Other { get; } = [];

        public SortedSet<int> OuterEquality { get; } = [];

        public SortedSet<int> OuterRange { get; } = [];

        public List<ColRefId> EqualityOuterColumns { get; } = [];

        public List<ColRefId> RangeColumns { get; } = [];
    }
}
