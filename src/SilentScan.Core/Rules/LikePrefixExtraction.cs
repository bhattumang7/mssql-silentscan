using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Rules;

internal enum LikeRangeOutcome
{
    NoRange,
    Range,
    Undecided,
}

internal static class LikePrefixExtraction
{
    private const char SetOpening = '[';

    private const char SetClosing = ']';

    private const char Negation = '^';

    private const char RangeOperator = '-';

    private const string Wildcards = "%_[";

    private const int SetLookahead = 2;

    private const int RangeOperatorMinimumCount = 2;

    public static Func<char, bool?> RegularityOf(SqlType? columnType)
    {
        var universal = columnType is { Collation: { } collation } && (collation.IsBinary || (collation.IsSqlFamily && columnType.IsNonUnicodeString));
        return character => universal || char.IsAsciiLetterOrDigit(character) ? true : null;
    }

    public static LikeRangeOutcome Extract(string pattern, bool complete, char? escape, Func<char, bool?> isRegular)
    {
        var walk = new Walk(pattern, complete, escape, isRegular);
        var outcome = walk.HasWildcard() ? walk.Prefix() : LikeRangeOutcome.Range;
        return outcome == LikeRangeOutcome.NoRange && walk.RanOutOfKnownText ? LikeRangeOutcome.Undecided : outcome;
    }

    private sealed class Walk(string pattern, bool complete, char? escape, Func<char, bool?> isRegular)
    {
        public bool RanOutOfKnownText { get; private set; }

        public bool HasWildcard()
        {
            var index = 0;
            while (index < pattern.Length)
            {
                if (IsEscape(index))
                {
                    index += 2;
                }
                else if (Wildcards.Contains(pattern[index], StringComparison.Ordinal))
                {
                    return true;
                }
                else
                {
                    index++;
                }
            }

            RanOutOfKnownText |= !complete;
            return !complete;
        }

        public LikeRangeOutcome Prefix()
        {
            var length = 0;
            var index = 0;
            while (Has(index))
            {
                var current = pattern[index];
                if (IsEscape(index))
                {
                    index++;
                    if (!Has(index))
                    {
                        break;
                    }
                }
                else if (current is '%' or '_')
                {
                    break;
                }
                else if (current == SetOpening)
                {
                    if (length > 0)
                    {
                        return LikeRangeOutcome.Range;
                    }

                    return ReadSetAtStart();
                }

                length++;
                index++;
            }

            return length > 0 ? LikeRangeOutcome.Range : LikeRangeOutcome.NoRange;
        }

        private LikeRangeOutcome ReadSetAtStart()
        {
            if (SingleMember() is { } single)
            {
                return isRegular(single) switch
                {
                    true => LikeRangeOutcome.Range,
                    false => LikeRangeOutcome.NoRange,
                    null => LikeRangeOutcome.Undecided,
                };
            }

            return MultipleMembers();
        }

        private char? SingleMember()
        {
            var member = 1;
            if (!Has(member))
            {
                return null;
            }

            if (IsEscape(member))
            {
                member++;
            }

            var closing = member + 1;
            if (!Has(member) || !Has(closing))
            {
                return null;
            }

            if (IsEscape(closing))
            {
                return null;
            }

            return pattern[closing] == SetClosing ? pattern[member] : null;
        }

        private LikeRangeOutcome MultipleMembers()
        {
            if (!Has(SetLookahead))
            {
                return LikeRangeOutcome.NoRange;
            }

            var first = IsEscape(1) ? 2 : 1;
            if ((!IsEscape(1) && pattern[first] == Negation) || isRegular(pattern[first]) == false)
            {
                return LikeRangeOutcome.NoRange;
            }

            return RemainingMembers(first, isRegular(pattern[first]) is null);
        }

        private LikeRangeOutcome RemainingMembers(int position, bool unknownRegularity)
        {
            var count = 1;
            while (NextMember(position) is var (next, escaped))
            {
                if (!escaped && pattern[next] == SetClosing)
                {
                    return unknownRegularity ? LikeRangeOutcome.Undecided : LikeRangeOutcome.Range;
                }

                count++;
                position = next;
                if (!escaped && IsRangeOperator(next, count))
                {
                    count = -1;
                    continue;
                }

                var regular = isRegular(pattern[next]);
                if (regular == false)
                {
                    break;
                }

                unknownRegularity |= regular is null;
            }

            return LikeRangeOutcome.NoRange;
        }

        private (int Index, bool Escaped)? NextMember(int position)
        {
            var next = position + 1;
            if (!Has(next))
            {
                return null;
            }

            if (!IsEscape(next))
            {
                return (next, false);
            }

            return Has(next + 1) ? (next + 1, true) : null;
        }

        private bool IsRangeOperator(int index, int count)
        {
            if (pattern[index] != RangeOperator || count < RangeOperatorMinimumCount || !Has(index + 1))
            {
                return false;
            }

            var upper = index + 1;
            if (IsEscape(upper))
            {
                upper++;
                return Has(upper);
            }

            return pattern[upper] != SetClosing;
        }

        private bool IsEscape(int index) => escape is { } marker && Has(index) && pattern[index] == marker;

        private bool Has(int index)
        {
            if (index < pattern.Length)
            {
                return true;
            }

            RanOutOfKnownText |= !complete;
            return false;
        }
    }
}
