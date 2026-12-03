using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Predicates;

public static class OrAcrossColumnsScanner
{
    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    public static IReadOnlyList<OrAcrossColumnsFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<OrAcrossColumnsFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog) : VariableTrackingModuleRule(catalog), IModuleRule
    {
        private readonly HashSet<QuerySpecification> _applySubqueries = [];

        private readonly HashSet<QuerySpecification> _existsSubqueries = [];

        private readonly HashSet<QuerySpecification> _tableHinted = [];

        private OrAcrossColumnsAnalyzer? _analyzer;

        public List<OrAcrossColumnsFinding> Findings { get; } = [];

        public void OnEnterSelectStatementScope(SelectStatement node, ModuleWalker walker) => MarkTableHinted(node);

        public void OnEnterInsertStatementScope(InsertStatement node, ModuleWalker walker) => MarkTableHinted(node);

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker) => MarkTableHinted(node);

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker) => MarkTableHinted(node);

        public void OnEnterMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker) => MarkTableHinted(node);

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (_tableHinted.Contains(node))
            {
                return;
            }

            _analyzer ??= new OrAcrossColumnsAnalyzer(sourcePath, Catalog, VariableTypes);
            var hints = TableHintMap.Build(node, []);
            RegisterSubqueries(node);
            if (_applySubqueries.Remove(node))
            {
                InspectSubquery(node, OrAcrossColumnsForm.CrossApplySubquery, hints, scopeChain, walker);
            }
            else if (_existsSubqueries.Remove(node))
            {
                InspectSubquery(node, OrAcrossColumnsForm.CorrelatedExistsSubquery, hints, scopeChain, walker);
            }

            InspectJoins(node, hints, scopeChain, walker);
        }

        private void MarkTableHinted(StatementWithCtesAndXmlNamespaces statement)
        {
            if (!statement.OptimizerHints.OfType<TableHintsOptimizerHint>().Any())
            {
                return;
            }

            var specifications = new SpecificationCollector();
            statement.Accept(specifications);
            _tableHinted.UnionWith(specifications.Specifications);
        }

        private void RegisterSubqueries(QuerySpecification node)
        {
            foreach (var conjunct in PredicateTreeWalker.FlattenAnd(node.WhereClause?.SearchCondition))
            {
                if (conjunct is ExistsPredicate { Subquery.QueryExpression: QuerySpecification inner })
                {
                    _existsSubqueries.Add(inner);
                }
            }

            foreach (var join in (node.FromClause?.TableReferences ?? []).SelectMany(PredicateTreeWalker.FlattenUnqualifiedJoins))
            {
                if (join is { UnqualifiedJoinType: UnqualifiedJoinType.CrossApply, SecondTableReference: QueryDerivedTable { QueryExpression: QuerySpecification inner } })
                {
                    _applySubqueries.Add(inner);
                }
            }
        }

        private void InspectSubquery(QuerySpecification node, OrAcrossColumnsForm form, TableHintMap hints, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (!IsPlainSelectOverOneTable(node, out var table))
            {
                return;
            }

            var conjuncts = PredicateTreeWalker.FlattenAnd(node.WhereClause?.SearchCondition).ToList();
            foreach (var or in conjuncts.OfType<BooleanBinaryExpression>().Where(IsOr))
            {
                Report(new OrSite(form, or, [.. conjuncts.Where(c => !ReferenceEquals(c, or))], [table], hints, scopeChain, walker));
            }
        }

        private void InspectJoins(QuerySpecification node, TableHintMap hints, ScopeChain scopeChain, ModuleWalker walker)
        {
            var joins = (node.FromClause?.TableReferences ?? []).SelectMany(PredicateTreeWalker.FlattenJoinNodes).ToList();
            var conjuncts = joins
                .SelectMany(j => PredicateTreeWalker.FlattenAnd(j.SearchCondition))
                .Concat(PredicateTreeWalker.FlattenAnd(node.WhereClause?.SearchCondition))
                .ToList();
            foreach (var join in joins)
            {
                var candidates = JoinCandidates(join);
                foreach (var or in PredicateTreeWalker.FlattenAnd(join.SearchCondition).OfType<BooleanBinaryExpression>().Where(IsOr))
                {
                    Report(new OrSite(OrAcrossColumnsForm.JoinOn, or, [.. conjuncts.Where(c => !ReferenceEquals(c, or))], candidates, hints, scopeChain, walker));
                }
            }
        }

        private void Report(OrSite site)
        {
            if (site.Candidates.Count > 0 && _analyzer!.Analyze(site) is { } finding)
            {
                Findings.Add(finding);
            }
        }

        private static bool IsOr(BooleanBinaryExpression expression) => expression.BinaryExpressionType == BooleanBinaryExpressionType.Or;

        private static IReadOnlyList<NamedTableReference> JoinCandidates(QualifiedJoin join) => join.QualifiedJoinType switch
        {
            QualifiedJoinType.Inner => [.. new[] { join.FirstTableReference, join.SecondTableReference }.OfType<NamedTableReference>()],
            QualifiedJoinType.LeftOuter => [.. new[] { join.SecondTableReference }.OfType<NamedTableReference>()],
            QualifiedJoinType.RightOuter => [.. new[] { join.FirstTableReference }.OfType<NamedTableReference>()],
            _ => [],
        };

        private static bool IsPlainSelectOverOneTable(QuerySpecification node, out NamedTableReference table)
        {
            table = null!;
            if (node.FromClause is not { TableReferences: [NamedTableReference named] }
                || node.TopRowFilter is not null
                || node.UniqueRowFilter != UniqueRowFilter.NotSpecified
                || node.GroupByClause is not null
                || node.HavingClause is not null
                || node.WindowClause is not null
                || node.OrderByClause is not null
                || node.OffsetClause is not null
                || node.ForClause is not null
                || !node.SelectElements.All(IsPlainSelectElement))
            {
                return false;
            }

            table = named;
            return true;
        }

        private static bool IsPlainSelectElement(SelectElement element) =>
            element is SelectStarExpression or SelectScalarExpression { Expression: ColumnReferenceExpression or Literal };
    }

    private sealed class SpecificationCollector : TSqlFragmentVisitor
    {
        public List<QuerySpecification> Specifications { get; } = [];

        public override void ExplicitVisit(QuerySpecification node)
        {
            Specifications.Add(node);
            base.ExplicitVisit(node);
        }
    }
}
