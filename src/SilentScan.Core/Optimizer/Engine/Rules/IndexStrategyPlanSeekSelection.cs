using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategySeekSelectionRequest(
    long Budget,
    IReadOnlySet<int>? ClusteredSeekConjuncts,
    IReadOnlyList<int> Candidates,
    ColRefSet UncoveredColumns);

public sealed record IndexStrategySeekSelection(
    IReadOnlyList<int> Candidates,
    int Count,
    long Budget,
    ColRefSet UncoveredColumns)
{
    public long TotalCost { get; init; }
}

public static class IndexStrategyPlanSeekSelection
{
    private const double CheapSeekRows = 64.0;
    private const double BroadSeekFraction = 0.25;
    private const int FractionCompatibilityLevel = 130;
    private const byte SingleIndexTableFlag = 2;
    private const byte PreferredTypeBit = 1;
    private const long ChosenPenalty = 2;

    private sealed record Contender(
        int Position,
        long Cost,
        long Rows,
        bool Cheap,
        bool Preferred,
        SortedSet<int> Conjuncts,
        SortedSet<int> Seek,
        ColRefSet Uncovered);

    public static IndexStrategySeekSelection Select(
        IndexStrategySelectionInput input,
        IndexStrategySeekSelectionRequest request)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(request);

        var order = request.Candidates.ToArray();
        var chosen = new SortedSet<int>();
        var uncovered = request.UncoveredColumns;
        var budget = request.Budget;
        var total = 0L;
        var count = 0;
        var singleIndex = (input.TableFlagsD2 & SingleIndexTableFlag) != 0;
        while (count < order.Length && count < input.SizeLimit)
        {
            var best = Start(input, request, budget, count);
            var found = -1;
            for (var i = count; i < order.Length; i++)
            {
                var position = order[i];
                if (input.Candidates[position] is not { IsUsable: true } candidate
                    || !Useful(input, candidate, position, uncovered, chosen))
                {
                    continue;
                }

                var contender = Weigh(input, candidate, position, uncovered, chosen, count);
                if (Beats(contender, best, found < 0 && singleIndex))
                {
                    best = contender;
                    found = i;
                }
            }

            if (found < 0)
            {
                break;
            }

            (order[found], order[count]) = (order[count], order[found]);
            total = unchecked(total + best.Cost);
            budget = best.Rows;
            chosen = best.Conjuncts;
            uncovered = best.Uncovered;
            count++;
            if (singleIndex || unchecked(budget + total) == 1)
            {
                break;
            }
        }

        return new IndexStrategySeekSelection(order, count, budget, uncovered) { TotalCost = total };
    }

    private static Contender Start(
        IndexStrategySelectionInput input,
        IndexStrategySeekSelectionRequest request,
        long budget,
        int count)
    {
        var all = new SortedSet<int>(Enumerable.Range(0, input.ConjunctCount));
        var seek = count == 0 && request.ClusteredSeekConjuncts is { } clustered
            ? new SortedSet<int>(clustered)
            : new SortedSet<int>(all);
        return new Contender(-1, 0, budget, false, false, all, seek, ColRefSet.Empty);
    }

    private static bool Useful(
        IndexStrategySelectionInput input,
        IndexStrategyCoveringCandidate candidate,
        int position,
        ColRefSet uncovered,
        SortedSet<int> chosen)
    {
        var index = input.Indexes[position];
        var covers = uncovered.IsSubsetOf(candidate.Provides);
        if (input.AlignedCoveringOnly && (!index.PartitionsAlignedWithBase || !covers))
        {
            return false;
        }

        var useful = input.RequiresOrder
            || candidate.SeekConjuncts is { } seek && !seek.All(chosen.Contains)
            || candidate.ResidualConjuncts is { } residual && !residual.All(chosen.Contains)
            || covers
            || candidate.CoveredConjuncts is { } covered && !covered.All(chosen.Contains);

        if (input.CompatibilityLevel >= FractionCompatibilityLevel
            && index.IndexId != 0
            && index.StorageAnswersVirtual8
            && (input.TableFlagsD2 & SingleIndexTableFlag) != 0)
        {
            return useful && (input.RequiresOrder || BroadSeekFraction > candidate.SelectivityFraction);
        }

        return useful;
    }

    private static Contender Weigh(
        IndexStrategySelectionInput input,
        IndexStrategyCoveringCandidate candidate,
        int position,
        ColRefSet uncovered,
        SortedSet<int> chosen,
        int count)
    {
        var seek = new SortedSet<int>(candidate.SeekConjuncts ?? Enumerable.Empty<int>());
        var conjuncts = new SortedSet<int>(chosen);
        conjuncts.UnionWith(seek);
        conjuncts.UnionWith(candidate.ResidualConjuncts ?? Enumerable.Empty<int>());
        var remaining = uncovered.Except(candidate.Provides);
        var cost = candidate.Cost == 0 ? 1 : candidate.Cost;
        if (count > 0)
        {
            cost = unchecked(cost + ChosenPenalty);
        }

        var rows = 0L;
        if (!remaining.IsEmpty || !Enumerable.Range(0, input.ConjunctCount).All(conjuncts.Contains))
        {
            rows = Saturate(input.AppliedRows(conjuncts, position));
        }

        return new Contender(
            position,
            cost,
            rows,
            candidate.SeekCardinality <= CheapSeekRows,
            (input.Indexes[position].TypeBits & PreferredTypeBit) != 0,
            conjuncts,
            seek,
            remaining);
    }

    private static bool Beats(Contender candidate, Contender best, bool takesFirst)
    {
        var total = unchecked(candidate.Cost + candidate.Rows);
        var bestTotal = unchecked(best.Cost + best.Rows);
        var better = candidate.Cheap && !best.Cheap || total < bestTotal || takesFirst;
        if (total != bestTotal)
        {
            return better;
        }

        if (!best.Seek.SetEquals(candidate.Seek))
        {
            if (best.Seek.IsSubsetOf(candidate.Seek))
            {
                return true;
            }

            if (candidate.Seek.IsSubsetOf(best.Seek) || !candidate.Preferred || best.Preferred)
            {
                return better;
            }

            return candidate.Cheap || !best.Cheap || better;
        }

        if (candidate.Preferred && !best.Preferred && (candidate.Cheap || !best.Cheap))
        {
            return true;
        }

        if (!best.Conjuncts.SetEquals(candidate.Conjuncts))
        {
            return best.Conjuncts.IsSubsetOf(candidate.Conjuncts) || better;
        }

        if (!candidate.Uncovered.IsSubsetOf(best.Uncovered))
        {
            return better;
        }

        return !best.Uncovered.IsSubsetOf(candidate.Uncovered) || better;
    }

    internal static long Saturate(double value)
    {
        if (double.IsNaN(value))
        {
            return 0;
        }

        if (value >= 9223372036854775808.0)
        {
            return long.MaxValue;
        }

        return value <= -9223372036854775808.0 ? long.MinValue : (long)value;
    }
}
