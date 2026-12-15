using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Predicates;

public static class DynamicDataMaskingScanner
{
    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    public static IReadOnlyList<DynamicDataMaskingFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<DynamicDataMaskingFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog) : IModuleRule
    {
        private readonly HashSet<(TSqlFragment Node, string Table, string Column)> _reported = [];

        public List<DynamicDataMaskingFinding> Findings { get; } = [];

        private readonly Dictionary<OrderByClause, IList<SelectElement>> _selectListsByOrderBy = [];

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (node.OrderByClause is { } orderBy)
            {
                _selectListsByOrderBy[orderBy] = node.SelectElements;
            }
        }

        public void OnBooleanComparisonExpression(BooleanComparisonExpression node, ModuleWalker walker) =>
            InspectOperands(node, walker, "comparison", node.FirstExpression, node.SecondExpression);

        public void OnBooleanTernaryExpression(BooleanTernaryExpression node, ModuleWalker walker) =>
            InspectOperands(node, walker, "BETWEEN range comparison", node.FirstExpression, node.SecondExpression, node.ThirdExpression);

        public void OnLikePredicate(LikePredicate node, ModuleWalker walker) =>
            InspectOperands(node, walker, "LIKE pattern match", node.FirstExpression, node.SecondExpression);

        public void OnInPredicate(InPredicate node, ModuleWalker walker) =>
            InspectOperands(node, walker, "IN list comparison", node.Expression);

        public void OnEnterGroupByClause(GroupByClause node, ModuleWalker walker)
        {
            var scopeChain = walker.CurrentScopeChain();
            foreach (var spec in node.GroupingSpecifications.OfType<ExpressionGroupingSpecification>())
            {
                InspectOperand(spec, walker, scopeChain, "GROUP BY", spec.Expression);
            }
        }

        public void OnEnterOrderByClause(OrderByClause node, ModuleWalker walker)
        {
            var scopeChain = walker.CurrentScopeChain();
            foreach (var element in node.OrderByElements)
            {
                InspectOperand(element, walker, scopeChain, "ORDER BY", ThroughSelectAlias(node, element.Expression));
            }
        }

        private ScalarExpression ThroughSelectAlias(OrderByClause orderBy, ScalarExpression key) =>
            key is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [{ Value: var name }] }
            && _selectListsByOrderBy.TryGetValue(orderBy, out var selectList)
            && selectList.OfType<SelectScalarExpression>().FirstOrDefault(
                element => element.ColumnName?.Value is { } alias && catalog.IdentifierComparer.Equals(alias, name)) is { } aliased
                ? aliased.Expression
                : key;

        public void OnEnterSelectScalarExpression(SelectScalarExpression node, ModuleWalker walker)
        {
            var expression = Unwrap(node.Expression);
            if (expression is null or ColumnReferenceExpression)
            {
                return;
            }

            var scopeChain = walker.CurrentScopeChain();
            var sink = new HashSet<(string Table, string Column)>(TableColumnKeyComparer.For(catalog));
            expression.Accept(new BaseColumnResolver.ColumnReferenceCollector(sourcePath, scopeChain, sink, catalog, valuePositionsOnly: true));

            if (PassThroughLeaves(expression) is { } leaves && DistinctMaskFunctionCount(leaves, scopeChain, walker) <= 1)
            {
                return;
            }

            foreach (var (table, columnName) in sink)
            {
                var catalogColumn = catalog.Find(table, walker.CurrentProcScope)?.FindColumn(columnName, catalog.IdentifierComparer);
                if (catalogColumn is { IsMasked: true })
                {
                    Report(node, table, catalogColumn, "SELECT list expression", DynamicDataMaskingFindingKind.ComputedExpressionCollapse);
                }
            }
        }

        private int DistinctMaskFunctionCount(List<ColumnReferenceExpression> leaves, ScopeChain scopeChain, ModuleWalker walker)
        {
            var functions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var leaf in leaves)
            {
                var leafSink = new HashSet<(string Table, string Column)>(TableColumnKeyComparer.For(catalog));
                leaf.Accept(new BaseColumnResolver.ColumnReferenceCollector(sourcePath, scopeChain, leafSink, catalog, valuePositionsOnly: true));
                foreach (var (table, columnName) in leafSink)
                {
                    if (catalog.Find(table, walker.CurrentProcScope)?.FindColumn(columnName, catalog.IdentifierComparer) is { IsMasked: true } column)
                    {
                        functions.Add(column.MaskingFunctionName ?? "default");
                    }
                }
            }

            return functions.Count;
        }

        private static List<ColumnReferenceExpression>? PassThroughLeaves(ScalarExpression expression)
        {
            var leaves = new List<ColumnReferenceExpression>();
            return CollectPassThroughLeaves(expression, leaves) ? leaves : null;
        }

        private static bool CollectPassThroughLeaves(ScalarExpression? expression, List<ColumnReferenceExpression> leaves)
        {
            switch (Unwrap(expression))
            {
                case ColumnReferenceExpression { ColumnType: not ColumnType.Wildcard } column:
                    leaves.Add(column);
                    return true;
                case Literal or VariableReference:
                    return true;
                case SearchedCaseExpression searched:
                    return searched.WhenClauses.All(w => CollectPassThroughLeaves(w.ThenExpression, leaves))
                        && (searched.ElseExpression is null || CollectPassThroughLeaves(searched.ElseExpression, leaves));
                case SimpleCaseExpression simple:
                    return simple.WhenClauses.All(w => CollectPassThroughLeaves(w.ThenExpression, leaves))
                        && (simple.ElseExpression is null || CollectPassThroughLeaves(simple.ElseExpression, leaves));
                case IIfCall iif:
                    return CollectPassThroughLeaves(iif.ThenExpression, leaves) && CollectPassThroughLeaves(iif.ElseExpression, leaves);
                case CoalesceExpression coalesce:
                    return coalesce.Expressions.All(e => CollectPassThroughLeaves(e, leaves));
                case NullIfExpression nullIf:
                    return CollectPassThroughLeaves(nullIf.FirstExpression, leaves);
                default:
                    return false;
            }
        }

        private void InspectOperands(TSqlFragment node, ModuleWalker walker, string context, params ScalarExpression?[] operands)
        {
            var scopeChain = walker.CurrentScopeChain();
            foreach (var operand in operands)
            {
                InspectOperand(node, walker, scopeChain, context, operand);
            }
        }

        private void InspectOperand(TSqlFragment node, ModuleWalker walker, ScopeChain scopeChain, string context, ScalarExpression? operand)
        {
            if (Unwrap(operand) is not ColumnReferenceExpression columnRef)
            {
                return;
            }

            if (walker.ResolveCatalogColumn(columnRef, scopeChain) is { Column.IsMasked: true } resolved)
            {
                Report(node, resolved.TableQualifiedName, resolved.Column, context, DynamicDataMaskingFindingKind.PredicateExposure);
            }
        }

        private void Report(TSqlFragment node, string table, CatalogColumn column, string context, DynamicDataMaskingFindingKind kind)
        {
            if (!_reported.Add((node, table, column.Name)))
            {
                return;
            }

            Findings.Add(new DynamicDataMaskingFinding(
                table, column.Name, column.MaskingFunctionName ?? "default", context,
                sourcePath, node.StartLine, node.StartColumn, kind));
        }

        private static ScalarExpression? Unwrap(ScalarExpression? expression) =>
            SilentScan.Core.Common.AstUnwrap.Scalar(expression);
    }
}
