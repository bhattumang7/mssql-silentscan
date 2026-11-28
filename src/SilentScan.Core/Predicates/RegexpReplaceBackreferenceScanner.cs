using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Predicates;

public static class RegexpReplaceBackreferenceScanner
{
    public static IReadOnlyList<RegexpReplaceBackreferenceFinding> Scan(SqlParseResult parseResult)
    {
        var rule = CreateRule(parseResult.SourcePath);
        var walker = new ModuleWalker(parseResult.SourcePath, new DatabaseCatalog(), EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath) => new(sourcePath);

    internal static IReadOnlyList<RegexpReplaceBackreferenceFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column)
                .ThenBy(f => f.Token, StringComparer.Ordinal),
        ];

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    internal sealed class Rule(string sourcePath) : IModuleRule
    {
        public List<RegexpReplaceBackreferenceFinding> Findings { get; } = [];

        public void OnEnterFunctionCall(FunctionCall node, ModuleWalker walker)
        {
            if (!string.Equals(node.FunctionName?.Value, "REGEXP_REPLACE", StringComparison.OrdinalIgnoreCase)
                || node.Parameters.Count < 3
                || node.Parameters[1] is not StringLiteral patternLiteral
                || node.Parameters[2] is not StringLiteral replacementLiteral)
            {
                return;
            }

            var groupCount = RegexCaptureGroups.Count(patternLiteral.Value);
            if (groupCount > 0)
            {
                Report(RegexpReplaceBackreferenceFindingKind.DollarToken, FindDollarBackreferenceTokens(replacementLiteral.Value, groupCount), node);
            }

            Report(RegexpReplaceBackreferenceFindingKind.MissingGroup, FindMissingGroupTokens(replacementLiteral.Value, groupCount), node);
        }

        private void Report(RegexpReplaceBackreferenceFindingKind kind, IEnumerable<string> tokens, FunctionCall node) =>
            Findings.AddRange(tokens.Select(token =>
                new RegexpReplaceBackreferenceFinding(kind, token, sourcePath, node.StartLine, node.StartColumn)));

        private static HashSet<string> FindMissingGroupTokens(string replacement, int groupCount)
        {
            var tokens = new HashSet<string>(StringComparer.Ordinal);
            var i = replacement.IndexOf('\\');

            while (i >= 0 && i + 1 < replacement.Length)
            {
                var next = replacement[i + 1];
                if (char.IsAsciiDigit(next) && next - '0' > groupCount)
                {
                    tokens.Add(replacement.Substring(i, 2));
                }

                i = replacement.IndexOf('\\', Math.Min(i + 2, replacement.Length));
            }

            return tokens;
        }

        private static List<string> FindDollarBackreferenceTokens(string replacement, int groupCount)
        {
            var tokens = new List<string>();
            var i = 0;

            while (i < replacement.Length)
            {
                if (replacement[i] != '$')
                {
                    i++;
                    continue;
                }

                var digitsStart = i + 1;
                var digitsEnd = digitsStart;
                while (digitsEnd < replacement.Length && char.IsAsciiDigit(replacement[digitsEnd]))
                {
                    digitsEnd++;
                }

                if (digitsEnd == digitsStart)
                {
                    i++;
                    continue;
                }

                var digits = replacement[digitsStart..digitsEnd];
                if (int.TryParse(digits, out var groupNumber) && groupNumber >= 1 && groupNumber <= groupCount)
                {
                    var token = "$" + digits;
                    if (!tokens.Contains(token))
                    {
                        tokens.Add(token);
                    }
                }

                i = digitsEnd;
            }

            return tokens;
        }
    }
}
