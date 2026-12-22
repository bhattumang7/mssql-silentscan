namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyPredicateInfo(int Kind, int Column);

public sealed record IndexStrategyInequalitySeeks(IReadOnlyCollection<int> Added, int Count);

public sealed record IndexStrategyPartitionInput(
    bool ForceSeek,
    IReadOnlySet<int> Excluded,
    IReadOnlyList<IndexStrategyPredicateInfo> Predicates,
    Func<int, bool> HasMultipleDisjointIntervals,
    Func<int, byte> ColumnReferenceClass,
    bool SeekOnInequalities,
    Func<IndexStrategyInequalitySeeks> FindInequalitySeeks);

public static class IndexStrategyPredicateSets
{
    private const int KindNeverSeekable = 1;
    private const int KindDisjunction = 8;
    private const byte UnseekableReferenceClass = 0x2f;

    public static bool ProcessPartitionIndices(
        IndexStrategyPartitionInput input,
        ISet<int>? seekPredicates,
        ISet<int> otherPredicates,
        ref int singleInequalityFound)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(otherPredicates);

        if (input.ForceSeek && !HasSeekablePredicate(input, seekPredicates))
        {
            return false;
        }

        if (!input.SeekOnInequalities)
        {
            return true;
        }

        ArgumentNullException.ThrowIfNull(seekPredicates);

        var found = input.FindInequalitySeeks();
        seekPredicates.UnionWith(found.Added);
        otherPredicates.UnionWith(found.Added);
        if (found.Count == 1 && singleInequalityFound == 0)
        {
            singleInequalityFound = 1;
        }

        return true;
    }

    public static void ConstructRedundantPredicateSet(
        IEnumerable<int>? predicates,
        IReadOnlyList<IReadOnlyList<IReadOnlySet<int>?>?> groups,
        IReadOnlySet<int> available,
        ISet<int> redundant)
    {
        ArgumentNullException.ThrowIfNull(groups);
        ArgumentNullException.ThrowIfNull(available);
        ArgumentNullException.ThrowIfNull(redundant);

        if (predicates is null)
        {
            return;
        }

        foreach (var predicate in predicates.Order())
        {
            if (predicate >= groups.Count || groups[predicate] is not { } group)
            {
                continue;
            }

            if (group.Any(set => set is not null && set.IsSubsetOf(available)))
            {
                redundant.Add(predicate);
            }
        }
    }

    private static bool HasSeekablePredicate(IndexStrategyPartitionInput input, ISet<int>? seekPredicates)
    {
        if (seekPredicates is null)
        {
            return false;
        }

        foreach (var predicate in seekPredicates.Order())
        {
            if (input.Excluded.Contains(predicate))
            {
                continue;
            }

            var info = input.Predicates[predicate];
            if (info.Kind == KindNeverSeekable)
            {
                continue;
            }

            var seekable = info.Kind == KindDisjunction
                ? input.HasMultipleDisjointIntervals(predicate)
                : input.ColumnReferenceClass(info.Column) != UnseekableReferenceClass;
            if (seekable)
            {
                return true;
            }
        }

        return false;
    }
}
