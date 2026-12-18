using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class EditDistanceMultiByteVarcharScanner
{
    private const int Utf8CodePage = 65001;

    private static readonly HashSet<string> DbcsOnlyFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "EDIT_DISTANCE",
        "JARO_WINKLER_DISTANCE",
        "JARO_WINKLER_SIMILARITY",
    };

    public static IReadOnlyList<EditDistanceMultiByteVarcharFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<EditDistanceMultiByteVarcharFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog) : IModuleRule
    {
        public List<EditDistanceMultiByteVarcharFinding> Findings { get; } = [];

        public void OnEnterFunctionCall(FunctionCall node, ModuleWalker walker)
        {
            if (node.CallTarget is not null || node.Parameters.Count < 2)
            {
                return;
            }

            var name = node.FunctionName?.Value;
            if (name is null)
            {
                return;
            }

            var isSimilarity = string.Equals(name, "EDIT_DISTANCE_SIMILARITY", StringComparison.OrdinalIgnoreCase);
            if (!isSimilarity && !DbcsOnlyFunctions.Contains(name))
            {
                return;
            }

            var scopeChain = walker.CurrentScopeChain();
            var context = new ScalarExpressionResolver.ScalarTypeContext(walker.Ledger, catalog.TypeAliases, catalog);

            var p0 = node.Parameters[0];
            var p1 = node.Parameters[1];
            var match0 = CheckOperand(p0, isSimilarity, scopeChain, context);
            var match1 = CheckOperand(p1, isSimilarity, scopeChain, context);
            if ((match0 ?? match1) is not { } firstMatch)
            {
                return;
            }

            var callText = FragmentTextRenderer.Render(node);
            var arg0Text = match0 is not null ? $"CAST({FragmentTextRenderer.Render(p0)} AS NVARCHAR(4000))" : FragmentTextRenderer.Render(p0);
            var arg1Text = match1 is not null ? $"CAST({FragmentTextRenderer.Render(p1)} AS NVARCHAR(4000))" : FragmentTextRenderer.Render(p1);
            var extraArgs = node.Parameters.Skip(2).Select(FragmentTextRenderer.Render);
            var allArgs = new[] { arg0Text, arg1Text }.Concat(extraArgs);
            var unicodeCallText = $"{name.ToUpperInvariant()}({string.Join(", ", allArgs)})";

            Findings.Add(new EditDistanceMultiByteVarcharFinding(
                name.ToUpperInvariant(),
                firstMatch.OperandText,
                firstMatch.CollationName,
                callText,
                unicodeCallText,
                sourcePath,
                node.StartLine,
                node.StartColumn));
        }

        private (string OperandText, string CollationName)? CheckOperand(
            ScalarExpression expr,
            bool includeUtf8,
            ScopeChain scopeChain,
            ScalarExpressionResolver.ScalarTypeContext context)
        {
            if (expr is StringLiteral { IsNational: false, Value: var lit } && lit.All(char.IsAscii))
            {
                return null;
            }

            var type = ScalarExpressionResolver.ResolveScalarType(expr, scopeChain, sourcePath, context);
            if (type is not { IsNonUnicodeString: true, Collation: { } collation })
            {
                return null;
            }

            var codePage = CollationCodePageCatalog.TryGetCodePage(collation.Name);
            var isUtf8 = codePage == Utf8CodePage || collation.Name.EndsWith("_UTF8", StringComparison.OrdinalIgnoreCase);
            var isDbcs = LevelSemantics.IsDbcsCodePage(codePage);
            if (!isDbcs && !(includeUtf8 && isUtf8))
            {
                return null;
            }

            return (FragmentTextRenderer.Render(expr), collation.Name);
        }
    }
}
