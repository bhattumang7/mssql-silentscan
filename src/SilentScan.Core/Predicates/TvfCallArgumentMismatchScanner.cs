using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Predicates;

public static class TvfCallArgumentMismatchScanner
{
    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    public static IReadOnlyList<TvfCallArgumentMismatchFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog, parseResult.Fragment);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog, TSqlFragment fragment) =>
        new(sourcePath, catalog, [.. SetOptionByStatementResolver.Resolve(fragment, SetOptions.NumericRoundAbort, setting: true).Where(e => e.Value).Select(e => (e.Key.FirstTokenIndex, e.Key.LastTokenIndex))]);

    internal static IReadOnlyList<TvfCallArgumentMismatchFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog, List<(int First, int Last)> numericRoundAbortSpans) : VariableTrackingModuleRule(catalog), IModuleRule
    {
        public List<TvfCallArgumentMismatchFinding> Findings { get; } = [];

        public void OnEnterFromClause(FromClause node, ModuleWalker walker)
        {
            foreach (var tableReference in node.TableReferences)
            {
                Flatten(tableReference, walker);
            }
        }

        private void Flatten(TableReference tableReference, ModuleWalker walker)
        {
            switch (tableReference)
            {
                case JoinTableReference join:
                    Flatten(join.FirstTableReference, walker);
                    Flatten(join.SecondTableReference, walker);
                    break;

                case JoinParenthesisTableReference parenthesis:
                    Flatten(parenthesis.Join, walker);
                    break;

                case SchemaObjectFunctionTableReference function:
                    VisitFunctionReference(function, walker);
                    break;
            }
        }

        private void VisitFunctionReference(SchemaObjectFunctionTableReference function, ModuleWalker walker)
        {
            var qualifiedName = Catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(function.SchemaObject));
            if (!Catalog.TryGetTableValuedFunctionKind(qualifiedName, out var kind) || kind is not (TableValuedFunctionKind.Inline or TableValuedFunctionKind.MultiStatement)
                || !Catalog.TryGetProcedureParameters(qualifiedName, out var formalParameters))
            {
                return;
            }

            InspectArguments(qualifiedName, function, function.Parameters, formalParameters, walker.CurrentScopeChain(), walker, false);
        }

        public void OnEnterFunctionCall(FunctionCall node, ModuleWalker walker)
        {
            if (node.CallTarget is not MultiPartIdentifierCallTarget)
            {
                return;
            }

            var qualifiedName = Catalog.ResolveSynonymName(SchemaObjectNameHelper.QualifyFunctionCall(node));
            if (Catalog.TryGetScalarFunctionReturnType(qualifiedName, out _) && Catalog.TryGetProcedureParameters(qualifiedName, out var formalParameters))
            {
                InspectArguments(qualifiedName, node, node.Parameters, formalParameters, walker.CurrentScopeChain(), walker, true);
            }
        }

        private bool InNumericRoundAbortStatement(TSqlFragment site) =>
            numericRoundAbortSpans.Exists(span => span.First <= site.FirstTokenIndex && site.LastTokenIndex <= span.Last);

        private void InspectArguments(
            string qualifiedName, TSqlFragment site, IList<ScalarExpression> arguments, IReadOnlyList<ProcedureParameterInfo> formalParameters, ScopeChain scopeChain, ModuleWalker walker, bool isScalarFunction)
        {
            var count = Math.Min(arguments.Count, formalParameters.Count);
            for (var i = 0; i < count; i++)
            {
                var formal = formalParameters[i];
                if (formal.Type is not { } formalType)
                {
                    continue;
                }

                var argumentExpression = arguments[i];
                var scalarContext = new ScalarExpressionResolver.ScalarTypeContext(null, Catalog.TypeAliases, Catalog, VariableTypes);
                var argumentType = ScalarExpressionResolver.ResolveScalarType(
                    argumentExpression, scopeChain, sourcePath, scalarContext);

                if (WriteLossClassifier.Classify(
                        formalType, argumentType, argumentExpression, isVariableTarget: true,
                        defaultCollation: Catalog.DefaultCollation, compatibilityLevel: Catalog.CompatibilityLevel,
                        operandType: expr => ScalarExpressionResolver.ResolveScalarType(expr, scopeChain, sourcePath, scalarContext)) is not { } kindResult
                    || argumentType is null
                    || (InNumericRoundAbortStatement(site) && WriteLossClassifier.RaisesUnderNumericRoundAbort(kindResult, formalType, argumentType)))
                {
                    continue;
                }

                var display = argumentExpression is VariableReference variableRef
                    ? variableRef.Name
                    : FragmentTextRenderer.Render(argumentExpression);

                Findings.Add(new TvfCallArgumentMismatchFinding(
                    walker.CurrentProcScope, qualifiedName, formal.Name, display, argumentType.ToString(), formalType.ToString(),
                    kindResult, sourcePath, argumentExpression.StartLine, argumentExpression.StartColumn, IsScalarFunction: isScalarFunction));
            }
        }
    }
}
