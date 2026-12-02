namespace SilentScan.Core.Rules;

internal readonly record struct LikeRange(char Low, char High);

internal sealed record LikeSet(IReadOnlyList<LikeRange> Ranges, bool ListsNonAsciiCharacters);

internal static class LikePatternSets
{
    private const char SetOpening = '[';

    private const char SetClosing = ']';

    private const char Negation = '^';

    private const char RangeOperator = '-';

    private const string AnyString = "%";

    public const string EmptyNegatedSet = "[^]";

    public static bool HoldsEmptyNegatedSet(string pattern)
    {
        var index = 0;
        while (index < pattern.Length)
        {
            if (pattern[index] != SetOpening)
            {
                index++;
                continue;
            }

            if (string.CompareOrdinal(pattern, index, EmptyNegatedSet, 0, EmptyNegatedSet.Length) == 0
                && pattern.IndexOf(SetClosing, index + EmptyNegatedSet.Length) < 0)
            {
                return !pattern.StartsWith(EmptyNegatedSet + AnyString, StringComparison.Ordinal);
            }

            var firstMember = index + (index + 1 < pattern.Length && pattern[index + 1] == Negation ? 2 : 1);
            var close = pattern.IndexOf(SetClosing, Math.Min(firstMember + 1, pattern.Length));
            if (close < 0)
            {
                return false;
            }

            index = close + 1;
        }

        return false;
    }

    public static IReadOnlyList<LikeSet>? OfAPatternThatCanMatch(string pattern, char? escape, bool singleByteSqlCollation)
    {
        var sets = new List<LikeSet>();
        var index = 0;
        while (index < pattern.Length)
        {
            if (pattern[index] == escape)
            {
                if (index + 1 == pattern.Length)
                {
                    return null;
                }

                index += 2;
            }
            else if (pattern[index] == SetOpening)
            {
                if (ReadSet(pattern, index + 1, escape, singleByteSqlCollation) is not var (set, afterSet))
                {
                    return null;
                }

                sets.Add(set);
                index = afterSet;
            }
            else
            {
                index++;
            }
        }

        return sets;
    }

    private static (LikeSet Set, int After)? ReadSet(string pattern, int index, char? escape, bool singleByteSqlCollation)
    {
        var negated = index < pattern.Length && pattern[index] == Negation && escape != Negation;
        if (negated)
        {
            index++;
        }

        var firstMember = index;
        var ranges = new List<LikeRange>();
        var listsNonAscii = false;
        var plainMemberSeen = false;
        while (index < pattern.Length && !ClosesSet(pattern, index, escape))
        {
            if (MemberAt(pattern, index, escape) is not var (member, afterMember))
            {
                return null;
            }

            plainMemberSeen |= pattern[index] != escape;
            listsNonAscii |= !char.IsAscii(member);
            index = afterMember;
            if (!(plainMemberSeen || singleByteSqlCollation) || !HasUpperBound(pattern, index, escape))
            {
                continue;
            }

            if (MemberAt(pattern, index + 1, escape) is not var (upper, afterUpper))
            {
                return null;
            }

            ranges.Add(new LikeRange(member, upper));
            listsNonAscii |= !char.IsAscii(upper);
            index = afterUpper;
        }

        var closed = index < pattern.Length;
        var emptySet = !negated && index == firstMember;
        return emptySet || IsRejectedAsUnclosed(closed, singleByteSqlCollation)
            ? null
            : (new LikeSet(ranges, listsNonAscii), Math.Min(index + 1, pattern.Length));
    }

    private static bool IsRejectedAsUnclosed(bool closed, bool singleByteSqlCollation) => !closed && singleByteSqlCollation;

    private static bool ClosesSet(string pattern, int index, char? escape) => pattern[index] == SetClosing && escape != SetClosing;

    private static bool HasUpperBound(string pattern, int index, char? escape) =>
        escape != RangeOperator && index + 1 < pattern.Length && pattern[index] == RangeOperator && !ClosesSet(pattern, index + 1, escape);

    private static (char Member, int After)? MemberAt(string pattern, int index, char? escape)
    {
        if (pattern[index] != escape)
        {
            return (pattern[index], index + 1);
        }

        return index + 1 < pattern.Length ? (pattern[index + 1], index + 2) : null;
    }
}
