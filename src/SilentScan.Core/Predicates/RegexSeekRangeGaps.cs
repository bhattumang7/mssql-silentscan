using System.Text;
using System.Text.RegularExpressions;

namespace SilentScan.Core.Predicates;

internal static partial class RegexSeekRangeGaps
{
    public const string Alternation = "alternation";

    public const string OptionalClass = "optional-class";

    public const string CountedClass = "counted-class";

    public static string? Find(string pattern, int maxValueLength, bool paddedToLength, RangeEnd rangeEnd)
    {
        if (RegexSeekPrefix.Derive(pattern) is not { Stop: not RegexSeekStop.End } range)
        {
            return null;
        }

        var plainClass = range.Stop == RegexSeekStop.Class ? ParsePlainClass(pattern, range.StopIndex) : null;

        if (HasAlternativeOutsideRange(pattern, range, plainClass, maxValueLength, paddedToLength, rangeEnd))
        {
            return Alternation;
        }

        if (plainClass is not { } found || !range.RunIsAlphanumeric)
        {
            return null;
        }

        if (OptionalClassLeavesRange(pattern, range, found, maxValueLength, paddedToLength, rangeEnd))
        {
            return OptionalClass;
        }

        return CountedSingleClassCorruptsRange(pattern, range, found, maxValueLength, rangeEnd) ? CountedClass : null;
    }

    private static bool HasAlternativeOutsideRange(string pattern, RegexSeekRange range, PlainClass? plainClass, int maxValueLength, bool paddedToLength, RangeEnd rangeEnd)
    {
        if (LeadingBeforeAlternatives(pattern, range, plainClass) is not { } leading
            || TopLevelAlternatives(pattern, range.StopIndex) is not { Count: > 0 } alternatives)
        {
            return false;
        }

        return alternatives.Any(alternative => AlternativeLeavesRange(alternative, leading, range, plainClass, maxValueLength, paddedToLength, rangeEnd));
    }

    private static string? LeadingBeforeAlternatives(string pattern, RegexSeekRange range, PlainClass? plainClass)
    {
        if (range.Stop == RegexSeekStop.Quantifier)
        {
            if (ParseQuantifier(pattern, range.StopIndex) is not { } quantifier)
            {
                return null;
            }

            return quantifier.Minimum >= 1
                ? WithRepeats(range, quantifier.Minimum)
                : range.LeadingAlphanumerics(range.Atoms.Count - 1);
        }

        if (plainClass is null)
        {
            return RegexSeekPrefix.IsNegatedClass(pattern, range.StopIndex) ? range.LeadingAlphanumerics(range.Atoms.Count) : null;
        }

        return GivesARange(pattern, range, plainClass) ? range.LeadingAlphanumerics(range.Atoms.Count) : null;
    }

    private static string WithRepeats(RegexSeekRange range, int minimum)
    {
        var leading = range.LeadingAlphanumerics(range.Atoms.Count);
        return range.Atoms.Count > 0 && leading.Length == range.Atoms.Count && minimum is > 1 and <= LongestRepeatWorthSpelling
            ? leading + new string(leading[^1], minimum - 1)
            : leading;
    }

    private const int LongestRepeatWorthSpelling = 100;

    private static bool GivesARange(string pattern, RegexSeekRange range, PlainClass found) =>
        found.Distinct.Length > 1
        || (found.End < pattern.Length && ParseQuantifier(pattern, found.End) is { } quantifier
            && (range.Atoms.Count > 0 || quantifier.Minimum >= 1));

    private static bool AlternativeLeavesRange(string alternative, string leading, RegexSeekRange range, PlainClass? plainClass, int maxValueLength, bool paddedToLength, RangeEnd rangeEnd)
    {
        if (AlternativePattern().Match(alternative) is not { Success: true } match || (paddedToLength && match.Groups[2].Length > 0))
        {
            return false;
        }

        return Witnesses(alternative, match.Groups[1].Value, match.Groups[2].Length > 0)
            .Any(witness => witness.Length <= maxValueLength
                && (DivergesFromPrefix(witness, leading, rangeEnd) || DivergesInsideClass(witness, leading, range, plainClass, rangeEnd)));
    }

    private static IEnumerable<string> Witnesses(string alternative, string literal, bool endAnchored)
    {
        yield return literal;
        if (!endAnchored)
        {
            yield return literal + "a";
        }

        if (!alternative.StartsWith('^'))
        {
            yield return "z" + literal;
            yield return "0" + literal;
        }
    }

    private static bool DivergesFromPrefix(string witness, string prefix, RangeEnd rangeEnd)
    {
        for (var index = 0; index < Math.Min(witness.Length, prefix.Length); index++)
        {
            if (char.ToLowerInvariant(witness[index]) != char.ToLowerInvariant(prefix[index]))
            {
                var endsAtNeighbour = witness.Length == prefix.Length && index == prefix.Length - 1 && IsIncludedNextCharacter(prefix[index], witness[index], rangeEnd, true);
                return !endsAtNeighbour;
            }
        }

        return false;
    }

    private static bool DivergesInsideClass(string witness, string leading, RegexSeekRange range, PlainClass? plainClass, RangeEnd rangeEnd)
    {
        if (range.Stop != RegexSeekStop.Class || plainClass is not { } found || !range.RunIsAlphanumeric
            || witness.Length <= leading.Length
            || !witness.StartsWith(leading, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var character = witness[leading.Length];
        return SameKind(found.Body + character)
            && OutsideClassRange(found, character)
            && !(witness.Length == leading.Length + 1 && IsIncludedNextCharacter(found.Highest, character, rangeEnd, false));
    }

    private static bool OptionalClassLeavesRange(string pattern, RegexSeekRange range, PlainClass found, int maxValueLength, bool paddedToLength, RangeEnd rangeEnd)
    {
        if (found.Distinct.Length < 2 || !SameKind(found.Body) || found.End >= pattern.Length
            || ParseQuantifier(pattern, found.End) is not { Minimum: 0 } quantifier)
        {
            return false;
        }

        if (FirstBranchFrom(pattern, quantifier.End) is not { } branch
            || LiteralTail().Match(branch) is not { Success: true } match || (paddedToLength && match.Groups[2].Length > 0))
        {
            return false;
        }

        var literal = match.Groups[1].Value;
        var tail = literal.Length > 0 && match.Groups[2].Length == 0 ? literal + "a" : literal;
        if (range.Run.Length + tail.Length > maxValueLength)
        {
            return false;
        }

        if (tail.Length == 0)
        {
            return true;
        }

        return SameKind(found.Body + tail[0])
            && OutsideClassRange(found, tail[0])
            && !(tail.Length == 1 && IsIncludedNextCharacter(found.Highest, tail[0], rangeEnd, false));
    }

    private static bool CountedSingleClassCorruptsRange(string pattern, RegexSeekRange range, PlainClass found, int maxValueLength, RangeEnd rangeEnd)
    {
        if (found.Body.Length != 1 || found.End >= pattern.Length || pattern[found.End] != '{'
            || ParseQuantifier(pattern, found.End) is not { Minimum: >= 2 } quantifier
            || !DiffersFromTheRunBefore(range, found.Body[0]))
        {
            return false;
        }

        if (FirstBranchFrom(pattern, quantifier.End) is not { } branch)
        {
            return false;
        }

        if (!branch.EndsWith('$'))
        {
            return AlphanumericTail().IsMatch(branch)
                && range.Run.Length + quantifier.Minimum + branch.Length + 1 <= maxValueLength;
        }

        var tail = branch[..^1];
        var endReachesOneCharacterFurther = rangeEnd is RangeEnd.IncludesNextLowercaseLetter or RangeEnd.IncludesNextLowercaseLetterOrDigitNine;
        return AlphanumericTail().IsMatch(tail)
            && (!endReachesOneCharacterFurther || quantifier.Minimum + tail.Length >= ShortestAnchoredRepeatLostUnderCaseSensitiveOrder)
            && range.Run.Length + quantifier.Minimum + tail.Length <= maxValueLength;
    }

    private const int ShortestAnchoredRepeatLostUnderCaseSensitiveOrder = 3;

    private static string? FirstBranchFrom(string pattern, int start)
    {
        var bar = pattern.IndexOf('|', start);
        if (bar < 0)
        {
            return pattern[start..];
        }

        return TopLevelAlternatives(pattern, bar) is null ? null : pattern[start..bar];
    }

    private static bool DiffersFromTheRunBefore(RegexSeekRange range, char member) =>
        range.Atoms.Count == 0
        || (range.Atoms[^1] is { Alphanumeric: true } last
            && char.ToLowerInvariant(last.Character) != char.ToLowerInvariant(member)
            && SameKind($"{member}{last.Character}"));

    private static bool OutsideClassRange(PlainClass found, char character) =>
        char.ToLowerInvariant(character) < char.ToLowerInvariant(found.Lowest)
        || char.ToLowerInvariant(character) > char.ToLowerInvariant(found.Highest);

    private static bool SameKind(string characters) =>
        characters.Where(char.IsAsciiLetter).Select(KindOf).Distinct().Count() <= 1;

    private static char KindOf(char character)
    {
        if (char.IsAsciiDigit(character))
        {
            return 'd';
        }

        return char.IsAsciiLetterLower(character) ? 'l' : 'u';
    }

    private static bool IsIncludedNextCharacter(char from, char to, RangeEnd rangeEnd, bool fromPrefix)
    {
        var low = char.ToLowerInvariant(from);
        var high = char.ToLowerInvariant(to);
        var letterFollows = char.IsAsciiLetter(from) && high - low == 1;
        return rangeEnd switch
        {
            RangeEnd.IncludesNextLowercaseLetter => char.IsAsciiLetterLower(to) && letterFollows,
            RangeEnd.IncludesNextLowercaseLetterOrDigitNine => char.IsAsciiLetterLower(to) && (letterFollows || (from == '9' && to == 'a')),
            RangeEnd.IncludesNextUppercaseLetterAfterLowercasePrefix => fromPrefix && char.IsAsciiLetterLower(from) && char.IsAsciiLetterUpper(to) && letterFollows,
            _ => false,
        };
    }

    private static PlainClass? ParsePlainClass(string pattern, int open)
    {
        var close = pattern.IndexOf(']', open + 1);
        if (close < 0)
        {
            return null;
        }

        return ClassMembers(pattern.AsSpan(open + 1, close - open - 1)) is { Length: > 0 } members ? new PlainClass(members, close + 1) : null;
    }

    private static string? ClassMembers(ReadOnlySpan<char> body)
    {
        var members = new StringBuilder();
        for (var i = 0; i < body.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(body[i]))
            {
                return null;
            }

            members.Append(body[i]);
            if (i + 2 < body.Length && body[i + 1] == '-')
            {
                var end = body[i + 2];
                if (!char.IsAsciiLetterOrDigit(end) || KindOf(end) != KindOf(body[i]) || char.ToLowerInvariant(end) < char.ToLowerInvariant(body[i]))
                {
                    return null;
                }

                members.Append(end);
                i += 2;
            }
            else if (i + 1 < body.Length && body[i + 1] == '-')
            {
                return null;
            }
        }

        return members.ToString();
    }

    private static Quantifier? ParseQuantifier(string pattern, int index)
    {
        int minimum;
        int end;
        switch (pattern[index])
        {
            case '+':
                minimum = 1;
                end = index + 1;
                break;
            case '*' or '?':
                minimum = 0;
                end = index + 1;
                break;
            case '{':
                var match = CountedQuantifier().Match(pattern, index);
                if (!match.Success)
                {
                    return null;
                }

                minimum = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                if (match.Groups[2].Length > 0 && int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) < minimum)
                {
                    return null;
                }

                end = index + match.Length;
                break;
            default:
                return null;
        }

        if (end < pattern.Length && pattern[end] == '?')
        {
            end++;
        }

        return end < pattern.Length && pattern[end] is '*' or '+' or '?' or '{' ? null : new Quantifier(minimum, end);
    }

    private static List<string>? TopLevelAlternatives(string pattern, int start)
    {
        var depth = 0;
        List<int> cuts = [];
        var i = start;
        while (i < pattern.Length)
        {
            var current = pattern[i];
            if (IsUnsupportedConstruct(pattern, i))
            {
                return null;
            }

            if (current is '\\' or '[')
            {
                i = EndOfEscapeOrClass(pattern, i);
                continue;
            }

            depth += current switch { '(' => 1, ')' => -1, _ => 0 };
            if (depth < 0)
            {
                return null;
            }

            if (current == '|' && depth == 0)
            {
                cuts.Add(i);
            }

            i++;
        }

        return depth == 0 ? SplitAtCuts(pattern, cuts) : null;
    }

    private static bool IsUnsupportedConstruct(string pattern, int index) => pattern[index] switch
    {
        '\\' => index + 1 < pattern.Length && pattern[index + 1] == 'Q',
        '[' => IsUnsupportedClass(pattern, index),
        '(' => pattern.AsSpan(index).StartsWith("(?", StringComparison.Ordinal) && !pattern.AsSpan(index).StartsWith("(?:", StringComparison.Ordinal),
        _ => false,
    };

    private static bool IsUnsupportedClass(string pattern, int index)
    {
        if (UnsupportedClassStarts.Any(start => pattern.AsSpan(index).StartsWith(start, StringComparison.Ordinal)))
        {
            return true;
        }

        var close = pattern.IndexOf(']', index + 1);
        return close < 0 || pattern.AsSpan(index + 1, close - index - 1).Contains('[');
    }

    private static int EndOfEscapeOrClass(string pattern, int index) =>
        pattern[index] == '\\' ? index + 2 : pattern.IndexOf(']', index + 1) + 1;

    private static List<string> SplitAtCuts(string pattern, List<int> cuts)
    {
        List<string> alternatives = [];
        for (var k = 0; k < cuts.Count; k++)
        {
            var to = k + 1 < cuts.Count ? cuts[k + 1] : pattern.Length;
            alternatives.Add(pattern[(cuts[k] + 1)..to]);
        }

        return alternatives;
    }

    private static readonly string[] UnsupportedClassStarts = ["[[", "[^]", "[]", "[:", "[.", "[="];

    private sealed record PlainClass(string Body, int End)
    {
        public string Distinct => new([.. Body.Distinct()]);

        public char Lowest => Body.MinBy(char.ToLowerInvariant);

        public char Highest => Body.MaxBy(char.ToLowerInvariant);
    }

    private sealed record Quantifier(int Minimum, int End);

    [GeneratedRegex(@"^\^?([A-Za-z0-9]+)(\$?)\z")]
    private static partial Regex AlternativePattern();

    [GeneratedRegex(@"^([A-Za-z0-9]*)(\$?)\z")]
    private static partial Regex LiteralTail();

    [GeneratedRegex(@"^[A-Za-z0-9]*\z")]
    private static partial Regex AlphanumericTail();

    [GeneratedRegex(@"\G\{([0-9]{1,4})(?:,([0-9]{1,4})?)?\}")]
    private static partial Regex CountedQuantifier();
}
