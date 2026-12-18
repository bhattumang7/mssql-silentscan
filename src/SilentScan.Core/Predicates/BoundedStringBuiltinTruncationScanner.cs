using System.Buffers;
using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class BoundedStringBuiltinTruncationScanner
{
    private const int NonUnicodeCapBytes = 8000;
    private const int UnicodeCapBytes = 4000;

    public static IReadOnlyList<BoundedStringBuiltinTruncationFinding> Scan(SqlParseResult parseResult, DatabaseCatalog? catalog = null)
    {
        var scanned = catalog ?? new DatabaseCatalog();
        var rule = CreateRule(parseResult.SourcePath, scanned);
        var walker = new ModuleWalker(parseResult.SourcePath, scanned, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog.DefaultCollation);

    internal static IReadOnlyList<BoundedStringBuiltinTruncationFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.Kind)
                .ThenBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    internal sealed class Rule(string sourcePath, Collation? databaseCollation) : IModuleRule
    {
        public List<BoundedStringBuiltinTruncationFinding> Findings { get; } = [];

        public void OnEnterFunctionCall(FunctionCall node, ModuleWalker walker)
        {
            var name = node.FunctionName?.Value;

            if (string.Equals(name, "REPLICATE", StringComparison.OrdinalIgnoreCase) && node.Parameters.Count == 2)
            {
                CheckReplicate(node);
            }
            else if (string.Equals(name, "REPLACE", StringComparison.OrdinalIgnoreCase) && node.Parameters.Count == 3)
            {
                CheckReplace(node);
            }
            else if (string.Equals(name, "REGEXP_REPLACE", StringComparison.OrdinalIgnoreCase) && node.Parameters.Count is >= 3 and <= 6)
            {
                CheckRegexpReplace(node);
            }
            else if (string.Equals(name, "SPACE", StringComparison.OrdinalIgnoreCase) && node.Parameters.Count == 1)
            {
                CheckSpace(node);
            }
            else if (string.Equals(name, "STUFF", StringComparison.OrdinalIgnoreCase) && node.Parameters.Count == 4)
            {
                CheckStuff(node);
            }
            else if (string.Equals(name, "TRANSLATE", StringComparison.OrdinalIgnoreCase) && node.Parameters.Count == 3)
            {
                CheckTranslate(node);
            }
        }

        private void CheckReplicate(FunctionCall node)
        {
            if (node.Parameters[0] is not StringLiteral source)
            {
                return;
            }

            if (LiteralComparisonFolder.TryFoldToNumeric(node.Parameters[1]) is not { } rawCount
                || decimal.Truncate(rawCount) is not (> 0 and var countValue))
            {
                return;
            }

            var cap = source.IsNational ? UnicodeCapBytes : NonUnicodeCapBytes;
            var length = LengthInCapUnits(source.Value, source.IsNational, ExplicitCollation(source));
            if (length > cap)
            {
                return;
            }

            var computed = length * countValue;
            if (computed <= cap)
            {
                return;
            }

            var reportedLength = computed > long.MaxValue ? long.MaxValue : (long)computed;
            Add(BoundedStringBuiltinTruncationFindingKind.ReplicateResultTruncated, "REPLICATE", reportedLength, cap, node);
        }

        private static readonly SearchValues<char> RegexMetacharacters = SearchValues.Create(@"\.^$|?*+()[]{}");

        private void CheckReplace(FunctionCall node) => CheckSubstitution(node, "REPLACE", () => ReplaceComparison(node));

        private void CheckRegexpReplace(FunctionCall node)
        {
            if (node.Parameters.Count >= 4
                && (LiteralComparisonFolder.TryFoldToNumeric(node.Parameters[3]) is not { } start || start != 1m))
            {
                return;
            }

            if (node.Parameters.Count >= 5
                && (LiteralComparisonFolder.TryFoldToNumeric(node.Parameters[4]) is not { } occurrence || occurrence != 0m))
            {
                return;
            }

            var comparison = StringComparison.Ordinal;
            if (node.Parameters.Count >= 6)
            {
                if (LiteralComparisonFolder.TryFoldToString(node.Parameters[5]) is not { } flags)
                {
                    return;
                }

                if (flags.Contains('i', StringComparison.Ordinal))
                {
                    comparison = StringComparison.OrdinalIgnoreCase;
                }
                else if (flags != "c")
                {
                    return;
                }
            }

            if (LiteralComparisonFolder.TryFoldToString(node.Parameters[1]) is { } pattern
                && !pattern.AsSpan().ContainsAny(RegexMetacharacters)
                && LiteralComparisonFolder.TryFoldToString(node.Parameters[2])?.Contains('\\') == false
                && !IsMaxLiteral(node.Parameters[2]))
            {
                CheckSubstitution(node, "REGEXP_REPLACE", () => comparison);
            }
        }

        private bool IsMaxLiteral(ScalarExpression expression) =>
            expression is StringLiteral literal
            && LengthInCapUnits(literal.Value, literal.IsNational, ExplicitCollation(literal)) > (literal.IsNational ? UnicodeCapBytes : NonUnicodeCapBytes);

        private void CheckSubstitution(FunctionCall node, string functionName, Func<StringComparison> comparison)
        {
            if (node.Parameters[0] is not StringLiteral input)
            {
                return;
            }

            var isUnicode = input.IsNational
                || (string.Equals(functionName, "REPLACE", StringComparison.OrdinalIgnoreCase)
                    && ((node.Parameters[1] is StringLiteral patLit && patLit.IsNational)
                        || (node.Parameters[2] is StringLiteral repLit && repLit.IsNational)));
            var inputOwnCap = input.IsNational ? UnicodeCapBytes : NonUnicodeCapBytes;
            var inputCollation = ExplicitCollation(input);
            if (LengthInCapUnits(input.Value, input.IsNational, inputCollation) > inputOwnCap)
            {
                return;
            }

            var cap = isUnicode ? UnicodeCapBytes : NonUnicodeCapBytes;
            if (LiteralComparisonFolder.TryFoldToString(node.Parameters[1]) is not { Length: > 0 } from
                || LiteralComparisonFolder.TryFoldToString(node.Parameters[2]) is not { } to
                || ((!isUnicode || input.IsNational) && LengthInCapUnits(to, isUnicode, inputCollation) <= LengthInCapUnits(from, isUnicode, inputCollation)))
            {
                return;
            }

            var replaced = LengthInCapUnits(input.Value.Replace(from, to, comparison()), isUnicode, inputCollation);
            if (replaced <= cap)
            {
                return;
            }

            Add(BoundedStringBuiltinTruncationFindingKind.ReplaceResultTruncated, functionName, replaced, cap, node);
        }

        private static Collation? ExplicitCollation(StringLiteral literal) =>
            literal.Collation?.Value is { } name ? new Collation(name) : null;

        private long LengthInCapUnits(string value, bool isNational, Collation? explicitCollation = null) =>
            !isNational && (explicitCollation ?? databaseCollation) is { IsUtf8: true } ? Encoding.UTF8.GetByteCount(value) : value.Length;

        private StringComparison ReplaceComparison(FunctionCall node)
        {
            var explicitCollation = node.Parameters
                .OfType<PrimaryExpression>()
                .Select(parameter => parameter.Collation?.Value)
                .FirstOrDefault(name => name is not null);
            var collation = explicitCollation is null ? databaseCollation : new Collation(explicitCollation);
            return collation is { IsCaseSensitive: false } && !HasDottedAndDotlessI(collation)
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
        }

        private static bool HasDottedAndDotlessI(Collation collation) =>
            collation.Name.Contains("Turkish", StringComparison.OrdinalIgnoreCase)
            || collation.Name.Contains("Azeri", StringComparison.OrdinalIgnoreCase)
            || collation.Name.Contains("CP1254", StringComparison.OrdinalIgnoreCase);

        private void CheckSpace(FunctionCall node)
        {
            if (LiteralComparisonFolder.TryFoldToNumeric(node.Parameters[0]) is not { } rawCount
                || decimal.Truncate(rawCount) is not (> NonUnicodeCapBytes and var countValue))
            {
                return;
            }

            var reportedCount = countValue > long.MaxValue ? long.MaxValue : (long)countValue;
            Add(BoundedStringBuiltinTruncationFindingKind.SpaceResultTruncated, "SPACE", reportedCount, NonUnicodeCapBytes, node);
        }

        private void CheckStuff(FunctionCall node)
        {
            if (node.Parameters[0] is not StringLiteral input || node.Parameters[3] is not StringLiteral replacement)
            {
                return;
            }

            var inputOwnCap = input.IsNational ? UnicodeCapBytes : NonUnicodeCapBytes;
            var repOwnCap = replacement.IsNational ? UnicodeCapBytes : NonUnicodeCapBytes;
            var inputCollation = ExplicitCollation(input);
            var repCollation = ExplicitCollation(replacement);
            if (LengthInCapUnits(input.Value, input.IsNational, inputCollation) > inputOwnCap
                || LengthInCapUnits(replacement.Value, replacement.IsNational, repCollation) > repOwnCap)
            {
                return;
            }

            if (LiteralComparisonFolder.TryFoldToNumeric(node.Parameters[1]) is not { } rawStart
                || LiteralComparisonFolder.TryFoldToNumeric(node.Parameters[2]) is not { } rawLength)
            {
                return;
            }

            var truncatedStart = decimal.Truncate(rawStart);
            var truncatedLength = decimal.Truncate(rawLength);
            if (truncatedStart < 1 || truncatedStart > input.Value.Length || truncatedLength < 0)
            {
                return;
            }

            var start = (int)truncatedStart;
            var deleteLen = truncatedLength > input.Value.Length ? input.Value.Length : (int)truncatedLength;

            var clampedDelete = Math.Min(deleteLen, input.Value.Length - (start - 1));
            var stuffed = string.Concat(input.Value.AsSpan(0, start - 1), replacement.Value, input.Value.AsSpan(start - 1 + clampedDelete));
            var isUnicode = input.IsNational || replacement.IsNational;
            var cap = isUnicode ? UnicodeCapBytes : NonUnicodeCapBytes;
            var computed = LengthInCapUnits(stuffed, isUnicode, inputCollation);
            if (computed <= cap)
            {
                return;
            }

            Add(BoundedStringBuiltinTruncationFindingKind.StuffResultTruncated, "STUFF", computed, cap, node);
        }

        private void CheckTranslate(FunctionCall node)
        {
            if (node.Parameters[0] is not StringLiteral input
                || node.Parameters[1] is not StringLiteral characters
                || node.Parameters[2] is not StringLiteral translations)
            {
                return;
            }

            var inputCollation = ExplicitCollation(input);
            var inputOwnCap = input.IsNational ? UnicodeCapBytes : NonUnicodeCapBytes;
            if (LengthInCapUnits(input.Value, input.IsNational, inputCollation) > inputOwnCap)
            {
                return;
            }

            var charRunes = characters.Value.EnumerateRunes().ToArray();
            var transRunes = translations.Value.EnumerateRunes().ToArray();
            if (charRunes.Length == 0 || charRunes.Length != transRunes.Length)
            {
                return;
            }

            var map = new Dictionary<Rune, Rune>();
            for (var i = 0; i < charRunes.Length; i++)
            {
                map.TryAdd(charRunes[i], transRunes[i]);
            }

            var translated = new StringBuilder(input.Value.Length);
            foreach (var rune in input.Value.EnumerateRunes())
            {
                translated.Append(map.TryGetValue(rune, out var replacement) ? replacement : rune);
            }

            var isUnicode = input.IsNational || characters.IsNational || translations.IsNational;
            var cap = isUnicode ? UnicodeCapBytes : NonUnicodeCapBytes;
            var computed = LengthInCapUnits(translated.ToString(), isUnicode, inputCollation);
            if (computed <= cap)
            {
                return;
            }

            Add(BoundedStringBuiltinTruncationFindingKind.ReplaceResultTruncated, "TRANSLATE", computed, cap, node);
        }

        private void Add(BoundedStringBuiltinTruncationFindingKind kind, string functionName, long computedLength, int cap, FunctionCall node) =>
            Findings.Add(new BoundedStringBuiltinTruncationFinding(
                kind, functionName, computedLength, cap,
                sourcePath, node.StartLine, node.StartColumn));
    }
}
