using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;

namespace SilentScan.Core.Optimizer.Cascades;

public sealed record SortKey(string ColumnName, bool Descending = false);

public sealed record LogGetTableHints(
    IReadOnlyList<string>? ForcedIndexes = null,
    bool ForceSeek = false,
    bool ForceScan = false,
    bool TableSample = false,
    ulong LockWords = 0,
    string? SeekIndex = null,
    int SeekColumnCount = 0)
{
    public Ir.ResolvedIndexHints? Resolved { get; init; }

    public bool FullSample { get; init; }
}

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
    TableSpool,
    IndexSpool,
    Concatenation,
    ParallelExchange,
    ConstantScan,
    WindowAggregate,
    HashUnion,
    MergeUnion,
}

public sealed record PhysicalProperties(IReadOnlyList<SortKey> RequiredOrder, bool Parallel, double RowGoal = 0.0)
{
    public static readonly PhysicalProperties AnySerial = new([], Parallel: false);

    public static readonly PhysicalProperties AnyParallel = new([], Parallel: true);

    public static double CalculateChildRowGoal(double childCard, double parentCard, double parentRowGoal) =>
        RowGoalModel.CalculateChildsRowGoal(childCard, parentCard, parentRowGoal).RowGoal;

    public bool Equals(PhysicalProperties? other)
    {
        if (other is null
            || Parallel != other.Parallel
            || Math.Abs(RowGoal - other.RowGoal) > 1e-6
            || RequiredOrder.Count != other.RequiredOrder.Count)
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
        hash.Add(Math.Round(RowGoal, 4));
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

        if (delivered.Count == 0)
        {
            return false;
        }

        return OrderSatisfies(delivered, required, equalityBoundColumns: null);
    }

    public static bool OrderSatisfies(
        IReadOnlyList<SortKey> delivered,
        IReadOnlyList<SortKey> required,
        IReadOnlySet<string>? equalityBoundColumns,
        bool allowBackwardScan = true,
        IReadOnlyDictionary<string, HashSet<string>>? equivalentColumns = null)
    {
        var effectiveRequired = equalityBoundColumns is { Count: > 0 }
            ? required.Where(k => !equalityBoundColumns.Contains(k.ColumnName)).ToList()
            : required;
        if (effectiveRequired.Count == 0)
        {
            return true;
        }

        var effectiveDelivered = equalityBoundColumns is { Count: > 0 }
            ? delivered.Where(k => !equalityBoundColumns.Contains(k.ColumnName)).ToList()
            : delivered;
        if (effectiveDelivered.Count < effectiveRequired.Count)
        {
            return false;
        }

        var forwardMatch = true;
        var backwardMatch = allowBackwardScan;
        for (var i = 0; i < effectiveRequired.Count; i++)
        {
            var delCol = effectiveDelivered[i].ColumnName;
            var reqCol = effectiveRequired[i].ColumnName;
            var colMatches = string.Equals(delCol, reqCol, StringComparison.OrdinalIgnoreCase)
                || (equivalentColumns is not null
                    && equivalentColumns.TryGetValue(delCol, out var equivSet)
                    && equivSet.Contains(reqCol));
            if (!colMatches)
            {
                return false;
            }

            if (effectiveDelivered[i].Descending != effectiveRequired[i].Descending)
            {
                forwardMatch = false;
            }
            else
            {
                backwardMatch = false;
            }

            if (!forwardMatch && !backwardMatch)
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

    public bool IsDistinctSort { get; init; }

    public double PushedFilterCost { get; init; }

    public double CompiledMemoryGrantKb { get; init; }

    public double? AdaptiveThresholdRows { get; init; }

    public bool IsSeek { get; init; }

    public PhysicalPlanNode? HeapScanAlternate { get; init; }

    public bool IsManyToMany { get; init; }

    public bool IsHalloweenSpool { get; init; }

    public bool? RewindsInner { get; init; }

    public bool OuterReferencesDistinct { get; init; }

    public bool IsCorrelatedJoin { get; init; }

    public double? MergeLeftDistinct { get; init; }

    public double? MergeRightDistinct { get; init; }

    public bool HasResidual { get; init; }

    public JoinWithoutResidualEstimate? JoinWithoutResidual { get; init; }

    public int? OutputBitmapExponent { get; init; }

    public double JoinPredicateUnits { get; init; }

    public IFilterPredicate? Predicate { get; init; }

    public IFilterPredicate? SeekPredicate { get; init; }

    public IFilterPredicate? ResidualPredicate { get; init; }

    public bool ResidualCoveredByIndex { get; init; }

    public double? CorrelatedInnerRowsPerExec { get; init; }

    public double? CorrelatedDistinctOuterKeys { get; init; }

    public IReadOnlyList<JoinPredicate>? JoinPredicates { get; init; }

    public bool IsIndexIntersection { get; init; }

    public IReadOnlyList<string>? GroupByColumns { get; init; }

    public long? Offset { get; init; }

    public bool IsPercentTop { get; init; }

    public bool IsVariableTop { get; init; }

    public bool IsOrderedLookup { get; init; }

    public int ExchangeOutputColumns { get; init; } = 4;

    public int? StateColumns { get; init; }

    public int ExchangeHashKeyColumns { get; init; }

    public double ExchangeHashKeyBytes { get; init; }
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

    public IReadOnlySet<string>? EqualityBoundColumns { get; init; }

    public IReadOnlyDictionary<string, HashSet<string>>? EquivalentColumns { get; init; }

    public bool IsParallel { get; init; }

    public bool IsBatchMode { get; init; }

    public double ActiveRowGoal { get; init; }

    public double EstimatedRewinds { get; init; }

    public double EstimatedRebinds { get; init; }

    public int? DeliveredColumns { get; init; }

    public PhysicalPlanMetadata Details => Metadata ?? PhysicalPlanMetadata.Empty;

    public PhysicalPlanNode AsShown()
    {
        var shown = Children.Select(static child => child.AsShown()).ToList();
        if (((Kind == PhysicalOperatorKind.Concatenation && Description == "Concatenation (Merge)") || Kind is PhysicalOperatorKind.MergeUnion or PhysicalOperatorKind.HashUnion) && Children.Count > 2)
        {
            return AsBinaryMergeUnions(shown);
        }

        if (Details.PushedFilterCost == 0.0 && shown.Zip(Children).All(static pair => ReferenceEquals(pair.First, pair.Second)))
        {
            return this;
        }

        return this with
        {
            Children = shown,
            Cost = Cost with { SubtreeCost = Cost.SubtreeCost - Details.PushedFilterCost },
            Metadata = Details with { PushedFilterCost = 0.0 },
        };
    }

    public PhysicalPlanNode WithLeafColumns(int columns)
    {
        if (Children.Count == 0)
        {
            return DeliveredColumns is null ? this with { DeliveredColumns = columns } : this;
        }

        var children = Children.Select(child => child.WithLeafColumns(columns)).ToList();
        return children.SequenceEqual(Children, ReferenceEqualityComparer.Instance)
            ? this
            : this with { Children = children };
    }

    public PhysicalPlanNode WithBatchToRowCost(int dop) => AddBatchToRowCost(dop).Node;

    private (PhysicalPlanNode Node, double Added) AddBatchToRowCost(int dop)
    {
        var children = Children.Select(child => child.AddBatchToRowCost(dop)).ToList();
        var added = children.Sum(static child => child.Added);
        if (!RunsInBatch)
        {
            added += Children
                .Where(static child => child.RunsInBatch)
                .Sum(child => child.EstimatedRows * ColumnsTakenFrom(child) * CostConstants.BatchToRowCpuPerValue / (child.IsParallel ? dop : 1));
        }

        return added > 0.0
            ? (this with { Children = children.Select(static child => child.Node).ToList(), Cost = Cost with { SubtreeCost = Cost.SubtreeCost + added } }, added)
            : (this, 0.0);
    }

    private int ColumnsTakenFrom(PhysicalPlanNode child) =>
        Kind == PhysicalOperatorKind.ParallelExchange && child.Details.StateColumns is null
            ? Details.ExchangeOutputColumns
            : child.ColumnCount;

    private bool RunsInBatch => Kind switch
    {
        PhysicalOperatorKind.ParallelExchange => false,
        PhysicalOperatorKind.Filter => IsBatchMode || (Children.Count > 0 && Children[0].RunsInBatch),
        _ => IsBatchMode,
    };

    private int ColumnCount => Details.StateColumns
        ?? DeliveredColumns
        ?? (Children.Count > 0 ? Children[0].ColumnCount : 0);

    private PhysicalPlanNode AsBinaryMergeUnions(List<PhysicalPlanNode> shown)
    {
        var joins = Children.Count - 1;
        var share = Math.Max(0.0, Cost.SubtreeCost - Children.Sum(static child => child.Cost.SubtreeCost)) / joins;
        var running = Children[0].Cost.SubtreeCost;
        var joined = shown[0];
        for (var i = 1; i < shown.Count; i++)
        {
            running += Children[i].Cost.SubtreeCost + share;
            joined = this with
            {
                Children = [joined, shown[i]],
                Cost = Cost with { SubtreeCost = running, CpuCost = Cost.CpuCost / joins, IoCost = Cost.IoCost / joins },
            };
        }

        return joined;
    }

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
    string? UnmodeledReason = null)
{
    public int? ErrorNumber { get; init; }

    public Engine.HalloweenOutcome? Halloween { get; init; }

    public string? HalloweenDecline { get; init; }
}
