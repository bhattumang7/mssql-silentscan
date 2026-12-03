namespace SilentScan.Core.Predicates;

internal enum RegexSeekStop
{
    End,
    Quantifier,
    Class,
}

internal sealed record RegexSeekRange(IReadOnlyList<(char Character, bool Alphanumeric)> Atoms, RegexSeekStop Stop, int StopIndex)
{
    public string Run => new([.. Atoms.Select(atom => atom.Character)]);

    public bool RunIsAlphanumeric => Atoms.All(atom => atom.Alphanumeric);

    public string LeadingAlphanumerics(int atomCount) =>
        new([.. Atoms.Take(atomCount).TakeWhile(atom => atom.Alphanumeric).Select(atom => atom.Character)]);
}

internal static class RegexSeekPrefix
{
    private const string StoppingMetacharacters = "$.()|^]}-";

    private const string EscapesWithoutALiteralRange = "abdfnprstvwxzABCDEPQSW";

    private const int MaximumCountDigits = 9;

    private const int RepeatOverflowTolerance = 2;

    public static bool CanBeDerived(string pattern) =>
        Derive(pattern) is { } range
        && (range.Stop != RegexSeekStop.Class || RangeSurvivesFromClass(pattern, range.StopIndex, range.Atoms.Count));

    private static bool RangeSurvivesFromClass(string pattern, int index, int literals)
    {
        var buffered = literals;
        while (index < pattern.Length)
        {
            if (IsSingleCharacterClass(pattern, index))
            {
                if (buffered > 0 && !char.IsAsciiLetterOrDigit(pattern[index + 1]))
                {
                    return true;
                }

                buffered++;
                index += 3;
            }
            else if (pattern[index] == '[')
            {
                return !OpensNestedBracket(pattern, index) && (!IsNegatedClass(pattern, index) || buffered > 0);
            }
            else if (LiteralWidth(pattern, index) is { } width)
            {
                literals++;
                buffered++;
                index += width;
            }
            else
            {
                return QuantifierLeavesARange(pattern, index, literals, buffered);
            }
        }

        return buffered > 0;
    }

    private static bool IsSingleCharacterClass(string pattern, int open) =>
        pattern[open] == '[' && open + 2 < pattern.Length && pattern[open + 2] == ']' && pattern[open + 1] is not ('^' or '\\');

    private static int? LiteralWidth(string pattern, int index)
    {
        if (pattern[index] == '\\')
        {
            return index + 1 < pattern.Length && !EscapesWithoutALiteralRange.Contains(pattern[index + 1], StringComparison.Ordinal) ? 2 : null;
        }

        return pattern[index] is '*' or '?' or '{' or '+' || StoppingMetacharacters.Contains(pattern[index], StringComparison.Ordinal) ? null : 1;
    }

    private static bool QuantifierLeavesARange(string pattern, int index, int literals, int buffered) =>
        pattern[index] switch
        {
            '*' or '?' => literals > 0 && buffered > 1,
            '+' => buffered > 0,
            '{' => !RepeatsPastThePattern(pattern, index, literals) && (buffered > 1 || !MayRepeatZeroTimes(pattern, index)),
            _ => false,
        };

    public static RegexSeekRange? Derive(string pattern)
    {
        if (pattern.Length == 0 || pattern[0] != '^')
        {
            return null;
        }

        List<(char Character, bool Alphanumeric)> atoms = [];
        var i = 1;
        while (i < pattern.Length)
        {
            var width = 1;
            switch (pattern[i])
            {
                case '[':
                    return RangeAtClass(pattern, atoms, i);
                case '\\' when i + 1 < pattern.Length && !EscapesWithoutALiteralRange.Contains(pattern[i + 1], StringComparison.Ordinal):
                    atoms.Add((pattern[i + 1], false));
                    width = 2;
                    break;
                case '\\':
                    return null;
                case '*' or '?' or '{' or '+':
                    return RangeAtQuantifier(pattern, atoms, i);
                case var other when StoppingMetacharacters.Contains(other, StringComparison.Ordinal):
                    return null;
                default:
                    atoms.Add((pattern[i], char.IsAsciiLetterOrDigit(pattern[i])));
                    break;
            }

            i += width;
        }

        return atoms.Count > 0 ? new RegexSeekRange(atoms, RegexSeekStop.End, pattern.Length) : null;
    }

    private static RegexSeekRange? RangeAtClass(string pattern, List<(char Character, bool Alphanumeric)> atoms, int open) =>
        !OpensNestedBracket(pattern, open) && (!IsNegatedClass(pattern, open) || atoms.Count > 0)
            ? new RegexSeekRange(atoms, RegexSeekStop.Class, open)
            : null;

    private static RegexSeekRange? RangeAtQuantifier(string pattern, List<(char Character, bool Alphanumeric)> atoms, int index) =>
        atoms.Count >= AtomsBeforeQuantifier(pattern, index) && !RepeatsPastThePattern(pattern, index, atoms.Count)
            ? new RegexSeekRange(atoms, RegexSeekStop.Quantifier, index)
            : null;

    private static int AtomsBeforeQuantifier(string pattern, int index)
    {
        if (pattern[index] is '*' or '?')
        {
            return 2;
        }

        return pattern[index] == '{' && MayRepeatZeroTimes(pattern, index) ? 2 : 1;
    }

    private static bool IsNegatedClass(string pattern, int open) =>
        open + 1 < pattern.Length && pattern[open + 1] == '^';

    private static bool OpensNestedBracket(string pattern, int open) =>
        open + 2 < pattern.Length && pattern[open + 1] == '[' && pattern[open + 2] != ']';

    private static bool RepeatsPastThePattern(string pattern, int index, int literals)
    {
        if (pattern[index] != '{')
        {
            return false;
        }

        var digits = 0;
        long count = 0;
        while (index + 1 + digits < pattern.Length && char.IsAsciiDigit(pattern[index + 1 + digits]) && digits < MaximumCountDigits)
        {
            count = (count * 10) + (pattern[index + 1 + digits] - '0');
            digits++;
        }

        var added = Math.Min(count, Math.Max(0, pattern.Length - literals + 1));
        return digits > 0 && count - added >= RepeatOverflowTolerance;
    }

    private static bool MayRepeatZeroTimes(string pattern, int brace) =>
        brace + 1 < pattern.Length && pattern[brace + 1] is '0' or ',';
}
