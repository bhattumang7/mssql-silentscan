using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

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

        private readonly Dictionary<QuerySpecification, ScopeChain> _scopesBySpecification = [];

        private readonly HashSet<QueryExpression> _rootQueryExpressions = [];

        private readonly HashSet<SelectElement> _elementsOfNestedUnions = [];

        public void OnEnterSelectStatementScope(SelectStatement node, ModuleWalker walker)
        {
            if (node.QueryExpression is { } root)
            {
                _rootQueryExpressions.Add(root);
            }
        }

        public void OnEnterBinaryQueryExpression(BinaryQueryExpression node, ModuleWalker walker)
        {
            if (_rootQueryExpressions.Contains(node))
            {
                return;
            }

            var branches = new List<QuerySpecification>();
            CollectUnionBranches(node, branches);
            foreach (var element in branches.SelectMany(branch => branch.SelectElements))
            {
                _elementsOfNestedUnions.Add(element);
            }
        }

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            _scopesBySpecification[node] = scopeChain;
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
            if (expression is null or ColumnReferenceExpression || _elementsOfNestedUnions.Contains(node))
            {
                return;
            }

            var scopeChain = walker.CurrentScopeChain();
            var sink = new HashSet<(string Table, string Column)>(TableColumnKeyComparer.For(catalog));
            expression.Accept(new BaseColumnResolver.ColumnReferenceCollector(sourcePath, scopeChain, sink, catalog, valuePositionsOnly: true));
            var udfCollector = new ScalarUdfMaskedColumnCollector(catalog);
            expression.Accept(udfCollector);
            foreach (var item in udfCollector.MaskedColumns)
            {
                sink.Add(item);
            }

            if (PassThroughLeaves(expression, ColumnTypeResolver(scopeChain, walker)) is { } leaves && DistinctMaskFunctionCount(leaves, scopeChain, walker) <= 1)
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

        public void OnLeaveSelectStatementScope(SelectStatement node, ModuleWalker walker)
        {
            var branches = new List<QuerySpecification>();
            if (node.QueryExpression is not BinaryQueryExpression || !CollectUnionBranches(node.QueryExpression, branches))
            {
                return;
            }

            var width = branches.Min(b => b.SelectElements.Count);
            for (var position = 0; position < width; position++)
            {
                InspectUnionPosition(branches, position, walker);
            }
        }

        private static bool CollectUnionBranches(QueryExpression expression, List<QuerySpecification> branches)
        {
            switch (expression)
            {
                case QuerySpecification specification:
                    branches.Add(specification);
                    return true;
                case QueryParenthesisExpression parenthesis:
                    return CollectUnionBranches(parenthesis.QueryExpression, branches);
                case BinaryQueryExpression { BinaryQueryExpressionType: BinaryQueryExpressionType.Union } union:
                    return CollectUnionBranches(union.FirstQueryExpression, branches) && CollectUnionBranches(union.SecondQueryExpression, branches);
                default:
                    return false;
            }
        }

        private void InspectUnionPosition(List<QuerySpecification> branches, int position, ModuleWalker walker)
        {
            var resolved = new List<(SelectScalarExpression Element, string Table, CatalogColumn Column)>();
            foreach (var branch in branches)
            {
                if (branch.SelectElements[position] is not SelectScalarExpression element
                    || !_scopesBySpecification.TryGetValue(branch, out var scopeChain)
                    || PassThroughLeaves(element.Expression, ColumnTypeResolver(scopeChain, walker)) is not { } leaves)
                {
                    return;
                }

                foreach (var leaf in leaves)
                {
                    if (walker.ResolveCatalogColumn(leaf, scopeChain) is { Column.IsMasked: true } masked)
                    {
                        resolved.Add((element, masked.TableQualifiedName, masked.Column));
                    }
                }
            }

            if (resolved.Select(r => MaskFunctionKey(r.Column)).Distinct().Count() <= 1)
            {
                return;
            }

            foreach (var (element, table, column) in resolved)
            {
                Report(element, table, column, "UNION output column", DynamicDataMaskingFindingKind.ComputedExpressionCollapse);
            }
        }

        private static (string Identity, SqlType? Type) MaskFunctionKey(CatalogColumn column)
        {
            var identity = column.MaskingFunctionIdentity ?? column.MaskingFunctionName ?? "default";
            return (identity, identity.StartsWith("default", StringComparison.Ordinal) ? null : column.Type);
        }

        private int DistinctMaskFunctionCount(List<ColumnReferenceExpression> leaves, ScopeChain scopeChain, ModuleWalker walker)
        {
            var functions = new HashSet<(string Identity, SqlType? Type)>();
            foreach (var leaf in leaves)
            {
                var leafSink = new HashSet<(string Table, string Column)>(TableColumnKeyComparer.For(catalog));
                leaf.Accept(new BaseColumnResolver.ColumnReferenceCollector(sourcePath, scopeChain, leafSink, catalog, valuePositionsOnly: true));
                foreach (var (table, columnName) in leafSink)
                {
                    if (catalog.Find(table, walker.CurrentProcScope)?.FindColumn(columnName, catalog.IdentifierComparer) is { IsMasked: true } column)
                    {
                        functions.Add(MaskFunctionKey(column));
                    }
                }
            }

            return functions.Count;
        }

        private static Func<ColumnReferenceExpression, SqlType?> ColumnTypeResolver(ScopeChain scopeChain, ModuleWalker walker) =>
            column => walker.ResolveCatalogColumn(column, scopeChain)?.Column.Type;

        private List<ColumnReferenceExpression>? PassThroughLeaves(ScalarExpression expression, Func<ColumnReferenceExpression, SqlType?> columnType)
        {
            var leaves = new List<ColumnReferenceExpression>();
            return CollectPassThroughLeaves(expression, leaves, columnType) ? leaves : null;
        }

        private bool IsIdentityConversion(ScalarExpression? operand, DataTypeReference? target, Func<ColumnReferenceExpression, SqlType?> columnType) =>
            Unwrap(operand) is ColumnReferenceExpression { ColumnType: not ColumnType.Wildcard } column
            && columnType(column) is { } declared
            && SqlTypeReferenceResolver.Resolve(target!, columnCollation: null, catalog.TypeAliases) is { } converted
            && declared with { Collation = null } == converted with { Collation = null };

        private bool CollectPassThroughLeaves(ScalarExpression? expression, List<ColumnReferenceExpression> leaves, Func<ColumnReferenceExpression, SqlType?> columnType)
        {
            switch (Unwrap(expression))
            {
                case ColumnReferenceExpression { ColumnType: not ColumnType.Wildcard } column:
                    leaves.Add(column);
                    return true;
                case Literal or VariableReference:
                    return true;
                case CastCall cast when IsIdentityConversion(cast.Parameter, cast.DataType, columnType):
                    return CollectPassThroughLeaves(cast.Parameter, leaves, columnType);
                case ConvertCall convert when convert.Style is null && IsIdentityConversion(convert.Parameter, convert.DataType, columnType):
                    return CollectPassThroughLeaves(convert.Parameter, leaves, columnType);
                case SearchedCaseExpression searched:
                    return searched.WhenClauses.All(w => CollectPassThroughLeaves(w.ThenExpression, leaves, columnType))
                        && (searched.ElseExpression is null || CollectPassThroughLeaves(searched.ElseExpression, leaves, columnType));
                case SimpleCaseExpression simple:
                    return simple.WhenClauses.All(w => CollectPassThroughLeaves(w.ThenExpression, leaves, columnType))
                        && (simple.ElseExpression is null || CollectPassThroughLeaves(simple.ElseExpression, leaves, columnType));
                case IIfCall iif:
                    return CollectPassThroughLeaves(iif.ThenExpression, leaves, columnType) && CollectPassThroughLeaves(iif.ElseExpression, leaves, columnType);
                case CoalesceExpression coalesce:
                    return coalesce.Expressions.All(e => CollectPassThroughLeaves(e, leaves, columnType));
                case NullIfExpression nullIf:
                    return CollectPassThroughLeaves(nullIf.FirstExpression, leaves, columnType);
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

        private sealed class ScalarUdfMaskedColumnCollector(DatabaseCatalog catalog) : TSqlFragmentVisitor
        {
            public List<(string Table, string Column)> MaskedColumns { get; } = [];

            public override void Visit(FunctionCall node)
            {
                if (node.CallTarget is MultiPartIdentifierCallTarget { MultiPartIdentifier.Identifiers: { Count: >= 1 } ids }
                    && node.FunctionName?.Value is { } fnName)
                {
                    var schema = ids[^1].Value;
                    var qualifiedName = $"{schema}.{fnName}";
                    if (catalog.TryGetScalarUdfInfo(qualifiedName, out var info) && info?.Body is { } body)
                    {
                        MaskedColumns.AddRange(MaskedColumnsReadBy(body));
                    }
                }
            }

            private IEnumerable<(string Table, string Column)> MaskedColumnsReadBy(FunctionStatementBody body)
            {
                var collector = new FunctionBodyMaskedColumnCollector(catalog);
                body.Accept(new ModuleWalker(string.Empty, catalog, EmptyFunctionViews, rules: [collector]));
                return collector.Found;
            }
        }

        private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyFunctionViews =
            new Dictionary<string, ResolvedRelation>();

        private sealed class FunctionBodyMaskedColumnCollector(DatabaseCatalog catalog) : IModuleRule
        {
            public HashSet<(string Table, string Column)> Found { get; } = [];

            public void OnEnterQuerySpecificationScope(QuerySpecification node, IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain, ModuleWalker walker)
            {
                var sink = new HashSet<(string Table, string Column)>(TableColumnKeyComparer.For(catalog));
                node.Accept(new BaseColumnResolver.ColumnReferenceCollector(string.Empty, scopeChain, sink, catalog, valuePositionsOnly: true));
                foreach (var (table, columnName) in sink)
                {
                    if (catalog.Find(table, walker.CurrentProcScope)?.FindColumn(columnName, catalog.IdentifierComparer) is { IsMasked: true })
                    {
                        Found.Add((table, columnName));
                    }
                }
            }
        }
    }
}
