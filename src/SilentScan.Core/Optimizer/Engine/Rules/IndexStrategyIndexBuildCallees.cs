using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyFilterMatch(bool Matched, bool StopsStrategy);

public sealed record IndexStrategyDisjunctSeek(int PartitionColumnPosition, uint ColumnsAdded);

public sealed record IndexStrategyInequalityRequest(
    int PartitionColumn,
    bool SeekMarksRequired,
    IReadOnlySet<int> ResidualConjuncts,
    IReadOnlySet<int> RedundantNotNullConjuncts);

public sealed record IndexStrategyInequalityResult(IndexStrategyInequalitySeeks Seeks, bool ReferencesSeekSpecification);

public sealed record IndexStrategySortRequest(int Position, int Kind, bool PartitionColumnUnconstrained, double TableRows);

public sealed record IndexStrategyCardinalityRequest(int Position, IReadOnlySet<int> Conjuncts, bool HasFilter);

public sealed record IndexStrategyCardinalityEstimate(double Cardinality, double TableRows);

public sealed record IndexStrategyRatioRequest(int Position, ColRefId? FirstColumn, object CompareOperand);

public sealed record IndexStrategyPartitionsRequest(
    int Position,
    ColRefId? PartitionColumn,
    int PartitionSchemeArgument,
    IReadOnlySet<int> SeekConjuncts);

public sealed record IndexStrategyPartitionsUsed(int First, int Second, double Fraction);

public sealed record IndexStrategyIndexBuildCallees
{
    public Func<bool> FilteredIndexSetOptionsOk { get; init; } = static () => true;

    public Func<int, ISet<int>, ISet<int>, IndexStrategyFilterMatch> MatchFilteredIndex { get; init; } =
        static (_, _, _) => new IndexStrategyFilterMatch(false, false);

    public Func<int, ColRefSet, bool> StorageAcceptsSeek { get; init; } = static (_, _) => true;

    public Func<int, object?> SimpleCompareOperand { get; init; } = static _ => null;

    public Func<int, int, int, IndexStrategyDisjunctSeek?> CheckMultipleDisjointInterval { get; init; } =
        static (_, _, _) => null;

    public Func<int, bool> HasMultipleDisjointIntervals { get; init; } = static _ => false;

    public Func<int, byte> ColumnReferenceClass { get; init; } = static _ => 0;

    public Func<IndexStrategyInequalityRequest, IndexStrategyInequalityResult> FindInequalitySeeks { get; init; } =
        static _ => new IndexStrategyInequalityResult(new IndexStrategyInequalitySeeks([], 0), false);

    public Func<IndexStrategySortRequest, bool> SortProvided { get; init; } = static _ => true;

    public Func<IndexStrategyCardinalityRequest, IndexStrategyCardinalityEstimate> Cardinality { get; init; } =
        static _ => new IndexStrategyCardinalityEstimate(0.0, 0.0);

    public Func<IndexStrategyRatioRequest, double?> PagesTouchedRatio { get; init; } = static _ => null;

    public Func<IndexStrategyPartitionsRequest, IndexStrategyPartitionsUsed> PartitionsUsed { get; init; } =
        static _ => new IndexStrategyPartitionsUsed(-1, 0, 0.0);

    public IReadOnlyList<IReadOnlyList<IReadOnlySet<int>?>?> RedundancyGroups { get; init; } = [];
}
