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
            var collector = new JsonReturningCalls.Collector(node, JsonConstructors);
            node.Accept(collector);
            var context = new ScalarExpressionResolver.ScalarTypeContext(walker.Ledger, catalog.TypeAliases, catalog);
            foreach (var call in collector.Calls)
            {
                Inspect(call, scopeChain, context);
            }
        }

        public void OnEnterFunctionCall(FunctionCall node, ModuleWalker walker)
        {
            if (node.CallTarget is not null
                || !string.Equals(node.FunctionName?.Value, "JSON_MODIFY", StringComparison.OrdinalIgnoreCase)
                || node.Parameters.Count != 3)
            {
                return;
            }

            var scopeChain = walker.CurrentScopeChain();
            var context = new ScalarExpressionResolver.ScalarTypeContext(walker.Ledger, catalog.TypeAliases, catalog);
            var target = node.Parameters[0];
            var value = node.Parameters[2];
            if (ScalarExpressionResolver.ResolveScalarType(target, scopeChain, sourcePath, context) is not { Category: SqlTypeCategory.Json }
                || !ContainsColumnReference(value)
                || ScalarExpressionResolver.ResolveScalarType(value, scopeChain, sourcePath, context) is not { Category: SqlTypeCategory.Float or SqlTypeCategory.Real or SqlTypeCategory.Vector } type)
            {
                return;
            }

            var callText = TokenText(node) ?? FragmentTextRenderer.Render(node);
            var targetText = TokenText(target) ?? FragmentTextRenderer.Render(target);
            var pathText = TokenText(node.Parameters[1]) ?? FragmentTextRenderer.Render(node.Parameters[1]);
            var valueText = TokenText(value) ?? FragmentTextRenderer.Render(value);
            var baseline = $"JSON_MODIFY(CAST({targetText} AS NVARCHAR(MAX)), {pathText}, {valueText})";
            Findings.Add(new JsonReturningFloatRoundedFinding(
                "JSON_MODIFY", valueText, type.ToString(), callText, baseline,
                sourcePath, node.StartLine, node.StartColumn));
        }

        public void OnEnterCastCall(CastCall node, ModuleWalker walker) =>
            InspectCastOrConvert("CAST", node, node.Parameter, node.DataType, walker);

        public void OnEnterTryCastCall(TryCastCall node, ModuleWalker walker) =>
            InspectCastOrConvert("TRY_CAST", node, node.Parameter, node.DataType, walker);

        public void OnEnterConvertCall(ConvertCall node, ModuleWalker walker) =>
            InspectCastOrConvert("CONVERT", node, node.Parameter, node.DataType, walker);

        public void OnEnterTryConvertCall(TryConvertCall node, ModuleWalker walker) =>
            InspectCastOrConvert("TRY_CONVERT", node, node.Parameter, node.DataType, walker);

        private void InspectCastOrConvert(string opName, ScalarExpression node, ScalarExpression source, DataTypeReference targetDataType, ModuleWalker walker)
        {
            var targetType = SqlTypeReferenceResolver.Resolve(targetDataType, columnCollation: null, catalog.TypeAliases);
            if (targetType is not { Category: SqlTypeCategory.Json } || !ContainsColumnReference(source))
            {
                return;
            }

            var scopeChain = walker.CurrentScopeChain();
            var context = new ScalarExpressionResolver.ScalarTypeContext(walker.Ledger, catalog.TypeAliases, catalog);
            if (ScalarExpressionResolver.ResolveScalarType(source, scopeChain, sourcePath, context) is not { Category: SqlTypeCategory.Vector } type)
            {
                return;
            }

            var callText = TokenText(node) ?? FragmentTextRenderer.Render(node);
            var sourceText = TokenText(source) ?? FragmentTextRenderer.Render(source);
            var baseline = $"CAST({sourceText} AS NVARCHAR(MAX))";
            Findings.Add(new JsonReturningFloatRoundedFinding(
                opName, sourceText, type.ToString(), callText, baseline,
                sourcePath, node.StartLine, node.StartColumn));
        }

        private static string? TokenText(TSqlFragment fragment) =>
            fragment.ScriptTokenStream is { } tokens && fragment.FirstTokenIndex >= 0 && fragment.LastTokenIndex < tokens.Count
                ? string.Concat(Enumerable.Range(fragment.FirstTokenIndex, fragment.LastTokenIndex - fragment.FirstTokenIndex + 1).Select(i => tokens[i].Text))
                : null;

        private void Inspect(FunctionCall call, ScopeChain scopeChain, ScalarExpressionResolver.ScalarTypeContext context)
        {
            if (!JsonReturningCalls.ReturnsJson(call))
            {
                return;
            }

            var values = call.Parameters.Concat(call.JsonParameters.Select(p => p.JsonValue));
            foreach (var value in values)
            {
                if (value is null
                    || !ContainsColumnReference(value)
                    || ScalarExpressionResolver.ResolveScalarType(value, scopeChain, sourcePath, context) is not { Category: SqlTypeCategory.Float or SqlTypeCategory.Real or SqlTypeCategory.Vector } type
                    || JsonReturningCalls.CallTexts(call) is not { } texts)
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
    }
}
