using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Predicates;

public static class UnistrUnpairedSurrogateScanner
{
    public static IReadOnlyList<UnistrUnpairedSurrogateFinding> Scan(SqlParseResult parseResult)
    {
        var rule = CreateRule(parseResult.SourcePath);
        var walker = new ModuleWalker(parseResult.SourcePath, new DatabaseCatalog(), EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath) => new(sourcePath);

    internal static IReadOnlyList<UnistrUnpairedSurrogateFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    internal sealed class Rule(string sourcePath) : IModuleRule
    {
        public List<UnistrUnpairedSurrogateFinding> Findings { get; } = [];

        public void OnEnterFunctionCall(FunctionCall node, ModuleWalker walker)
        {
            if (!string.Equals(node.FunctionName?.Value, "UNISTR", StringComparison.OrdinalIgnoreCase)
                || node.Parameters.Count is < 1 or > 2
                || node.Parameters[0] is not StringLiteral literal)
            {
                return;
            }

            var escapeChar = '\\';
            if (node.Parameters.Count == 2)
            {
                if (node.Parameters[1] is not StringLiteral { Value.Length: 1 } escapeLiteral)
                {
                    return;
                }

                escapeChar = escapeLiteral.Value[0];
            }

            foreach (var unpaired in FindUnpairedSurrogates(literal.Value, escapeChar))
            {
                Findings.Add(new UnistrUnpairedSurrogateFinding(sourcePath, node.StartLine, node.StartColumn, unpaired.Text));
            }
        }

        private static bool IsPairedWithARawSurrogate(string value, UnistrEscapeParser.UnicodeEscape escape) =>
            char.IsHighSurrogate((char)escape.CodePoint)
                ? escape.EndIndex < value.Length && char.IsLowSurrogate(value[escape.EndIndex])
                : escape.StartIndex > 0 && char.IsHighSurrogate(value[escape.StartIndex - 1]);

        private static List<UnistrEscapeParser.UnicodeEscape> FindUnpairedSurrogates(string value, char escapeChar)
        {
            var escapes = UnistrEscapeParser.ParseEscapes(value, escapeChar);
            var result = new List<UnistrEscapeParser.UnicodeEscape>();

            var index = 0;
            while (index < escapes.Count)
            {
                var current = escapes[index];
                if (current.CodePoint is < 0xD800 or > 0xDFFF)
                {
                    index++;
                    continue;
                }

                if (current.CodePoint is >= 0xD800 and <= 0xDBFF
                    && index + 1 < escapes.Count
                    && escapes[index + 1].StartIndex == current.EndIndex
                    && escapes[index + 1].CodePoint is >= 0xDC00 and <= 0xDFFF)
                {
                    index += 2;
                    continue;
                }

                if (!IsPairedWithARawSurrogate(value, current))
                {
                    result.Add(current);
                }

                index++;
            }

            return result;
        }
    }
}
