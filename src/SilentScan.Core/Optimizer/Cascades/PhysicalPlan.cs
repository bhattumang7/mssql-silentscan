using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;

namespace SilentScan.Core.Optimizer.Cascades;

public enum OptimizationStage
{
    TrivialPlan,
    Search0,
    Search1Serial,
    Search1Parallel,
    Search2,
    Unmodeled,
}

public enum PhysicalOperatorKind
{
    TableScan,
    ClusteredIndexScan,
    ClusteredIndexSeek,
    IndexScan,
    IndexSeek,
    KeyLookup,
    Filter,
    NestedLoopsJoin,
    HashJoin,
    MergeJoin,
    Sort,
    StreamAggregate,
    HashAggregate,
    Top,
    Concatenation,
    ParallelExchange,
}

public sealed record PhysicalProperties(IReadOnlyList<SortKey> RequiredOrder, bool Parallel)
{
    public static readonly PhysicalProperties AnySerial = new([], Parallel: false);

    public static readonly PhysicalProperties AnyParallel = new([], Parallel: true);

    public bool Equals(PhysicalProperties? other)
    {
        if (other is null || Parallel != other.Parallel || RequiredOrder.Count != other.RequiredOrder.Count)
        {
            return false;
        }

        for (var i = 0; i < RequiredOrder.Count; i++)
        {
            if (RequiredOrder[i].Descending != other.RequiredOrder[i].Descending
                || !string.Equals(RequiredOrder[i].ColumnName, other.RequiredOrder[i].ColumnName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Parallel);
        foreach (var key in RequiredOrder)
        {
            hash.Add(key.ColumnName, StringComparer.OrdinalIgnoreCase);
            hash.Add(key.Descending);
        }

        return hash.ToHashCode();
    }

    public static bool OrderSatisfies(IReadOnlyList<SortKey> delivered, IReadOnlyList<SortKey> required)
    {
        if (required.Count == 0)
        {
            return true;
        }

        if (delivered.Count < required.Count)
        {
            return false;
        }

        for (var i = 0; i < required.Count; i++)
        {
            if (delivered[i].Descending != required[i].Descending
                || !string.Equals(delivered[i].ColumnName, required[i].ColumnName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }
}

public sealed record PhysicalPlanMetadata(
    CatalogTable? Table = null,
    CatalogIndex? Index = null,
    JoinKind? JoinKind = null,
    int KeyColumnCount = 1,
    bool HasAggregateExpressions = false,
    bool IsTopNSort = false,
    long? TopN = null)
{
    public static readonly PhysicalPlanMetadata Empty = new();

    public double CompiledMemoryGrantKb { get; init; }

    public bool IsSeek { get; init; }

    public bool IsManyToMany { get; init; }

    public IFilterPredicate? Predicate { get; init; }

    public IReadOnlyList<JoinPredicate>? JoinPredicates { get; init; }

    public IReadOnlyList<string>? GroupByColumns { get; init; }

    public long? Offset { get; init; }
}

public sealed record PhysicalPlanNode(
    PhysicalOperatorKind Kind,
    string Description,
    double EstimatedRows,
    int AverageRowBytes,
    OperatorCost Cost,
    IReadOnlyList<PhysicalPlanNode> Children,
    PhysicalPlanMetadata? Metadata = null)
{
    public IReadOnlyList<SortKey> DeliveredOrder { get; init; } = [];

    public bool IsParallel { get; init; }

    public bool IsBatchMode { get; init; }

    public PhysicalPlanMetadata Details => Metadata ?? PhysicalPlanMetadata.Empty;

    public string Signature()
    {
        if (Children.Count == 0)
        {
            return Description;
        }

        var childSigs = string.Join(", ", Children.Select(c => c.Signature()));
        return $"{Description}({childSigs})";
    }
}

public sealed record OptimizationResult(
    PhysicalPlanNode? Plan,
    OptimizationStage CompletedStage,
    bool IsUnmodeled,
    string? UnmodeledReason = null);
