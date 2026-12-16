using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class JsonReturningFloatRoundedScanner
{
    private static readonly HashSet<string> JsonConstructors = new(StringComparer.OrdinalIgnoreCase)
    {
        "JSON_OBJECT",
        "JSON_ARRAY",
        "JSON_OBJECTAGG",
        "JSON_ARRAYAGG",
    };

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    public static IReadOnlyList<JsonReturningFloatRoundedFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<JsonReturningFloatRoundedFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column)
                .ThenBy(f => f.ArgumentText, StringComparer.Ordinal),
        ];

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog) : IModuleRule
    {
        public List<JsonReturningFloatRoundedFinding> Findings { get; } = [];

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            var collector = new CallCollector(node);
            node.Accept(collector);
            var context = new ScalarExpressionResolver.ScalarTypeContext(walker.Ledger, catalog.TypeAliases, catalog);
            foreach (var call in collector.Calls)
            {
                Inspect(call, scopeChain, context);
            }
        }

        private void Inspect(FunctionCall call, ScopeChain scopeChain, ScalarExpressionResolver.ScalarTypeContext context)
        {
            if (call.ReturnType.Count != 1 || !string.Equals(FragmentTextRenderer.Render(call.ReturnType[0]), "json", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var values = call.Parameters.Concat(call.JsonParameters.Select(p => p.JsonValue));
            foreach (var value in values)
            {
                if (value is null
                    || !ContainsColumnReference(value)
                    || ScalarExpressionResolver.ResolveScalarType(value, scopeChain, sourcePath, context) is not { Category: SqlTypeCategory.Float or SqlTypeCategory.Real } type
                    || CallTexts(call) is not { } texts)
                {
                    continue;
                }

                Findings.Add(new JsonReturningFloatRoundedFinding(
                    call.FunctionName.Value.ToUpperInvariant(), FragmentTextRenderer.Render(value), type.ToString(), texts.Call, texts.WithoutReturning,
                    sourcePath, call.StartLine, call.StartColumn));
            }
        }

        private static bool ContainsColumnReference(ScalarExpression expression)
        {
            var finder = new ColumnFinder();
            expression.Accept(finder);
            return finder.Found;
        }

        private static (string Call, string WithoutReturning)? CallTexts(FunctionCall call)
        {
            if (call.ScriptTokenStream is not { } tokens || call.FirstTokenIndex < 0 || call.LastTokenIndex >= tokens.Count)
            {
                return null;
            }

            var typeFirst = call.ReturnType[0].FirstTokenIndex;
            var typeLast = call.ReturnType[0].LastTokenIndex;
            var keyword = typeFirst - 1;
            while (keyword > call.FirstTokenIndex && tokens[keyword].TokenType == TSqlTokenType.WhiteSpace)
            {
                keyword--;
            }

            if (keyword <= call.FirstTokenIndex || !string.Equals(tokens[keyword].Text, "RETURNING", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var removeFrom = keyword;
            while (removeFrom - 1 > call.FirstTokenIndex && tokens[removeFrom - 1].TokenType == TSqlTokenType.WhiteSpace)
            {
                removeFrom--;
            }

            var whole = string.Concat(Enumerable.Range(call.FirstTokenIndex, call.LastTokenIndex - call.FirstTokenIndex + 1).Select(i => tokens[i].Text));
            var kept = string.Concat(
                Enumerable.Range(call.FirstTokenIndex, call.LastTokenIndex - call.FirstTokenIndex + 1)
                    .Where(i => i < removeFrom || i > typeLast)
                    .Select(i => tokens[i].Text));
            return (whole, kept);
        }

        private sealed class ColumnFinder : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void Visit(ColumnReferenceExpression node)
            {
                if (node.ColumnType == ColumnType.Regular)
                {
                    Found = true;
                }
            }
        }

        private sealed class CallCollector(QuerySpecification root) : TSqlFragmentVisitor
        {
            public List<FunctionCall> Calls { get; } = [];

            public override void ExplicitVisit(QuerySpecification node)
            {
                if (ReferenceEquals(node, root))
                {
                    base.ExplicitVisit(node);
                }
            }

            public override void Visit(FunctionCall node)
            {
                if (node.FunctionName is { } name && JsonConstructors.Contains(name.Value))
                {
                    Calls.Add(node);
                }
            }
        }
    }
}
