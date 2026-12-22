using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyOptimalInput(
    IndexStrategySelectionInput Selection,
    IReadOnlyList<bool> DisjunctionConjuncts,
    IReadOnlyList<bool> OrderedIndexes,
    int ContextKind,
    bool RequiresOrderProvider,
    bool ClusteredColumnstoreTable,
    bool KeepsDominatedIndexes,
    bool PermitsHekatonHeap)
{
    public bool HasOutputRemap { get; init; }

    public Func<int, uint>? StorageRank { get; init; }

    public Func<long, bool>? FilteredStrategyWorthwhile { get; init; }
}

public static class IndexStrategyPlanOptimal
{
    private const double SingleRow = 1.0;
    private const double BroadSeekFraction = 0.25;
    private const int FractionCompatibilityLevel = 130;
    private const byte SingleIndexTableFlag = 2;
    private const byte PreferredTypeBit = 1;
    private const byte ColumnstoreTypeBit = 2;
    private const byte ClusteredColumnstoreTypeBits = 6;
    private const int FirstOverridingKind = 3;
    private const int LastOverridingKind = 5;

    public static IndexStrategySelection? Find(IndexStrategyOptimalInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var selection = input.Selection;
        var single = SingleRowIndex(selection);
        if (single >= 0)
        {
            return Chosen(selection, single);
        }

        var anyOrder = false;
        if (selection.ConjunctCount == 0
            && !input.HasOutputRemap
            && selection.RequiresOrder
            && !selection.Candidates.Any(static candidate => candidate is not null && (candidate.Flags & 1) != 0))
        {
            if (input.RequiresOrderProvider)
            {
                return null;
            }

            anyOrder = true;
        }

        for (var position = selection.Indexes.Count - 1; position >= 0; position--)
        {
            if (selection.Candidates[position] is not { } candidate || !anyOrder && (candidate.Flags & 1) == 0)
            {
                continue;
            }

            var covers = selection.RequiredColumns.IsSubsetOf(candidate.Provides);
            if (!Admits(input, candidate, position, covers))
            {
                continue;
            }

            var dominated = Enumerable.Range(0, selection.Indexes.Count)
                .Any(other => other != position && Dominates(input, other, position, covers));
            if (input.FilteredStrategyWorthwhile is { } worthwhile && worthwhile(candidate.Cost))
            {
                return null;
            }

            if (!dominated)
            {
                return Chosen(selection, position);
            }
        }

        return null;
    }

    private static IndexStrategySelection Chosen(IndexStrategySelectionInput selection, int position) =>
        new([position], 1, 0, selection.BasePosition, selection.OffersBase) { IsOptimal = true };

    private static int SingleRowIndex(IndexStrategySelectionInput selection)
    {
        var found = -1;
        for (var i = 0; i < selection.Indexes.Count; i++)
        {
            if (selection.Candidates[i] is not { } candidate || !(SingleRow >= candidate.TableRows))
            {
                continue;
            }

            found = i;
            var accepted = (selection.TableFlagsD2 & SingleIndexTableFlag) != 0
                ? (selection.Indexes[i].TypeBits & PreferredTypeBit) != 0
                : selection.RequiredColumns.IsSubsetOf(candidate.Provides);
            if (accepted)
            {
                break;
            }
        }

        return found;
    }

    private static bool OverridingKind(IndexStrategyOptimalInput input) =>
        input.ContextKind is >= FirstOverridingKind and <= LastOverridingKind;

    private static bool Admits(
        IndexStrategyOptimalInput input,
        IndexStrategyCoveringCandidate candidate,
        int position,
        bool covers)
    {
        var selection = input.Selection;
        if (!(input.RequiresOrderProvider && selection.RequiresOrder))
        {
            if (!covers && !(OverridingKind(input) && input.ClusteredColumnstoreTable && input.KeepsDominatedIndexes))
            {
                return false;
            }

            var singleDisjunction = candidate.SeekConjuncts is not null
                && selection.ConjunctCount == 1
                && input.DisjunctionConjuncts[0];
            if (!singleDisjunction && input.DisjunctionConjuncts.Take(selection.ConjunctCount).Any(static disjunction => disjunction))
            {
                return false;
            }
        }

        return !(selection.CompatibilityLevel >= FractionCompatibilityLevel
            && (selection.TableFlagsD2 & SingleIndexTableFlag) != 0
            && input.OrderedIndexes[position]
            && candidate.SelectivityFraction > BroadSeekFraction
            && input.PermitsHekatonHeap);
    }

    private static bool Dominates(IndexStrategyOptimalInput input, int other, int position, bool covers)
    {
        var selection = input.Selection;
        var candidate = selection.Candidates[position]!;
        if (selection.Candidates[other] is not { } rival
            || input.RequiresOrderProvider && (rival.Flags & 1) == 0)
        {
            return false;
        }

        var rivalCovers = selection.RequiredColumns.IsSubsetOf(rival.Provides);
        if (covers && selection.ConjunctCount == 0 && !rivalCovers)
        {
            return false;
        }

        var type = selection.Indexes[other].TypeBits;
        var overridden = OverridingKind(input)
            && (type & ClusteredColumnstoreTypeBits) == ClusteredColumnstoreTypeBits
            && input.KeepsDominatedIndexes;
        if (rival.Cost < candidate.Cost && !overridden)
        {
            return true;
        }

        var seek = candidate.SeekConjuncts;
        var rivalSeek = rival.SeekConjuncts;
        if (rivalSeek is not null && (seek is null || !rivalSeek.All(seek.Contains)))
        {
            return true;
        }

        if (!covers && rivalCovers && !overridden)
        {
            return true;
        }

        if ((selection.TableFlagsD2 & SingleIndexTableFlag) == 0)
        {
            return false;
        }

        if (seek is null && ((type & ColumnstoreTypeBit) != 0 || selection.Indexes[other].IndexId == 0))
        {
            return true;
        }

        if (input.OrderedIndexes[position] && (type & PreferredTypeBit) != 0)
        {
            var same = seek is null ? rivalSeek is null : rivalSeek is not null && rivalSeek.SetEquals(seek);
            if (same || selection.CompatibilityLevel < FractionCompatibilityLevel)
            {
                return true;
            }
        }

        if (seek is not null
            || (selection.Indexes[position].TypeBits & PreferredTypeBit) == 0
            || (type & PreferredTypeBit) == 0)
        {
            return false;
        }

        var rank = input.StorageRank
            ?? throw new NotSupportedException("The storage descriptor of the indexes is not available.");
        return rank(position) > rank(other);
    }
}
