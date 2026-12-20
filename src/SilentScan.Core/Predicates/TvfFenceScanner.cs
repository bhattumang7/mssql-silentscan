using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;
using SilentScan.Core.Common;

namespace SilentScan.Core.Predicates;

public static class TvfFenceScanner
{
    public static IReadOnlyList<TvfFenceFinding> Scan(
        SqlParseResult parseResult, DatabaseCatalog catalog, IReadOnlyDictionary<string, TvfFenceOrigin> fenceMap)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog, fenceMap);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog, IReadOnlyDictionary<string, TvfFenceOrigin> fenceMap) =>
        new(sourcePath, catalog, fenceMap);

    internal static IReadOnlyList<TvfFenceFinding> Harvest(Rule rule) => rule.Findings;

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog, IReadOnlyDictionary<string, TvfFenceOrigin> fenceMap) : IModuleRule
    {
        public List<TvfFenceFinding> Findings { get; } = [];

        private readonly HashSet<QuerySpecification> _unionOperands = [];

        private FromClause? _soleSourceFromClause;

        private int _queryDepth;

        private int _blockedDepth;

        private readonly HashSet<FromClause> _withoutInterleavedExecution = [];

        private readonly HashSet<FromClause> _unknownLevel = [];

        private readonly OptimizerEnvironment _environment = OptimizerEnvironment.From(catalog);

        private bool _insideAStatementWithoutInterleavedExecution;

        private bool _insideUnknownLevelStatement;

        public void OnEnterTSqlBatch(TSqlBatch node, ModuleWalker walker) =>
            node.Accept(new InterleavedExecutionBlockers(_withoutInterleavedExecution, _unknownLevel, _environment));

        public void OnEnterBinaryQueryExpression(BinaryQueryExpression node, ModuleWalker walker) => CollectUnionOperands(node);

        public void OnEnterInsertStatementScope(InsertStatement node, ModuleWalker walker) => _blockedDepth++;

        public void OnLeaveInsertStatementScope(InsertStatement node, ModuleWalker walker) => _blockedDepth--;

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker) => _blockedDepth++;

        public void OnLeaveUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker) => _blockedDepth--;

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker) => _blockedDepth++;

        public void OnLeaveDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker) => _blockedDepth--;

        public void OnEnterMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker) => _blockedDepth++;

        public void OnLeaveMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker) => _blockedDepth--;

        public void OnEnterSelectStatementScope(SelectStatement node, ModuleWalker walker)
        {
            if (node.WithCtesAndXmlNamespaces is not null || node.Into is not null)
            {
                _blockedDepth++;
            }
        }

        public void OnLeaveSelectStatementScope(SelectStatement node, ModuleWalker walker)
        {
            if (node.WithCtesAndXmlNamespaces is not null || node.Into is not null)
            {
                _blockedDepth--;
            }
        }

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (_queryDepth == 0 && _blockedDepth == 0 && !_unionOperands.Contains(node) && SingleSourceQuery.IsPlain(node))
            {
                _soleSourceFromClause = node.FromClause;
            }

            _queryDepth++;
        }

        public void OnLeaveQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker) => _queryDepth--;

        private void CollectUnionOperands(QueryExpression expression)
        {
            switch (expression)
            {
                case BinaryQueryExpression binary:
                    CollectUnionOperands(binary.FirstQueryExpression);
                    CollectUnionOperands(binary.SecondQueryExpression);
                    break;
                case QueryParenthesisExpression parenthesis:
                    CollectUnionOperands(parenthesis.QueryExpression);
                    break;
                case QuerySpecification spec:
                    _unionOperands.Add(spec);
                    break;
            }
        }

        private bool IsSoleSource(TableReference tableReference) =>
            _soleSourceFromClause is { TableReferences: [var only] } && ReferenceEquals(only, tableReference);

        public void OnEnterFromClause(FromClause node, ModuleWalker walker)
        {
            _insideAStatementWithoutInterleavedExecution = _withoutInterleavedExecution.Contains(node);
            _insideUnknownLevelStatement = _unknownLevel.Contains(node);
            foreach (var tableReference in node.TableReferences)
            {
                Flatten(tableReference, isApplySecondSide: false);
            }
        }

        private void Flatten(TableReference tableReference, bool isApplySecondSide)
        {
            switch (tableReference)
            {
                case JoinTableReference join:
                    var isApply = join is UnqualifiedJoin { UnqualifiedJoinType: UnqualifiedJoinType.CrossApply or UnqualifiedJoinType.OuterApply };
                    Flatten(join.FirstTableReference, isApplySecondSide: false);
                    Flatten(join.SecondTableReference, isApplySecondSide: isApply);
                    break;

                case JoinParenthesisTableReference parenthesis:
                    Flatten(parenthesis.Join, isApplySecondSide);
                    break;

                case SchemaObjectFunctionTableReference function:
                    VisitFunctionReference(function, isApplySecondSide);
                    break;

                case NamedTableReference named:
                    VisitNamedReference(named);
                    break;
            }
        }

        private void VisitFunctionReference(SchemaObjectFunctionTableReference function, bool isApplySecondSide)
        {
            var qualifiedName = catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(function.SchemaObject));
            if (!catalog.TryGetTableValuedFunctionKind(qualifiedName, out var kind))
            {
                return;
            }

            if (kind is TableValuedFunctionKind.Inline)
            {
                TryEmitNestedFinding(
                    qualifiedName, function, FragmentTextRenderer.Render(function),
                    PassesRowOrSubqueryValueToFunction(qualifiedName, function, isApplySecondSide));
                return;
            }

            if (!isApplySecondSide)
            {
                return;
            }

            var argumentColumns = function.Parameters.SelectMany(CollectOuterColumnReferences)
                .Select(c => c.MultiPartIdentifier.Identifiers[^1].Value)
                .Distinct(catalog.IdentifierComparer)
                .ToList();

            if (argumentColumns.Count == 0)
            {
                return;
            }

            Findings.Add(new TvfFenceFinding(
                TvfFenceFindingKind.CorrelatedApply,
                FunctionQualifiedName: qualifiedName,
                ReferencedObjectQualifiedName: qualifiedName,
                FunctionKind: kind,
                SourcePath: sourcePath,
                Line: function.StartLine,
                Column: function.StartColumn,
                CorrelatedOuterColumns: argumentColumns,
                ReferenceFragmentText: FragmentTextRenderer.Render(function)));
        }

        private void VisitNamedReference(NamedTableReference named)
        {
            var qualifiedName = catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(named.SchemaObject));
            TryEmitNestedFinding(qualifiedName, named, FragmentTextRenderer.Render(named), blockedByArgument: false);
        }

        private bool EstimateIsInheritedFromTheFence =>
            _insideAStatementWithoutInterleavedExecution
            || (!_insideUnknownLevelStatement
                && (catalog.IsScopedConfigurationDisabled("INTERLEAVED_EXECUTION_TVF") || catalog.IsScopedConfigurationDisabled("PARAMETER_SNIFFING")));

        private bool PassesRowOrSubqueryValueToFunction(string qualifiedName, SchemaObjectFunctionTableReference function, bool isApplySecondSide)
        {
            if (!fenceMap.TryGetValue(qualifiedName, out var origin)
                || origin.PassedInlineParameters is not { } passed
                || !catalog.TryGetProcedureParameters(qualifiedName, out var formals))
            {
                return false;
            }

            return function.Parameters
                .Zip(formals)
                .Where(pair => passed.Contains(pair.Second.Name, catalog.IdentifierComparer))
                .Any(pair => ContainsSubquery(pair.First) || isApplySecondSide && CollectOuterColumnReferences(pair.First).Count > 0);
        }

        private void TryEmitNestedFinding(string qualifiedName, TableReference reference, string fragmentText, bool blockedByArgument)
        {
            if (!fenceMap.TryGetValue(qualifiedName, out var origin)
                || !(EstimateIsInheritedFromTheFence || blockedByArgument || origin.FunctionKind == TableValuedFunctionKind.Clr))
            {
                return;
            }

            if (origin.SoleRowSource && IsSoleSource(reference))
            {
                return;
            }

            Findings.Add(new TvfFenceFinding(
                TvfFenceFindingKind.NestedUnderViewOrTvf,
                FunctionQualifiedName: origin.FunctionQualifiedName,
                ReferencedObjectQualifiedName: qualifiedName,
                FunctionKind: origin.FunctionKind,
                SourcePath: sourcePath,
                Line: reference.StartLine,
                Column: reference.StartColumn,
                Depth: origin.Depth,
                OriginSourcePath: origin.OriginSourcePath,
                OriginLine: origin.OriginLine,
                ReferenceFragmentText: fragmentText));
        }

        private static bool ContainsSubquery(ScalarExpression argument)
        {
            var finder = new SubqueryCollector();
            argument.Accept(finder);
            return finder.Found.Count > 0;
        }

        private List<ColumnReferenceExpression> CollectOuterColumnReferences(ScalarExpression argument)
        {
            var direct = new ColumnReferenceCollector();
            argument.Accept(direct);
            var subqueries = new SubqueryCollector();
            argument.Accept(subqueries);
            return [.. direct.Found, .. subqueries.Found.SelectMany(CorrelatedColumnReferences)];
        }

        private IEnumerable<ColumnReferenceExpression> CorrelatedColumnReferences(ScalarSubquery subquery)
        {
            var sources = new TableAliasCollector();
            subquery.QueryExpression.Accept(sources);
            var references = new RawColumnCollector();
            subquery.QueryExpression.Accept(references);
            return references.Found.Where(column =>
                column.MultiPartIdentifier is { Identifiers: [.., var qualifier, _] }
                && !sources.Aliases.Contains(qualifier.Value, catalog.IdentifierComparer));
        }

        private class RawColumnCollector : TSqlFragmentVisitor
        {
            public List<ColumnReferenceExpression> Found { get; } = [];

            public override void ExplicitVisit(ColumnReferenceExpression node) => Found.Add(node);
        }

        private sealed class ColumnReferenceCollector : RawColumnCollector
        {
            public override void ExplicitVisit(ScalarSubquery node)
            {
                _ = node;
            }
        }

        private sealed class SubqueryCollector : TSqlFragmentVisitor
        {
            public List<ScalarSubquery> Found { get; } = [];

            public override void ExplicitVisit(ScalarSubquery node) => Found.Add(node);
        }

        private sealed class TableAliasCollector : TSqlFragmentVisitor
        {
            public List<string> Aliases { get; } = [];

            public override void ExplicitVisit(NamedTableReference node) =>
                Aliases.Add(Common.SchemaObjectNameHelper.AliasOf(node));
        }
    }
}
