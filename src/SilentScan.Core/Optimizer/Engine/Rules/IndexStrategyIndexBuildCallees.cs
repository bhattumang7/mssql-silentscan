using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyFilterMatch(bool Matched, bool StopsStrategy)
{
    public bool UnmatchedIndexWarning { get; init; }
}

public sealed record IndexStrategyDisjunctSeek(int KeyPosition, uint ColumnsAdded);

public sealed record IndexStrategyInequalityResult(IndexStrategyInequalitySeeks Seeks, bool ReferencesSeekSpecification);

public sealed record IndexStrategyCardinalityEstimate(double Cardinality, double TableRows);

public sealed record IndexStrategyRatioRequest(int Position, ColRefId? FirstColumn, ColRefId CompareOperand);

public sealed record IndexStrategyPartitionsUsed(int First, int Second, double Fraction);

public sealed record IndexStrategyIndexBuildCallees
{
    public required IndexStrategySetOptions SetOptions { get; init; }

    public required Func<int, IndexStrategyFilteredIndexFacts> FilteredIndex { get; init; }

    public required Func<int, ColRefSet, bool> StorageAcceptsSeek { get; init; }

    public required Func<int, byte> ColumnReferenceClass { get; init; }

    public required IndexStrategyConvertedColumns ConvertedColumns { get; init; }

    public required IndexStrategyIntervalFacts Intervals { get; init; }

    public required Func<IndexStrategyRatioRequest, double?> PagesTouchedRatio { get; init; }

    public required IndexStrategySortFacts Sort { get; init; }

    public required IndexStrategyCardinalityFacts Cardinality { get; init; }

    public required IndexStrategyPartitionFacts Partitions { get; init; }
}
