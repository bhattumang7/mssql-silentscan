namespace SilentScan.Core.Optimizer.Costing;

public sealed record LoopJoinContext
{
    public double RowGoal { get; init; }

    public double GoalRewinds { get; init; }

    public double GoalRebinds { get; init; }

    public bool Ordered { get; init; }

    public double Executions { get; init; }

    public double ExecutionRows { get; init; }

    public double OuterCard { get; init; } = -1.0;

    public double InnerCard { get; init; } = -1.0;

    public double OutputCard { get; init; } = -1.0;
}

public sealed record LoopJoinReboundReferences(
    IReadOnlyList<int> Columns,
    double EstimatedDistinct,
    IReadOnlyList<int> OuterOrder,
    IReadOnlyList<IReadOnlyList<int>> OuterKeys)
{
    public double? HistogramRewinds { get; init; }

    public bool SkipsOrderCheck { get; init; }

    public CorrelatedRewindsAndRebinds? KnownExecutions { get; init; }

    public bool IsOrderedByOuter() => Columns.All(IsCovered);

    private bool IsCovered(int column)
    {
        foreach (var ordered in OuterOrder)
        {
            if (ordered == column)
            {
                return true;
            }

            var key = OuterKeys.FirstOrDefault(k => k.Contains(ordered));
            if (key is not null && key.Contains(column))
            {
                return true;
            }
        }

        return false;
    }
}

public sealed record LoopJoinCachedRequest(
    int EngineJoinType,
    double OuterGroupCard,
    double InnerGroupCard,
    double OutputGroupCard)
{
    public int? OuterBitmapExponent { get; init; }

    public int? InnerBitmapExponent { get; init; }

    public int? OutputBitmapExponent { get; init; }

    public bool IsApply { get; init; }

    public bool ApplyOrdersReferences { get; init; }

    public bool HasPredicate { get; init; }

    public bool OuterHasUnboundParameters { get; init; }

    public bool InnerHasUnboundParameters { get; init; }

    public int CompatibilityLevel { get; init; } = 160;

    public bool DistinctCheckFixEnabled { get; init; }

    public double? InnerKeyDistinct { get; init; }

    public LoopJoinContext Context { get; init; } = new();

    public LoopJoinReboundReferences? References { get; init; }
}
