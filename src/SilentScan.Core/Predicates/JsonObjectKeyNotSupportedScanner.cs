using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class JsonObjectKeyNotSupportedScanner
{
    private static readonly HashSet<string> JsonObject = new(StringComparer.OrdinalIgnoreCase) { "JSON_OBJECT" };

    private static readonly HashSet<SqlTypeCategory> UnsupportedKeyTypes =
    [
        SqlTypeCategory.Char, SqlTypeCategory.NChar, SqlTypeCategory.Binary, SqlTypeCategory.VarBinary,
        SqlTypeCategory.Money, SqlTypeCategory.SmallMoney, SqlTypeCategory.UniqueIdentifier, SqlTypeCategory.Xml,
    ];

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    public static IReadOnlyList<JsonObjectKeyNotSupportedFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<JsonObjectKeyNotSupportedFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column)
                .ThenBy(f => f.KeyText, StringComparer.Ordinal),
        ];

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog) : IModuleRule
    {
        public List<JsonObjectKeyNotSupportedFinding> Findings { get; } = [];

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            var collector = new JsonReturningCalls.Collector(node, JsonObject);
            node.Accept(collector);
            var context = new ScalarExpressionResolver.ScalarTypeContext(walker.Ledger, catalog.TypeAliases, catalog);
            foreach (var call in collector.Calls.Where(JsonReturningCalls.ReturnsJson))
            {
                Inspect(call, scopeChain, context);
            }
        }

        private void Inspect(FunctionCall call, ScopeChain scopeChain, ScalarExpressionResolver.ScalarTypeContext context)
        {
            if (JsonReturningCalls.CallTexts(call) is not { } texts)
            {
                return;
            }

            foreach (var key in call.JsonParameters.Select(p => p.JsonKeyName).OfType<ScalarExpression>())
            {
                if (ScalarExpressionResolver.ResolveScalarType(key, scopeChain, sourcePath, context) is not { } type
                    || !UnsupportedKeyTypes.Contains(type.Category))
                {
                    continue;
                }

                Findings.Add(new JsonObjectKeyNotSupportedFinding(
                    FragmentTextRenderer.Render(key), type.ToString(), texts.Call, texts.WithoutReturning,
                    sourcePath, call.StartLine, call.StartColumn));
            }
        }
    }
}
