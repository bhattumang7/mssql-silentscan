namespace SilentScan.Core.Catalog;

internal enum KeyPredicateClass
{
    None,
    Equality,
    Points,
    Range,
    Unclassified,
}

internal enum SeekPrefixStop
{
    KeyColumnsExhausted,
    NoSeekablePredicate,
    UnclassifiedPredicate,
    OppositeDirection,
    PointProductAboveCap,
}

internal readonly record struct KeyColumnPredicate(KeyPredicateClass Class, int PointCount, bool IsDynamicRange = false);

internal readonly record struct KeyColumnShape(KeyPredicateClass Class, int PointCount, bool Descending);

internal sealed record SeekPrefixWalk(IReadOnlyList<int> Accepted, int? RangeOrdinal, SeekPrefixStop Stop, int StopOrdinal);

internal static class SeekPrefixWalker
{
    public const int PointProductCap = 64;

    private static readonly KeyColumnPredicate BoundColumn = new(KeyPredicateClass.Equality, 1);

    public static bool IsSeekStructure(CatalogIndex index) => IsSeekStructure(index, admitFiltered: false);

    public static bool IsSeekStructure(CatalogIndex index, bool admitFiltered) =>
        (admitFiltered || !index.IsFiltered) && !index.IsColumnstore && !index.IsDisabled && !index.IsJsonIndex && !index.IsXmlIndex && !index.IsSpatialIndex && !index.IsVectorIndex
        && index.KeyColumns.Count > 0;

    public static List<KeyColumnShape> Shapes(CatalogIndex index, Func<string, KeyColumnPredicate> predicateOf) =>
        [.. index.KeyColumns.Select((column, ordinal) =>
        {
            var predicate = predicateOf(column);
            return new KeyColumnShape(predicate.Class, predicate.PointCount, ordinal < index.KeyColumnIsDescending.Count && index.KeyColumnIsDescending[ordinal]);
        })];

    public static SeekPrefixWalk Walk(CatalogIndex index, Func<string, KeyColumnPredicate> predicateOf, bool honourDirection = true, int pointProductCap = PointProductCap)
    {
        if (!index.IsHash)
        {
            return Walk(Shapes(index, predicateOf), honourDirection, pointProductCap);
        }

        var walk = Walk(Shapes(index, predicateOf), honourDirection: false, pointProductCap);
        return walk.Accepted.Count == index.KeyColumns.Count
            && walk.RangeOrdinal is null
            && !index.KeyColumns.Any(column => predicateOf(column).IsDynamicRange)
            ? walk
            : new SeekPrefixWalk([], null, SeekPrefixStop.NoSeekablePredicate, 0);
    }

    public static SeekPrefixWalk Walk(IReadOnlyList<KeyColumnShape> keys, bool honourDirection = true, int pointProductCap = PointProductCap)
    {
        var accepted = new List<int>();
        var product = 1;
        bool? lastPointDirection = null;

        for (var ordinal = 0; ordinal < keys.Count; ordinal++)
        {
            var key = keys[ordinal];
            if (honourDirection && product > 1 && key.Descending != lastPointDirection)
            {
                return new SeekPrefixWalk(accepted, null, SeekPrefixStop.OppositeDirection, ordinal);
            }

            if (key.Class == KeyPredicateClass.Points)
            {
                product *= key.PointCount;
                if (product > pointProductCap)
                {
                    return new SeekPrefixWalk(accepted, null, SeekPrefixStop.PointProductAboveCap, ordinal);
                }

                lastPointDirection = key.Descending;
            }
            else if (key.Class != KeyPredicateClass.Equality)
            {
                return EndOfPrefix(accepted, ordinal, key.Class);
            }

            accepted.Add(ordinal);
        }

        return new SeekPrefixWalk(accepted, null, SeekPrefixStop.KeyColumnsExhausted, keys.Count);
    }

    public static SeekPrefixWalk WalkBound(CatalogIndex index, Func<string, bool> isBound) =>
        Walk(index, column => isBound(column) ? BoundColumn : default);

    public static bool Seeks(CatalogIndex index, Func<string, bool> isBound, bool admitFiltered = false) =>
        IsSeekStructure(index, admitFiltered) && WalkBound(index, isBound).Accepted.Count > 0;

    public static bool Seeks(CatalogIndex index, string column, StringComparer comparer, bool admitFiltered = false) =>
        Seeks(index, candidate => comparer.Equals(candidate, column), admitFiltered);

    public static bool SeeksEveryKey(CatalogIndex index, Func<string, bool> isBound) =>
        IsSeekStructure(index) && WalkBound(index, isBound).Accepted.Count == index.KeyColumns.Count;

    public static CatalogIndex? IndexSeekingOn(IEnumerable<CatalogIndex> indexes, string column, StringComparer comparer) =>
        indexes.FirstOrDefault(index => Seeks(index, column, comparer));

    private static SeekPrefixWalk EndOfPrefix(List<int> accepted, int ordinal, KeyPredicateClass endingClass) =>
        endingClass switch
        {
            KeyPredicateClass.Range => new SeekPrefixWalk([.. accepted, ordinal], ordinal, SeekPrefixStop.NoSeekablePredicate, ordinal + 1),
            KeyPredicateClass.Unclassified => new SeekPrefixWalk(accepted, null, SeekPrefixStop.UnclassifiedPredicate, ordinal),
            _ => new SeekPrefixWalk(accepted, null, SeekPrefixStop.NoSeekablePredicate, ordinal),
        };
}
