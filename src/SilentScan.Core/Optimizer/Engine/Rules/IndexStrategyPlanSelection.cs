using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategySelectionInput(
    IReadOnlyList<IndexStrategyIndexFacts> Indexes,
    IReadOnlyList<IndexStrategyCoveringCandidate?> Candidates,
    ColRefSet RequiredColumns,
    int ConjunctCount,
    double CardinalityRows,
    long TablePages,
    int CompatibilityLevel,
    byte TableFlagsD2,
    Func<IReadOnlySet<int>, int, double> AppliedRows)
{
    public IndexStrategyIndexFacts? BaseIndex { get; init; }

    public bool ListsHeap { get; init; }

    public bool RequiresOrder { get; init; }

    public int SizeLimit { get; init; } = 0x14;

    public bool SingleIndexOnly { get; init; }

    public int BasePosition { get; init; } = -1;

    public bool OffersBase { get; init; }

    public bool AlignedCoveringOnly { get; init; }
}

public sealed record IndexStrategySelection(
    IReadOnlyList<int> Chosen,
    int ChosenCount,
    int SeekCount,
    int BasePosition,
    bool OffersBase)
{
    public bool IsOptimal { get; init; }
}

public sealed record IndexStrategySingleIndex(IReadOnlySet<int> Conjuncts, double Rows);

public static class IndexStrategyPlanSelection
{
    private const long RowsAllowance = 100;
    private const int PagesWeight = 10;
    private const int MaximumCoveringDepth = 3;
    private const long CoveringStartCost = 2;
    private const double CheapFetches = 64.0;
    private const double DemotionFactor = 10.0;
    private const int DoneState = 4;

    public static IndexStrategySelection Intersection(IndexStrategySelectionInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var basePosition = input.BasePosition;
        var list = new List<int>();
        var clusteredBase = input.BaseIndex is { IsClustered: true } found ? found : null;
        for (var i = 0; i < input.Indexes.Count; i++)
        {
            var index = input.Indexes[i];
            if (clusteredBase is not null && ReferenceEquals(index, clusteredBase))
            {
                basePosition = i;
            }
            else if (index.IndexId != 0 || index.IsPartitioned || input.ListsHeap)
            {
                list.Add(i);
            }
        }

        var budget = Budget(input.CardinalityRows, input.TablePages);
        var offersBase = input.OffersBase;
        IReadOnlySet<int>? clusteredSeek = null;
        if (basePosition != -1
            && input.Candidates[basePosition] is { IsUsable: true } clustered
            && (input.RequiresOrder || input.ConjunctCount == 0 || clustered.SeekConjuncts is not null))
        {
            clusteredSeek = clustered.SeekConjuncts;
            offersBase = true;
        }

        var eligible = list.Count;
        var count = 0;
        var uncovered = input.RequiredColumns;
        IReadOnlyList<int> chosen = list;
        if (eligible > 0 && (input.ConjunctCount != 0 || input.RequiresOrder))
        {
            var seeks = IndexStrategyPlanSeekSelection.Select(
                input,
                new IndexStrategySeekSelectionRequest(budget, clusteredSeek, list, uncovered));
            chosen = seeks.Candidates;
            count = seeks.Count;
            budget = seeks.Budget;
            uncovered = seeks.UncoveredColumns;
        }

        var seekCount = count;
        var order = chosen.ToArray();
        if (budget > 0 && eligible - count > 0 && count < input.SizeLimit)
        {
            var start = count != 0 ? CoveringStartCost : 0;
            if (start < budget)
            {
                var depth = (int)Math.Min((uint)(input.SizeLimit - count), MaximumCoveringDepth);
                var rest = order[count..eligible];
                var result = new IndexStrategyCoveringResult(new int[input.Indexes.Count]) { BestCost = budget };
                IndexStrategyCoveringSearch.Search(
                    input.Candidates,
                    rest,
                    depth,
                    0,
                    start,
                    uncovered.Count,
                    uncovered,
                    rest.Length,
                    input.Indexes.Count,
                    result);
                var at = count;
                for (var i = 0; i < result.Depth; i++)
                {
                    order[at + i] = result.Order[i];
                    count++;
                }
            }
        }

        if (offersBase && count > 0 && Demotes(Rows(input.Candidates, order[0]), Rows(input.Candidates, basePosition)))
        {
            offersBase = false;
        }

        var total = count;
        if (input.SingleIndexOnly && count > 1)
        {
            total = 1;
            seekCount = 1;
        }

        return new IndexStrategySelection(order, total, seekCount, basePosition, offersBase);
    }

    public static IndexStrategySingleIndex? SingleIndex(
        int state,
        bool blocked,
        IndexStrategySelectionInput? input,
        IndexStrategyOptimalInput? optimal,
        out IndexStrategySelection? selection)
    {
        selection = null;
        if (state == DoneState || blocked || input is null)
        {
            return null;
        }

        var current = (optimal is null ? null : IndexStrategyPlanOptimal.Find(optimal)) ?? Intersection(input);
        var offersBase = current.OffersBase;
        var count = current.ChosenCount;
        bool useBase;
        if (!offersBase)
        {
            if (count == 0)
            {
                selection = current;
                return null;
            }

            useBase = false;
        }
        else if (count <= 0)
        {
            useBase = true;
        }
        else if (Rows(input.Candidates, current.BasePosition) > Rows(input.Candidates, current.Chosen[0]))
        {
            offersBase = false;
            useBase = false;
        }
        else
        {
            count = 0;
            useBase = true;
        }

        selection = current with { OffersBase = offersBase, ChosenCount = count };
        var position = useBase ? current.BasePosition : current.Chosen[0];
        var candidate = input.Candidates[position]
            ?? throw new InvalidOperationException($"Index {position} has no strategy.");
        var conjuncts = new SortedSet<int>(candidate.SeekConjuncts ?? Enumerable.Empty<int>());
        conjuncts.UnionWith(candidate.ResidualConjuncts ?? Enumerable.Empty<int>());
        return new IndexStrategySingleIndex(conjuncts, candidate.SeekCardinality);
    }

    private static double Rows(IReadOnlyList<IndexStrategyCoveringCandidate?> candidates, int position) =>
        candidates[position]?.SeekCardinality
        ?? throw new InvalidOperationException($"Index {position} has no strategy.");

    private static bool Demotes(double chosenRows, double baseRows) =>
        CheapFetches >= chosenRows
        && baseRows > CheapFetches
        && baseRows > CorrelatedExecutionModel.Handle(chosenRows * DemotionFactor);

    private static long Budget(double rows, long tablePages)
    {
        var weighted = CorrelatedExecutionModel.Handle((double)unchecked(tablePages * PagesWeight) + rows);
        return IndexStrategyPlanSeekSelection.Saturate(CorrelatedExecutionModel.Handle(weighted + RowsAllowance));
    }
}
