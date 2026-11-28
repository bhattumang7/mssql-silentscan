namespace SilentScan.Core.Predicates;

internal static class RegexCaptureGroups
{
    public static int Count(string pattern)
    {
        var groupCount = 0;
        var i = 0;

        while (i < pattern.Length)
        {
            switch (pattern[i])
            {
                case '\\':
                    i = SkipEscape(pattern, i);
                    break;

                case '[':
                    i = SkipCharacterClass(pattern, i);
                    break;

                case '(':
                    groupCount += IsCapturing(pattern.AsSpan(i + 1)) ? 1 : 0;
                    i++;
                    break;

                default:
                    i++;
                    break;
            }
        }

        return groupCount;
    }

    private static bool IsCapturing(ReadOnlySpan<char> afterParenthesis) =>
        !afterParenthesis.StartsWith("?") || afterParenthesis.StartsWith("?P<");

    private static int SkipEscape(string pattern, int backslashIndex)
    {
        if (backslashIndex + 1 >= pattern.Length || pattern[backslashIndex + 1] != 'Q')
        {
            return backslashIndex + 2;
        }

        var end = pattern.IndexOf(@"\E", backslashIndex + 2, StringComparison.Ordinal);
        return end < 0 ? pattern.Length : end + 2;
    }

    private static int SkipCharacterClass(string pattern, int openIndex)
    {
        var i = openIndex + 1;
        if (i < pattern.Length && pattern[i] == '^')
        {
            i++;
        }

        if (i < pattern.Length && pattern[i] == ']')
        {
            i++;
        }

        while (i < pattern.Length && pattern[i] != ']')
        {
            if (pattern.AsSpan(i).StartsWith("[:") && pattern.IndexOf(":]", i + 2, StringComparison.Ordinal) is var end and >= 0)
            {
                i = end + 2;
            }
            else
            {
                i += pattern[i] == '\\' ? 2 : 1;
            }
        }

        return i + 1;
    }
}
