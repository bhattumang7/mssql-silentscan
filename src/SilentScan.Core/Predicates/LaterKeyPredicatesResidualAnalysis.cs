using SilentScan.Core.Catalog;

namespace SilentScan.Core.Predicates;

internal sealed record LaterKeyCut(
    CatalogIndex Index,
    LaterKeyPredicatesResidualCause Cause,
    string CauseColumn,
    IReadOnlyList<string> ResidualColumns);

internal sealed record TableStatementFacts(
    CatalogTable Table,
    Func<string, KeyColumnPredicate> PredicateOf,
    IReadOnlySet<string> ReferencedColumns,
    bool ReferencesEveryColumn,
    StringComparer Comparer);

internal static class LaterKeyPredicatesResidualAnalysis
{
    public static IReadOnlyList<LaterKeyCut> Analyze(TableStatementFacts facts)
    {
        var table = facts.Table;
        if (table.IsMemoryOptimized || table.PartitionSchemeName is not null || table.Indexes.Any(i => i.IsColumnstore || i.PartitionSchemeName is not null))
        {
            return [];
        }

        var usable = table.Indexes.Where(IsUsable).ToList();
        if (usable.Any(i => i.KeyColumnIsDescending.Count != i.KeyColumns.Count))
        {
            return [];
        }

        var walks = usable.ToDictionary(i => i, i => SeekPrefixWalker.Walk(Shapes(i, facts)));
        if (usable.Any(i => i.IsUnique && AllEquality(i, facts)))
        {
            return [];
        }

        var cuts = new List<LaterKeyCut>();
        foreach (var index in usable.Where(i => Covers(i, facts)))
        {
            if (CandidateFor(index, facts) is { } candidate
                && !usable.Any(other => !ReferenceEquals(other, index) && walks[other].Accepted.Count >= candidate.CounterfactualCount))
            {
                cuts.Add(candidate.Cut);
            }
        }

        return cuts;
    }

    private sealed record Candidate(LaterKeyCut Cut, int CounterfactualCount);

    private static bool IsUsable(CatalogIndex index) =>
        !index.IsFiltered && !index.IsColumnstore && !index.IsDisabled && !index.IsJsonIndex && !index.IsXmlIndex && !index.IsSpatialIndex
        && index.KeyColumns.Count > 0;

    private static List<KeyColumnShape> Shapes(CatalogIndex index, TableStatementFacts facts) =>
        [.. index.KeyColumns.Select((column, ordinal) =>
        {
            var predicate = facts.PredicateOf(column);
            return new KeyColumnShape(predicate.Class, predicate.PointCount, index.KeyColumnIsDescending[ordinal]);
        })];

    private static bool AllEquality(CatalogIndex index, TableStatementFacts facts) =>
        index.KeyColumns.All(column => facts.PredicateOf(column).Class == KeyPredicateClass.Equality);

    private static bool Covers(CatalogIndex index, TableStatementFacts facts)
    {
        if (index.IsClustered)
        {
            return true;
        }

        if (facts.ReferencesEveryColumn)
        {
            return false;
        }

        var stored = index.KeyColumns.Concat(index.IncludedColumns)
            .Concat(facts.Table.Indexes.FirstOrDefault(i => i.IsClustered && !i.IsColumnstore)?.KeyColumns ?? [])
            .ToHashSet(facts.Comparer);
        return facts.ReferencedColumns.All(stored.Contains);
    }

    private static Candidate? CandidateFor(CatalogIndex index, TableStatementFacts facts)
    {
        var shapes = Shapes(index, facts);
        var actual = SeekPrefixWalker.Walk(shapes);
        if (actual.Stop == SeekPrefixStop.OppositeDirection)
        {
            return DirectionCandidate(index, shapes, actual);
        }

        return actual.RangeOrdinal is { } range ? RangeCandidate(index, shapes, range) : null;
    }

    private static Candidate? DirectionCandidate(CatalogIndex index, List<KeyColumnShape> shapes, SeekPrefixWalk actual)
    {
        var withoutDirection = SeekPrefixWalker.Walk(shapes, honourDirection: false);
        var gained = withoutDirection.Accepted.Except(actual.Accepted).OrderBy(ordinal => ordinal).ToList();
        var lastPoint = actual.Accepted.LastOrDefault(ordinal => shapes[ordinal].Class == KeyPredicateClass.Points, -1);
        if (gained.Count == 0 || lastPoint < 0)
        {
            return null;
        }

        return new Candidate(
            new LaterKeyCut(index, LaterKeyPredicatesResidualCause.OppositeDirectionAfterPointList, index.KeyColumns[lastPoint], [.. gained.Select(ordinal => index.KeyColumns[ordinal])]),
            withoutDirection.Accepted.Count);
    }

    private static Candidate? RangeCandidate(CatalogIndex index, List<KeyColumnShape> shapes, int range)
    {
        var later = Enumerable.Range(range + 1, shapes.Count - range - 1)
            .Where(ordinal => shapes[ordinal].Class is KeyPredicateClass.Equality or KeyPredicateClass.Points)
            .ToList();
        if (later.Count == 0)
        {
            return null;
        }

        var reordered = new List<KeyColumnShape>(shapes);
        reordered.RemoveAt(later[0]);
        reordered.Insert(range, shapes[later[0]]);
        var rewritten = SeekPrefixWalker.Walk(reordered);
        if (!rewritten.Accepted.Contains(range))
        {
            return null;
        }

        return new Candidate(
            new LaterKeyCut(index, LaterKeyPredicatesResidualCause.PredicateAfterRangeColumn, index.KeyColumns[range], [.. later.Select(ordinal => index.KeyColumns[ordinal])]),
            rewritten.Accepted.Count);
    }
}
