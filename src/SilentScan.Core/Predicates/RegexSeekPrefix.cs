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

    public static bool CanBeDerived(string pattern) => Derive(pattern) is not null;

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
        !ContainsNamedClass(pattern, open) && (!IsNegatedClass(pattern, open) || atoms.Count > 0)
            ? new RegexSeekRange(atoms, RegexSeekStop.Class, open)
            : null;

    private static RegexSeekRange? RangeAtQuantifier(string pattern, List<(char Character, bool Alphanumeric)> atoms, int index) =>
        atoms.Count >= AtomsBeforeQuantifier(pattern, index)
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

    private static bool ContainsNamedClass(string pattern, int open) =>
        pattern.AsSpan(open + 1).StartsWith("[:", StringComparison.Ordinal);

    private static bool MayRepeatZeroTimes(string pattern, int brace) =>
        brace + 1 < pattern.Length && pattern[brace + 1] is '0' or ',';
}
