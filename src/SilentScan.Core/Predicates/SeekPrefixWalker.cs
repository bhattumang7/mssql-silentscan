namespace SilentScan.Core.Predicates;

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

internal readonly record struct KeyColumnShape(KeyPredicateClass Class, int PointCount, bool Descending);

internal sealed record SeekPrefixWalk(IReadOnlyList<int> Accepted, int? RangeOrdinal, SeekPrefixStop Stop, int StopOrdinal);

internal static class SeekPrefixWalker
{
    public const int PointProductCap = 64;

    public static SeekPrefixWalk Walk(IReadOnlyList<KeyColumnShape> keys, bool honourDirection = true)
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
                if (product > PointProductCap)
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

    private static SeekPrefixWalk EndOfPrefix(List<int> accepted, int ordinal, KeyPredicateClass endingClass) =>
        endingClass switch
        {
            KeyPredicateClass.Range => new SeekPrefixWalk([.. accepted, ordinal], ordinal, SeekPrefixStop.NoSeekablePredicate, ordinal + 1),
            KeyPredicateClass.Unclassified => new SeekPrefixWalk(accepted, null, SeekPrefixStop.UnclassifiedPredicate, ordinal),
            _ => new SeekPrefixWalk(accepted, null, SeekPrefixStop.NoSeekablePredicate, ordinal),
        };
}
