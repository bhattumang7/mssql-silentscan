using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Optimizer.Cascades;

public static class QueryToLogicalTreeBuilder
{
    private const int MaxExpansionDepth = 12;

    private sealed record ExpansionContext(
        DatabaseCatalog Catalog,
        Dictionary<string, CommonTableExpression> CtesByName,
        HashSet<string> ActiveNames,
        int Depth)
    {
        public ExpansionContext Enter(string name)
        {
            var next = new HashSet<string>(ActiveNames, StringComparer.OrdinalIgnoreCase) { name };
            return this with { ActiveNames = next, Depth = Depth + 1 };
        }

        public ExpansionContext Deeper() => this with { Depth = Depth + 1 };
    }

    private sealed class AliasTableMap() : Dictionary<string, CatalogTable>(StringComparer.OrdinalIgnoreCase)
    {
        public Dictionary<string, Dictionary<string, string>> ColumnAliases { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, HashSet<string>> ComputedColumns { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, Dictionary<string, HashSet<string>>> ComputedColumnInputs { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void RegisterColumnAlias(string alias, string projectedName, string underlyingName)
        {
            if (string.Equals(projectedName, underlyingName, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!ColumnAliases.TryGetValue(alias, out var map))
            {
                map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                ColumnAliases[alias] = map;
            }

            map[projectedName] = underlyingName;
        }

        public void RegisterComputedColumn(string alias, string projectedName, HashSet<string>? inputColumns = null)
        {
            if (!ComputedColumns.TryGetValue(alias, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                ComputedColumns[alias] = set;
            }

            set.Add(projectedName);
            if (inputColumns is { Count: > 0 })
            {
                if (!ComputedColumnInputs.TryGetValue(alias, out var inputMap))
                {
                    inputMap = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                    ComputedColumnInputs[alias] = inputMap;
                }

                inputMap[projectedName] = inputColumns;
            }
        }

        public bool IsComputedColumn(string alias, string projectedName) =>
            ComputedColumns.TryGetValue(alias, out var set) && set.Contains(projectedName);

        public bool TryGetComputedColumnInputs(string alias, string projectedName, out HashSet<string> inputs)
        {
            if (ComputedColumnInputs.TryGetValue(alias, out var inputMap) && inputMap.TryGetValue(projectedName, out var found))
            {
                inputs = found;
                return true;
            }

            inputs = [];
            return false;
        }

        public bool TryMapColumn(string alias, string projectedName, out string underlyingName)
        {
            if (!ColumnAliases.TryGetValue(alias, out var map) || !map.TryGetValue(projectedName, out var current))
            {
                underlyingName = projectedName;
                return false;
            }

            for (var hop = 0; hop < 8; hop++)
            {
                if (!map.TryGetValue(current, out var next) || string.Equals(next, current, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                current = next;
            }

            underlyingName = current;
            return true;
        }
    }

    public static ILogicalOp BuildFromStatement(TSqlStatement statement, DatabaseCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(catalog);

        return statement switch
        {
            SelectStatement select => Build(select, catalog),
            InsertStatement { InsertSpecification.InsertSource: SelectInsertSource selSource } insert =>
                BuildWithCtes(insert.WithCtesAndXmlNamespaces, selSource.Select, catalog),
            UpdateStatement update => BuildFromUpdateOrDelete(
                update.WithCtesAndXmlNamespaces,
                update.UpdateSpecification.FromClause,
                update.UpdateSpecification.Target,
                update.UpdateSpecification.WhereClause,
                update.UpdateSpecification.TopRowFilter,
                catalog),
            DeleteStatement delete => BuildFromUpdateOrDelete(
                delete.WithCtesAndXmlNamespaces,
                delete.DeleteSpecification.FromClause,
                delete.DeleteSpecification.Target,
                delete.DeleteSpecification.WhereClause,
                delete.DeleteSpecification.TopRowFilter,
                catalog),
            _ => new LogUnmodeled($"Statement '{statement.GetType().Name}' is outside the modeled scope."),
        };
    }

    public static ILogicalOp Build(SelectStatement statement, DatabaseCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(catalog);

        return BuildWithCtes(statement.WithCtesAndXmlNamespaces, statement.QueryExpression, catalog);
    }

    private static ILogicalOp BuildWithCtes(
        WithCtesAndXmlNamespaces? withClause,
        QueryExpression queryExpression,
        DatabaseCatalog catalog)
    {
        var cteMap = new Dictionary<string, CommonTableExpression>(StringComparer.OrdinalIgnoreCase);
        if (withClause is not null)
        {
            foreach (var cte in withClause.CommonTableExpressions)
            {
                if (cte.ExpressionName?.Value is { } name)
                {
                    cteMap[name] = cte;
                }
            }
        }

        var ctx = new ExpansionContext(catalog, cteMap, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0);
        return BuildQueryExpression(queryExpression, ctx);
    }

    private static ILogicalOp BuildFromUpdateOrDelete(
        WithCtesAndXmlNamespaces? withClause,
        FromClause? fromClause,
        TableReference? target,
        WhereClause? whereClause,
        TopRowFilter? topRowFilter,
        DatabaseCatalog catalog)
    {
        IList<TableReference>? tableRefs = fromClause?.TableReferences;
        if (tableRefs is null || tableRefs.Count == 0)
        {
            if (target is null)
            {
                return new LogUnmodeled("DML statement has no target or FROM clause.");
            }

            tableRefs = [target];
        }
        else if (target is NamedTableReference targetNamed && !FromClauseContainsTarget(tableRefs, targetNamed))
        {
            var combined = new List<TableReference>(tableRefs.Count + 1) { target };
            combined.AddRange(tableRefs);
            tableRefs = combined;
        }

        var cteMap = new Dictionary<string, CommonTableExpression>(StringComparer.OrdinalIgnoreCase);
        if (withClause is not null)
        {
            foreach (var cte in withClause.CommonTableExpressions)
            {
                if (cte.ExpressionName?.Value is { } name)
                {
                    cteMap[name] = cte;
                }
            }
        }

        var ctx = new ExpansionContext(catalog, cteMap, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0);
        var tablesByAlias = new AliasTableMap();
        var columnsByAlias = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var outerAliasMap = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var hasWildcard = true;

        var op = BuildFromTree(tableRefs, ctx, tablesByAlias, columnsByAlias, outerAliasMap, ref hasWildcard);
        if (op is LogUnmodeled)
        {
            return op;
        }

        op = PopulateRequiredColumns(op, tablesByAlias, columnsByAlias, outerAliasMap, hasWildcard);

        if (whereClause?.SearchCondition is { } whereExpr)
        {
            op = ApplyWhereClause(op, whereExpr, tablesByAlias, outerAliasMap, ctx);
            if (op is LogUnmodeled)
            {
                return op;
            }
        }

        if (topRowFilter is not null)
        {
            op = ApplyTopFilter(op, topRowFilter);
        }

        return op;
    }

    private static bool FromClauseContainsTarget(IList<TableReference> tableRefs, NamedTableReference target)
    {
        var targetName = target.SchemaObject.BaseIdentifier.Value;
        var targetAlias = target.Alias?.Value;
        var found = false;
        void Walk(TableReference tr)
        {
            if (found)
            {
                return;
            }

            switch (tr)
            {
                case NamedTableReference n:
                    if (string.Equals(n.SchemaObject.BaseIdentifier.Value, targetName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(n.Alias?.Value, targetName, StringComparison.OrdinalIgnoreCase)
                        || (targetAlias is not null && string.Equals(n.Alias?.Value, targetAlias, StringComparison.OrdinalIgnoreCase)))
                    {
                        found = true;
                    }
                    break;
                case TableReferenceWithAlias aliased:
                    if (string.Equals(aliased.Alias?.Value, targetName, StringComparison.OrdinalIgnoreCase)
                        || (targetAlias is not null && string.Equals(aliased.Alias?.Value, targetAlias, StringComparison.OrdinalIgnoreCase)))
                    {
                        found = true;
                    }
                    break;
                case JoinTableReference j:
                    Walk(j.FirstTableReference);
                    Walk(j.SecondTableReference);
                    break;
                case JoinParenthesisTableReference p:
                    Walk(p.Join);
                    break;
            }
        }

        foreach (var tr in tableRefs)
        {
            Walk(tr);
        }

        return found;
    }

    private static ILogicalOp BuildQueryExpression(QueryExpression queryExpr, ExpansionContext ctx)
    {
        if (ctx.Depth > MaxExpansionDepth)
        {
            return new LogUnmodeled("Query nesting depth exceeded modeled limit.");
        }

        if (queryExpr is QueryParenthesisExpression paren)
        {
            var innerOp = BuildQueryExpression(paren.QueryExpression, ctx);
            if (innerOp is LogUnmodeled)
            {
                return innerOp;
            }

            return ApplyOrderByAndOffset(innerOp, paren.OrderByClause, paren.OffsetClause, topFilter: null);
        }

        if (queryExpr is BinaryQueryExpression bin)
        {
            var left = BuildQueryExpression(bin.FirstQueryExpression, ctx);
            if (left is LogUnmodeled)
            {
                return left;
            }

            var right = BuildQueryExpression(bin.SecondQueryExpression, ctx);
            if (right is LogUnmodeled)
            {
                return right;
            }

            ILogicalOp binOp;
            if (bin.BinaryQueryExpressionType == BinaryQueryExpressionType.Intersect)
            {
                var setPreds = BuildSetOperationJoinPredicates(bin.FirstQueryExpression, bin.SecondQueryExpression, left, right);
                var leftCols = setPreds.Count > 0 ? setPreds.Select(p => p.LeftColumnName).ToList() : CollectOpColumnNamesInOrder(left);
                var leftDistinct = leftCols.Count > 0 ? new LogGroupBy(left, leftCols, HasAggregateExpressions: false) : left;
                binOp = new LogJoin(leftDistinct, right, JoinKind.LeftSemi, setPreds);
            }
            else if (bin.BinaryQueryExpressionType == BinaryQueryExpressionType.Except)
            {
                var setPreds = BuildSetOperationJoinPredicates(bin.FirstQueryExpression, bin.SecondQueryExpression, left, right);
                var leftCols = setPreds.Count > 0 ? setPreds.Select(p => p.LeftColumnName).ToList() : CollectOpColumnNamesInOrder(left);
                var leftDistinct = leftCols.Count > 0 ? new LogGroupBy(left, leftCols, HasAggregateExpressions: false) : left;
                binOp = new LogJoin(leftDistinct, right, JoinKind.LeftAntiSemi, setPreds);
            }
            else
            {
                var (leftColMap, rightColMap) = BuildUnionBranchColumnMaps(bin.FirstQueryExpression, bin.SecondQueryExpression);
                var unionAll = new LogUnionAll(left, right, leftColMap, rightColMap);
                if (bin.All)
                {
                    binOp = unionAll;
                }
                else
                {
                    var unionCols = ExtractOutputColumnNames(bin.FirstQueryExpression);
                    binOp = new LogGroupBy(unionAll, unionCols.Count > 0 ? unionCols : ["UnionCol"], HasAggregateExpressions: false);
                }
            }

            return ApplyOrderByAndOffset(binOp, bin.OrderByClause, bin.OffsetClause, topFilter: null);
        }

        if (queryExpr is not QuerySpecification spec)
        {
            return new LogUnmodeled("Only query specifications and UNION ALL are modeled.");
        }

        return BuildQuerySpecification(spec, ctx);
    }

    private static ILogicalOp BuildQuerySpecification(
        QuerySpecification spec,
        ExpansionContext ctx,
        HashSet<BooleanExpression>? excludedWhereConjuncts = null,
        bool ignoreSelectListForRequiredColumns = false)
    {
        if (spec.FromClause is null || spec.FromClause.TableReferences.Count == 0)
        {
            return new LogUnmodeled("Queries without a FROM clause are outside the modeled scope.");
        }

        var tablesByAlias = new AliasTableMap();
        var columnsByAlias = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var outerAliasMap = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var hasWildcard = false;

        var fromOp = BuildFromTree(spec.FromClause.TableReferences, ctx, tablesByAlias, columnsByAlias, outerAliasMap, ref hasWildcard);
        if (fromOp is LogUnmodeled)
        {
            return fromOp;
        }

        var wildcardAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectReferencedColumns(spec, tablesByAlias, columnsByAlias, wildcardAliases, ref hasWildcard, ignoreSelectListForRequiredColumns);
        fromOp = PopulateRequiredColumns(fromOp, tablesByAlias, columnsByAlias, outerAliasMap, hasWildcard, wildcardAliases);

        if (spec.WhereClause?.SearchCondition is { } whereExpr)
        {
            fromOp = ApplyWhereClause(fromOp, whereExpr, tablesByAlias, outerAliasMap, ctx, excludedWhereConjuncts);
            if (fromOp is LogUnmodeled)
            {
                return fromOp;
            }
        }

        fromOp = ApplyGroupByIfPresent(fromOp, spec, tablesByAlias);
        if (fromOp is LogUnmodeled)
        {
            return fromOp;
        }

        if (spec.HavingClause?.SearchCondition is { } havingExpr)
        {
            var havingPushed = new Dictionary<string, List<IFilterPredicate>>(StringComparer.OrdinalIgnoreCase);
            var havingResidual = new List<IFilterPredicate>();
            foreach (var conjunct in FlattenAnd(havingExpr))
            {
                if (ContainsAggregateCall(conjunct))
                {
                    var (aggPred, _) = TranslatePredicate(conjunct, tablesByAlias);
                    havingResidual.Add(aggPred);
                }
                else
                {
                    AddWhereConjunct(conjunct, tablesByAlias, havingPushed, havingResidual);
                }
            }

            if (havingPushed.Count > 0)
            {
                var simplifyHaving = fromOp is not LogGroupBy { HasGroupingSets: true };
                fromOp = PushPredicatesToGets(fromOp, havingPushed, outerAliasMap, simplifyOuterToInner: simplifyHaving, havingResidual);
            }

            if (havingResidual.Count > 0)
            {
                var combinedHaving = havingResidual.Count == 1 ? havingResidual[0] : new AndFilterPredicate(havingResidual);
                fromOp = new LogSelect(fromOp, combinedHaving);
            }
        }

        fromOp = ApplyWindowSortsIfPresent(fromOp, spec, tablesByAlias);

        if (spec.UniqueRowFilter == UniqueRowFilter.Distinct)
        {
            var distinctCols = ExtractOutputColumnNames(spec, tablesByAlias);
            if (distinctCols.Count == 0)
            {
                distinctCols = tablesByAlias.Values
                    .SelectMany(t => t.Columns.Select(c => c.Name))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (distinctCols.Count == 0)
                {
                    distinctCols = ["DistinctRow"];
                }
            }

            var needsDistinct = fromOp is not LogGroupBy existingGb
                || existingGb.GroupByColumns.Count != distinctCols.Count
                || !existingGb.GroupByColumns.All(c => distinctCols.Contains(c, StringComparer.OrdinalIgnoreCase));
            if (needsDistinct)
            {
                fromOp = new LogGroupBy(fromOp, distinctCols, HasAggregateExpressions: false);
            }
        }

        return ApplyOrderByAndTop(fromOp, spec, tablesByAlias);
    }

    private static ILogicalOp ApplyWindowSortsIfPresent(
        ILogicalOp op,
        QuerySpecification spec,
        Dictionary<string, CatalogTable> tablesByAlias)
    {
        var windows = new List<(List<string> PartitionCols, List<SortKey> OrderKeys, List<string> InputCols, bool IsWindowAggregate)>();
        var collector = new WindowOrderCollector(windows, tablesByAlias);
        foreach (var elem in spec.SelectElements)
        {
            elem.Accept(collector);
        }

        if (windows.Count == 0)
        {
            return op;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = op;
        foreach (var (partCols, orderKeys, inputCols, isWindowAgg) in windows)
        {
            var sig = $"{string.Join(",", partCols)}|{string.Join(",", orderKeys.Select(k => $"{k.ColumnName}:{(k.Descending ? "D" : "A")}"))}|{isWindowAgg}";
            if (seen.Add(sig))
            {
                current = new LogSequenceProject(current, partCols, orderKeys, inputCols.Count > 0 ? inputCols : null, isWindowAgg);
            }
        }

        return current;
    }

    private sealed class WindowOrderCollector(
        List<(List<string> PartitionCols, List<SortKey> OrderKeys, List<string> InputCols, bool IsWindowAggregate)> windows,
        Dictionary<string, CatalogTable> tablesByAlias) : TSqlFragmentVisitor
    {
        private List<string>? _currentFunctionInputs;
        private bool _currentIsWindowAggregate;

        public override void ExplicitVisit(ScalarSubquery node)
        {
        }

        public override void ExplicitVisit(FunctionCall node)
        {
            if (node.OverClause is not null)
            {
                var prev = _currentFunctionInputs;
                var prevAgg = _currentIsWindowAggregate;
                _currentFunctionInputs = [];
                _currentIsWindowAggregate = AggregateFunctions.Names.Contains(node.FunctionName.Value);
                foreach (var param in node.Parameters)
                {
                    param.Accept(new GroupingColumnCollector(_currentFunctionInputs));
                }

                node.OverClause.Accept(this);
                _currentFunctionInputs = prev;
                _currentIsWindowAggregate = prevAgg;
                return;
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(OverClause node)
        {
            var partCols = new List<string>();
            var keys = new List<SortKey>();
            var partIdx = 0;
            foreach (var part in node.Partitions)
            {
                if (part is ColumnReferenceExpression { MultiPartIdentifier.Identifiers.Count: > 0 } colRef)
                {
                    var colName = TryResolveColumnRef(colRef, tablesByAlias, out _, out var mapped)
                        ? mapped
                        : colRef.MultiPartIdentifier.Identifiers[^1].Value;
                    partCols.Add(colName);
                    keys.Add(new SortKey(colName, false));
                }
                else
                {
                    keys.Add(new SortKey($"__part_expr_{partIdx}", false));
                }

                partIdx++;
            }

            if (node.OrderByClause is not null)
            {
                keys.AddRange(ExtractOrderByKeys(node.OrderByClause, tablesByAlias));
            }

            windows.Add((partCols, keys, _currentFunctionInputs is { Count: > 0 } ? [.. _currentFunctionInputs] : [], _currentIsWindowAggregate));
            base.ExplicitVisit(node);
        }
    }

    private static List<JoinPredicate> BuildSetOperationJoinPredicates(
        QueryExpression first,
        QueryExpression second,
        ILogicalOp leftOp,
        ILogicalOp rightOp)
    {
        var leftCols = ExtractOutputColumnNames(first);
        if (leftCols.Count == 0)
        {
            leftCols = CollectOpColumnNamesInOrder(leftOp);
        }

        var rightCols = ExtractOutputColumnNames(second);
        if (rightCols.Count == 0)
        {
            rightCols = CollectOpColumnNamesInOrder(rightOp);
        }

        var count = Math.Min(leftCols.Count, rightCols.Count);
        var preds = new List<JoinPredicate>(count);
        for (var i = 0; i < count; i++)
        {
            preds.Add(new JoinPredicate(leftCols[i], rightCols[i], ComparisonOperator.Equal));
        }

        return preds;
    }

    private static List<string> CollectOpColumnNamesInOrder(ILogicalOp op)
    {
        var cols = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var get in CollectGets(op))
        {
            foreach (var col in get.Table.Columns)
            {
                if (seen.Add(col.Name))
                {
                    cols.Add(col.Name);
                }
            }
        }

        return cols;
    }

    private static List<string> ExtractOutputColumnNames(
        QueryExpression queryExpr,
        Dictionary<string, CatalogTable>? tablesByAlias = null)
    {
        if (queryExpr is QueryParenthesisExpression paren)
        {
            return ExtractOutputColumnNames(paren.QueryExpression, tablesByAlias);
        }

        if (queryExpr is BinaryQueryExpression bin)
        {
            return ExtractOutputColumnNames(bin.FirstQueryExpression, tablesByAlias);
        }

        if (queryExpr is not QuerySpecification spec)
        {
            return [];
        }

        var cols = new List<string>();
        foreach (var elem in spec.SelectElements)
        {
            if (elem is SelectScalarExpression scalar)
            {
                if (scalar.Expression is ColumnReferenceExpression { MultiPartIdentifier.Identifiers.Count: > 0 } colRef)
                {
                    var colName = tablesByAlias is not null && TryResolveColumnRef(colRef, tablesByAlias, out _, out var mapped)
                        ? mapped
                        : colRef.MultiPartIdentifier.Identifiers[^1].Value;
                    cols.Add(colName);
                }
                else if (scalar.ColumnName?.Value is { } aliasName)
                {
                    cols.Add(aliasName);
                }
            }
        }

        return cols;
    }

    private static ILogicalOp BuildFromTree(
        IList<TableReference> tableRefs,
        ExpansionContext ctx,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> columnsByAlias,
        Dictionary<string, HashSet<string>> outerAliasMap,
        ref bool hasWildcard)
    {
        ILogicalOp? current = null;
        foreach (var tableRef in tableRefs)
        {
            var next = BuildTableReference(tableRef, ctx, tablesByAlias, columnsByAlias, outerAliasMap, ref hasWildcard);
            if (next is LogUnmodeled)
            {
                return next;
            }

            current = current is null
                ? next
                : new LogJoin(current, next, JoinKind.Inner, []);
        }

        return current ?? new LogUnmodeled("Empty FROM clause.");
    }

    private static ILogicalOp BuildTableReference(
        TableReference tableRef,
        ExpansionContext ctx,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> columnsByAlias,
        Dictionary<string, HashSet<string>> outerAliasMap,
        ref bool hasWildcard)
    {
        return tableRef switch
        {
            NamedTableReference named => BuildNamedTableReference(named, ctx, tablesByAlias, columnsByAlias, outerAliasMap),
            QueryDerivedTable derived => BuildDerivedTableReference(derived, ctx, tablesByAlias, columnsByAlias, outerAliasMap),
            QualifiedJoin qj => BuildQualifiedJoin(qj, ctx, tablesByAlias, columnsByAlias, outerAliasMap, ref hasWildcard),
            UnqualifiedJoin uq => BuildUnqualifiedJoin(uq, ctx, tablesByAlias, columnsByAlias, outerAliasMap, ref hasWildcard),
            VariableTableReference varTbl => BuildVariableTableReference(varTbl, ctx, tablesByAlias, columnsByAlias),
            SchemaObjectFunctionTableReference tvf => BuildFunctionTableReference(tvf, ctx, tablesByAlias, columnsByAlias),
            GlobalFunctionTableReference globalTvf => BuildGlobalFunctionTableReference(globalTvf, tablesByAlias, columnsByAlias),
            OpenJsonTableReference openJson => BuildOpenJsonTableReference(openJson, tablesByAlias, columnsByAlias),
            InlineDerivedTable inline => BuildInlineDerivedTable(inline, tablesByAlias, columnsByAlias),
            JoinParenthesisTableReference paren => BuildTableReference(paren.Join, ctx, tablesByAlias, columnsByAlias, outerAliasMap, ref hasWildcard),
            _ => new LogUnmodeled($"Unsupported table reference '{tableRef.GetType().Name}'."),
        };
    }

    private static ILogicalOp BuildUnqualifiedJoin(
        UnqualifiedJoin uq,
        ExpansionContext ctx,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> columnsByAlias,
        Dictionary<string, HashSet<string>> outerAliasMap,
        ref bool hasWildcard)
    {
        var left = BuildTableReference(uq.FirstTableReference, ctx, tablesByAlias, columnsByAlias, outerAliasMap, ref hasWildcard);
        if (left is LogUnmodeled)
        {
            return left;
        }

        var kind = uq.UnqualifiedJoinType == UnqualifiedJoinType.OuterApply
            ? JoinKind.LeftOuter
            : JoinKind.Inner;

        if (uq.UnqualifiedJoinType is UnqualifiedJoinType.CrossApply or UnqualifiedJoinType.OuterApply
            && uq.SecondTableReference is QueryDerivedTable derived)
        {
            if (derived.QueryExpression is QuerySpecification subSpec
                && subSpec.GroupByClause is null
                && subSpec.HavingClause is null
                && subSpec.UniqueRowFilter != UniqueRowFilter.Distinct
                && !HasAggregates(subSpec)
                && !ContainsWindowFunction(subSpec)
                && subSpec.WhereClause?.SearchCondition is { } subWhere)
            {
                var (innerAliases, innerTables) = CollectFromClauseScope(subSpec.FromClause, ctx.Catalog);
                var correlatedPreds = new List<JoinPredicate>();
                HashSet<BooleanExpression>? excluded = null;
                foreach (var conjunct in FlattenAnd(subWhere))
                {
                    if (conjunct is BooleanComparisonExpression cmp
                        && TryMapComparisonOperator(cmp.ComparisonType, out var op)
                        && TryExtractCrossScopeJoinPredicate(cmp, op, tablesByAlias, innerAliases, innerTables, out var jp))
                    {
                        correlatedPreds.Add(jp);
                        excluded ??= [];
                        excluded.Add(conjunct);
                    }
                }

                if (ContainsUnextractedOuterReference(subSpec, tablesByAlias, innerAliases, innerTables, excluded))
                {
                    return new LogUnmodeled("Correlated APPLY cannot be decorrelated.");
                }

                if (correlatedPreds.Count > 0)
                {
                    var rightCorrelated = BuildQuerySpecification(subSpec, ctx.Deeper(), excluded);
                    if (rightCorrelated is LogUnmodeled)
                    {
                        return rightCorrelated;
                    }

                    if (derived.Alias?.Value is { } derivedAlias)
                    {
                        var projectedCols = ExtractProjectedColumnMap(derived.QueryExpression, derived.Columns, out var computedInputs);
                        rightCorrelated = RegisterOpAlias(rightCorrelated, derivedAlias, tablesByAlias, columnsByAlias, outerAliasMap, projectedCols, computedInputs);
                    }

                    if (kind == JoinKind.Inner)
                    {
                        var nullRejectingLeft = ResolveNullRejectingLeafAliases(
                            left,
                            correlatedPreds.Where(cp => cp.LeftTableAlias is not null).Select(cp => (cp.LeftTableAlias!, (string?)cp.LeftColumnName)),
                            outerAliasMap);
                        if (nullRejectingLeft.Count > 0)
                        {
                            left = SimplifyOuterJoinsForNullRejectingAliases(left, nullRejectingLeft, outerAliasMap);
                        }
                    }

                    var isApply = subSpec.TopRowFilter is not null || subSpec.OffsetClause is not null;
                    return new LogJoin(left, rightCorrelated, kind, correlatedPreds, IsApply: isApply);
                }
            }
            else if (ContainsAnyOuterReference(derived.QueryExpression, tablesByAlias, ctx.Catalog))
            {
                return new LogUnmodeled("Correlated APPLY cannot be decorrelated.");
            }
        }

        var right = BuildTableReference(uq.SecondTableReference, ctx, tablesByAlias, columnsByAlias, outerAliasMap, ref hasWildcard);
        if (right is LogUnmodeled)
        {
            return right;
        }

        var isCorrelatedApply = uq.UnqualifiedJoinType is UnqualifiedJoinType.CrossApply or UnqualifiedJoinType.OuterApply
            && HasCorrelatedTableReferenceArguments(uq.SecondTableReference, tablesByAlias);
        return new LogJoin(left, right, kind, [], IsApply: isCorrelatedApply);
    }

    private static bool HasCorrelatedTableReferenceArguments(
        TableReference tableRef,
        Dictionary<string, CatalogTable> outerTables)
    {
        var refs = new List<ColumnReferenceExpression>();
        var collector = new SimpleColumnRefCollector(refs);
        switch (tableRef)
        {
            case SchemaObjectFunctionTableReference tvf:
                foreach (var param in tvf.Parameters)
                {
                    param.Accept(collector);
                }

                break;
            case OpenJsonTableReference oj:
                oj.Variable?.Accept(collector);
                oj.RowPattern?.Accept(collector);
                break;
            default:
                return false;
        }

        return refs.Any(r => TryResolveColumnRef(r, outerTables, out _, out _));
    }

    private sealed class SimpleColumnRefCollector(List<ColumnReferenceExpression> refs) : TSqlFragmentVisitor
    {
        public override void ExplicitVisit(ColumnReferenceExpression node) => refs.Add(node);
    }

    private static LogGet BuildVariableTableReference(
        VariableTableReference varTbl,
        ExpansionContext ctx,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> columnsByAlias)
    {
        var varName = varTbl.Variable.Name;
        var table = ctx.Catalog.Find(varName)
            ?? new CatalogTable(
                SchemaName: string.Empty,
                Name: varName,
                Kind: CatalogTableKind.TableVariable,
                Columns: [],
                Indexes: [],
                SourcePath: varName,
                SourceLine: varTbl.StartLine,
                RowCount: 1,
                DataPageCount: 1);
        var alias = varTbl.Alias?.Value ?? varName;
        tablesByAlias[alias] = table;
        columnsByAlias.TryAdd(alias, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        return new LogGet(table, alias, []);
    }

    private static LogGet BuildGlobalFunctionTableReference(
        GlobalFunctionTableReference globalTvf,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> columnsByAlias)
    {
        var baseName = globalTvf.Name?.Value ?? "GlobalTvf";
        var alias = globalTvf.Alias?.Value ?? baseName;
        var defaultRows = ResolveBuiltInTvfRowCount(baseName, globalTvf.Parameters);
        var table = new CatalogTable(
            SchemaName: string.Empty,
            Name: baseName,
            Kind: CatalogTableKind.Table,
            Columns: BuildBuiltInTvfColumns(baseName),
            Indexes: [],
            SourcePath: baseName,
            SourceLine: globalTvf.StartLine,
            RowCount: defaultRows,
            DataPageCount: 1);
        tablesByAlias[alias] = table;
        columnsByAlias.TryAdd(alias, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        return new LogGet(table, alias, []);
    }

    private static LogGet BuildOpenJsonTableReference(
        OpenJsonTableReference openJson,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> columnsByAlias)
    {
        var alias = openJson.Alias?.Value ?? "openjson";
        var cols = openJson.SchemaDeclarationItems
            .OfType<SchemaDeclarationItemOpenjson>()
            .Where(i => i.ColumnDefinition?.ColumnIdentifier?.Value is not null)
            .Select(i => new CatalogColumn(i.ColumnDefinition.ColumnIdentifier.Value, new SilentScan.Core.TypeInference.SqlType(SilentScan.Core.TypeInference.SqlTypeCategory.NVarChar), true, false, false, false))
            .ToList();
        if (cols.Count == 0)
        {
            cols = BuildBuiltInTvfColumns("OPENJSON");
        }
        var table = new CatalogTable(
            SchemaName: string.Empty,
            Name: "OPENJSON",
            Kind: CatalogTableKind.Table,
            Columns: cols,
            Indexes: [],
            SourcePath: "OPENJSON",
            SourceLine: openJson.StartLine,
            RowCount: 50L,
            DataPageCount: 1);
        tablesByAlias[alias] = table;
        columnsByAlias.TryAdd(alias, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        return new LogGet(table, alias, []);
    }

    private static bool IsKnownBuiltInTvfName(string name) =>
        string.Equals(name, "STRING_SPLIT", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "OPENJSON", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "GENERATE_SERIES", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "REGEXP_MATCHES", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "REGEXP_SPLIT_TO_TABLE", StringComparison.OrdinalIgnoreCase);

    private static List<CatalogColumn> BuildBuiltInTvfColumns(string name)
    {
        var nvarcharType = new SilentScan.Core.TypeInference.SqlType(SilentScan.Core.TypeInference.SqlTypeCategory.NVarChar);
        var intType = new SilentScan.Core.TypeInference.SqlType(SilentScan.Core.TypeInference.SqlTypeCategory.Int);
        var bigintType = new SilentScan.Core.TypeInference.SqlType(SilentScan.Core.TypeInference.SqlTypeCategory.BigInt);
        var tinyintType = new SilentScan.Core.TypeInference.SqlType(SilentScan.Core.TypeInference.SqlTypeCategory.TinyInt);

        if (string.Equals(name, "STRING_SPLIT", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "REGEXP_SPLIT_TO_TABLE", StringComparison.OrdinalIgnoreCase))
        {
            return
            [
                new CatalogColumn("value", nvarcharType, true, false, false, false),
                new CatalogColumn("ordinal", bigintType, false, false, false, false),
            ];
        }

        if (string.Equals(name, "GENERATE_SERIES", StringComparison.OrdinalIgnoreCase))
        {
            return [new CatalogColumn("value", intType, false, false, false, false)];
        }

        if (string.Equals(name, "OPENJSON", StringComparison.OrdinalIgnoreCase))
        {
            return
            [
                new CatalogColumn("key", nvarcharType, false, false, false, false),
                new CatalogColumn("value", nvarcharType, true, false, false, false),
                new CatalogColumn("type", tinyintType, false, false, false, false),
            ];
        }

        if (string.Equals(name, "REGEXP_MATCHES", StringComparison.OrdinalIgnoreCase))
        {
            return
            [
                new CatalogColumn("match_id", intType, false, false, false, false),
                new CatalogColumn("start_position", intType, false, false, false, false),
                new CatalogColumn("end_position", intType, false, false, false, false),
                new CatalogColumn("match_value", nvarcharType, true, false, false, false),
                new CatalogColumn("substring_matches", nvarcharType, true, false, false, false),
            ];
        }

        return [];
    }

    private static LogGet BuildInlineDerivedTable(
        InlineDerivedTable inline,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> columnsByAlias)
    {
        var alias = inline.Alias?.Value ?? "ValuesTable";
        var cols = inline.Columns
            .Select(c => new CatalogColumn(c.Value, new SilentScan.Core.TypeInference.SqlType(SilentScan.Core.TypeInference.SqlTypeCategory.Int), true, false, false, false))
            .ToList();
        var table = new CatalogTable(
            SchemaName: string.Empty,
            Name: alias,
            Kind: CatalogTableKind.Table,
            Columns: cols,
            Indexes: [],
            SourcePath: alias,
            SourceLine: inline.StartLine,
            RowCount: Math.Max(1, inline.RowValues.Count),
            DataPageCount: 1);
        tablesByAlias[alias] = table;
        columnsByAlias.TryAdd(alias, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        return new LogGet(table, alias, []);
    }

    private static ILogicalOp BuildDerivedTableReference(
        QueryDerivedTable derived,
        ExpansionContext ctx,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> columnsByAlias,
        Dictionary<string, HashSet<string>> outerAliasMap)
    {
        var op = BuildQueryExpression(derived.QueryExpression, ctx.Deeper());
        if (op is not LogUnmodeled && derived.Alias?.Value is { } alias)
        {
            var projectedCols = ExtractProjectedColumnMap(derived.QueryExpression, derived.Columns, out var computedInputs);
            op = RegisterOpAlias(op, alias, tablesByAlias, columnsByAlias, outerAliasMap, projectedCols, computedInputs);
        }

        return op;
    }

    private static Dictionary<string, string?>? ExtractProjectedColumnMap(
        QueryExpression queryExpr,
        IList<Identifier>? explicitColumnNames,
        out Dictionary<string, HashSet<string>>? computedInputs)
    {
        computedInputs = null;
        var spec = UnwrapLeadingQuerySpecification(queryExpr);
        if (spec is null || spec.SelectElements.Count == 0)
        {
            return null;
        }

        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var ordinal = 0;
        foreach (var elem in spec.SelectElements)
        {
            if (elem is SelectScalarExpression scalar)
            {
                string? sourceCol = scalar.Expression is ColumnReferenceExpression { MultiPartIdentifier.Identifiers.Count: > 0 } srcRef
                    ? srcRef.MultiPartIdentifier.Identifiers[^1].Value
                    : null;
                string? outputName = explicitColumnNames is not null && ordinal < explicitColumnNames.Count
                    ? explicitColumnNames[ordinal].Value
                    : scalar.ColumnName?.Value ?? sourceCol;
                if (!string.IsNullOrEmpty(outputName))
                {
                    map[outputName] = sourceCol;
                    if (sourceCol is null)
                    {
                        var exprCols = new List<string>();
                        scalar.Expression.Accept(new GroupingColumnCollector(exprCols));
                        if (exprCols.Count > 0)
                        {
                            computedInputs ??= new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                            computedInputs[outputName] = new HashSet<string>(exprCols, StringComparer.OrdinalIgnoreCase);
                        }
                    }
                }

                ordinal++;
            }
        }

        return map.Count > 0 ? map : null;
    }

    private static Dictionary<string, string?>? ExtractProjectedColumnMap(
        QueryExpression queryExpr,
        IList<Identifier>? explicitColumnNames) =>
        ExtractProjectedColumnMap(queryExpr, explicitColumnNames, out _);

    private static QuerySpecification? UnwrapLeadingQuerySpecification(QueryExpression expr) => expr switch
    {
        QuerySpecification spec => spec,
        BinaryQueryExpression bin => UnwrapLeadingQuerySpecification(bin.FirstQueryExpression),
        QueryParenthesisExpression paren => UnwrapLeadingQuerySpecification(paren.QueryExpression),
        _ => null,
    };

    private static ILogicalOp RegisterOpAlias(
        ILogicalOp op,
        string alias,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> columnsByAlias,
        Dictionary<string, HashSet<string>> outerAliasMap,
        Dictionary<string, string?>? projectedColumns = null,
        Dictionary<string, HashSet<string>>? computedInputs = null)
    {
        var gets = CollectGets(op);
        if (gets.Count == 0)
        {
            return op;
        }

        var reAliased = RealiasGets(op, alias, singleGet: gets.Count == 1);
        var reAliasedGets = CollectGets(reAliased);
        outerAliasMap[alias] = new HashSet<string>(reAliasedGets.Select(g => g.Alias), StringComparer.OrdinalIgnoreCase);

        CatalogTable registeredTable;
        if (reAliasedGets.Count == 1)
        {
            registeredTable = reAliasedGets[0].Table;
        }
        else
        {
            var mergedCols = new List<CatalogColumn>();
            var seenCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in reAliasedGets)
            {
                foreach (var c in g.Table.Columns)
                {
                    if (seenCols.Add(c.Name))
                    {
                        mergedCols.Add(c);
                    }
                }
            }

            registeredTable = reAliasedGets[0].Table with { Columns = mergedCols };
        }

        var isUnionRoot = UnwrapToUnionAll(reAliased) is not null;
        if (isUnionRoot && projectedColumns is { Count: > 0 })
        {
            reAliased = RekeyUnionAllColumns(reAliased, projectedColumns);
        }

        if (projectedColumns is { Count: > 0 })
        {
            var existingNames = new HashSet<string>(registeredTable.Columns.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);
            List<CatalogColumn>? extraCols = null;
            foreach (var (projectedName, underlyingName) in projectedColumns)
            {
                if (tablesByAlias is AliasTableMap aliasMap && !isUnionRoot)
                {
                    if (underlyingName is not null)
                    {
                        aliasMap.RegisterColumnAlias(alias, projectedName, underlyingName);
                    }
                    else
                    {
                        HashSet<string>? inputs = null;
                        computedInputs?.TryGetValue(projectedName, out inputs);
                        aliasMap.RegisterComputedColumn(alias, projectedName, inputs);
                    }
                }

                if (existingNames.Add(projectedName))
                {
                    var baseCol = underlyingName is not null ? registeredTable.FindColumn(underlyingName) : null;
                    extraCols ??= [.. registeredTable.Columns];
                    extraCols.Add(baseCol is not null
                        ? baseCol with { Name = projectedName }
                        : new CatalogColumn(projectedName, new SilentScan.Core.TypeInference.SqlType(SilentScan.Core.TypeInference.SqlTypeCategory.Int), true, false, false, false));
                }
            }

            if (extraCols is not null)
            {
                registeredTable = registeredTable with { Columns = extraCols };
            }
        }

        tablesByAlias[alias] = registeredTable;
        columnsByAlias.TryAdd(alias, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        return reAliased;
    }

    private static ILogicalOp RekeyUnionAllColumns(ILogicalOp op, Dictionary<string, string?> projectedColumns) => op switch
    {
        LogUnionAll u when u.LeftColumnMap is not null && u.RightColumnMap is not null => RekeyUnionAll(u, projectedColumns),
        LogSelect s => s with { Child = RekeyUnionAllColumns(s.Child, projectedColumns) },
        LogGroupBy gb => gb with { Child = RekeyUnionAllColumns(gb.Child, projectedColumns) },
        LogSort sort => sort with { Child = RekeyUnionAllColumns(sort.Child, projectedColumns) },
        LogTop top => top with { Child = RekeyUnionAllColumns(top.Child, projectedColumns) },
        _ => op,
    };

    private static LogUnionAll RekeyUnionAll(LogUnionAll u, Dictionary<string, string?> projectedColumns)
    {
        var projectedNames = projectedColumns.Keys.ToList();
        var oldLeftEntries = u.LeftColumnMap!.Values.ToList();
        var oldRightEntries = u.RightColumnMap!.Values.ToList();
        if (projectedNames.Count != oldLeftEntries.Count || projectedNames.Count != oldRightEntries.Count)
        {
            return u;
        }

        var newLeft = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var newRight = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < projectedNames.Count; i++)
        {
            newLeft[projectedNames[i]] = oldLeftEntries[i];
            newRight[projectedNames[i]] = oldRightEntries[i];
        }

        return u with { LeftColumnMap = newLeft, RightColumnMap = newRight };
    }

    private static ILogicalOp RealiasGets(ILogicalOp op, string outerAlias, bool singleGet) => op switch
    {
        LogGet get => get with { Alias = singleGet ? outerAlias : $"{outerAlias}.{get.Alias}" },
        LogSelect sel => sel with { Child = RealiasGets(sel.Child, outerAlias, singleGet) },
        LogJoin join => join with
        {
            Left = RealiasGets(join.Left, outerAlias, singleGet),
            Right = RealiasGets(join.Right, outerAlias, singleGet),
            Predicates = join.Predicates.Count == 0
                ? join.Predicates
                : join.Predicates.Select(p => p with
                {
                    LeftTableAlias = p.LeftTableAlias is null ? null : (singleGet ? outerAlias : $"{outerAlias}.{p.LeftTableAlias}"),
                    RightTableAlias = p.RightTableAlias is null ? null : (singleGet ? outerAlias : $"{outerAlias}.{p.RightTableAlias}"),
                }).ToList(),
        },
        LogGroupBy gb => gb with { Child = RealiasGets(gb.Child, outerAlias, singleGet) },
        LogSort sort => sort with { Child = RealiasGets(sort.Child, outerAlias, singleGet) },
        LogSequenceProject seqProj => seqProj with { Child = RealiasGets(seqProj.Child, outerAlias, singleGet) },
        LogTop top => top with { Child = RealiasGets(top.Child, outerAlias, singleGet) },
        LogUnionAll u => u with
        {
            Left = RealiasGets(u.Left, outerAlias, singleGet),
            Right = RealiasGets(u.Right, outerAlias, singleGet),
        },
        _ => op,
    };

    private static List<LogGet> CollectGets(ILogicalOp op)
    {
        var list = new List<LogGet>();
        void Walk(ILogicalOp current)
        {
            switch (current)
            {
                case LogGet get:
                    list.Add(get);
                    break;
                case LogSelect sel:
                    Walk(sel.Child);
                    break;
                case LogGroupBy grp:
                    Walk(grp.Child);
                    break;
                case LogSort sort:
                    Walk(sort.Child);
                    break;
                case LogSequenceProject seqProj:
                    Walk(seqProj.Child);
                    break;
                case LogTop top:
                    Walk(top.Child);
                    break;
                case LogJoin join:
                    Walk(join.Left);
                    Walk(join.Right);
                    break;
                case LogUnionAll union:
                    Walk(union.Left);
                    Walk(union.Right);
                    break;
            }
        }

        Walk(op);
        return list;
    }

    private static LogGet BuildFunctionTableReference(
        SchemaObjectFunctionTableReference tvf,
        ExpansionContext ctx,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> columnsByAlias)
    {
        var qualifiedName = SchemaObjectNameHelper.Qualify(tvf.SchemaObject);
        var baseName = tvf.SchemaObject.BaseIdentifier.Value;
        var alias = tvf.Alias?.Value ?? baseName;

        TableValuedFunctionKind? tvfKind = null;
        double defaultRows = 100.0;
        if (IsKnownBuiltInTvfName(baseName))
        {
            defaultRows = ResolveBuiltInTvfRowCount(baseName, tvf.Parameters);
        }
        else if (ctx.Catalog.TryGetTableValuedFunctionKind(qualifiedName, out var catalogTvfKind))
        {
            tvfKind = catalogTvfKind;
        }

        var catalogTvfTable = ctx.Catalog.Find(qualifiedName);
        var tvfColumns = catalogTvfTable is { Columns.Count: > 0 }
            ? catalogTvfTable.Columns
            : BuildBuiltInTvfColumns(baseName);

        var table = new CatalogTable(
            SchemaName: tvf.SchemaObject.SchemaIdentifier?.Value ?? "dbo",
            Name: baseName,
            Kind: CatalogTableKind.Table,
            Columns: tvfColumns,
            Indexes: [],
            SourcePath: qualifiedName,
            SourceLine: tvf.StartLine,
            RowCount: catalogTvfTable?.RowCount ?? (long)defaultRows,
            DataPageCount: catalogTvfTable?.DataPageCount ?? 1);
        tablesByAlias[alias] = table;
        columnsByAlias.TryAdd(alias, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        return new LogGet(table, alias, [], tvfKind);
    }

    private static ILogicalOp BuildNamedTableReference(
        NamedTableReference named,
        ExpansionContext ctx,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> columnsByAlias,
        Dictionary<string, HashSet<string>> outerAliasMap)
    {
        var rawName = named.SchemaObject.BaseIdentifier.Value;
        if (rawName.StartsWith('#')
            || (named.SchemaObject.SchemaIdentifier is null
                && (string.Equals(rawName, "inserted", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(rawName, "deleted", StringComparison.OrdinalIgnoreCase))))
        {
            var defaultRows = rawName.StartsWith('#') ? 100L : 1L;
            var tempTable = ctx.Catalog.Find(rawName)
                ?? new CatalogTable(
                    SchemaName: string.Empty,
                    Name: rawName,
                    Kind: CatalogTableKind.TemporaryTable,
                    Columns: [],
                    Indexes: [],
                    SourcePath: rawName,
                    SourceLine: named.StartLine,
                    RowCount: defaultRows,
                    DataPageCount: 1);
            var tempAlias = named.Alias?.Value ?? rawName;
            tablesByAlias[tempAlias] = tempTable;
            columnsByAlias.TryAdd(tempAlias, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            return new LogGet(tempTable, tempAlias, []);
        }

        if (named.SchemaObject.SchemaIdentifier is null && ctx.CtesByName.TryGetValue(rawName, out var cteDef))
        {
            if (ctx.ActiveNames.Contains(rawName))
            {
                return new LogUnmodeled($"Recursive CTE '{rawName}' is outside the modeled scope.");
            }

            var cteOp = BuildQueryExpression(cteDef.QueryExpression, ctx.Enter(rawName));
            if (cteOp is not LogUnmodeled)
            {
                var projectedCols = ExtractProjectedColumnMap(cteDef.QueryExpression, cteDef.Columns, out var computedInputs);
                cteOp = RegisterOpAlias(cteOp, named.Alias?.Value ?? rawName, tablesByAlias, columnsByAlias, outerAliasMap, projectedCols, computedInputs);
            }

            return cteOp;
        }

        var qualifiedName = SchemaObjectNameHelper.Qualify(named.SchemaObject);
        var resolvedName = ctx.Catalog.ResolveSynonymName(qualifiedName);
        var table = ctx.Catalog.Find(resolvedName) ?? ctx.Catalog.Find(qualifiedName);
        if (table is not null)
        {
            var alias = named.Alias?.Value ?? table.Name;
            tablesByAlias[alias] = table;
            columnsByAlias.TryAdd(alias, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            return new LogGet(table, alias, [], TableHints: ExtractTableHints(named.TableHints));
        }

        if (ctx.Catalog.TryGetViewDefinitionText(resolvedName, out var viewSql)
            || ctx.Catalog.TryGetViewDefinitionText(qualifiedName, out viewSql))
        {
            var (viewOp, projectedCols, computedInputs) = ExpandView(resolvedName, viewSql, ctx);
            if (viewOp is not LogUnmodeled)
            {
                viewOp = RegisterOpAlias(viewOp, named.Alias?.Value ?? rawName, tablesByAlias, columnsByAlias, outerAliasMap, projectedCols, computedInputs);
            }

            return viewOp;
        }

        return new LogUnmodeled($"Unresolved table '{qualifiedName}'.");
    }

    private static LogGetTableHints? ExtractTableHints(IList<TableHint>? hints)
    {
        if (hints is null || hints.Count == 0)
        {
            return null;
        }

        List<string>? forcedIndexes = null;
        var forceSeek = false;
        var forceScan = false;
        foreach (var hint in hints)
        {
            if (hint is IndexTableHint idxHint)
            {
                forcedIndexes ??= [];
                foreach (var val in idxHint.IndexValues)
                {
                    if (val.Identifier?.Value is { } idxName)
                    {
                        forcedIndexes.Add(idxName);
                    }
                    else if (!string.IsNullOrEmpty(val.Value))
                    {
                        forcedIndexes.Add(val.Value);
                    }
                }
            }
            else if (hint.HintKind == TableHintKind.ForceSeek)
            {
                forceSeek = true;
            }
            else if (hint.HintKind == TableHintKind.ForceScan)
            {
                forceScan = true;
            }
        }

        return forcedIndexes is not null || forceSeek || forceScan
            ? new LogGetTableHints(forcedIndexes, forceSeek, forceScan)
            : null;
    }

    private static (ILogicalOp Op, Dictionary<string, string?>? ProjectedColumns, Dictionary<string, HashSet<string>>? ComputedInputs) ExpandView(string qualifiedName, string viewSql, ExpansionContext ctx)
    {
        if (ctx.ActiveNames.Contains(qualifiedName) || ctx.Depth >= MaxExpansionDepth)
        {
            return (new LogUnmodeled($"Cyclic or deep view '{qualifiedName}' is outside the modeled scope."), null, null);
        }

        var usesQuoted = !ctx.Catalog.TryGetModuleUsesQuotedIdentifier(qualifiedName, out var q) || q;
        var parsed = SqlScriptParser.ParseText(qualifiedName, viewSql, usesQuoted, ctx.Catalog.CompatibilityLevel, allowEngineDialectFallback: true);
        if (!parsed.HasErrors
            && parsed.Fragment is TSqlScript { Batches: [{ Statements: [ViewStatementBody viewStmt] }] })
        {
            var viewCtes = new Dictionary<string, CommonTableExpression>(StringComparer.OrdinalIgnoreCase);
            if (viewStmt.SelectStatement.WithCtesAndXmlNamespaces is { } viewWith)
            {
                foreach (var cte in viewWith.CommonTableExpressions)
                {
                    if (cte.ExpressionName?.Value is { } cteName)
                    {
                        viewCtes[cteName] = cte;
                    }
                }
            }

            var viewCtx = ctx.Enter(qualifiedName) with { CtesByName = viewCtes };

            var projectedCols = ExtractProjectedColumnMap(viewStmt.SelectStatement.QueryExpression, viewStmt.Columns, out var computedInputs);
            return (BuildQueryExpression(viewStmt.SelectStatement.QueryExpression, viewCtx), projectedCols, computedInputs);
        }

        return (new LogUnmodeled($"View '{qualifiedName}' could not be expanded."), null, null);
    }

    private static ILogicalOp BuildQualifiedJoin(
        QualifiedJoin qj,
        ExpansionContext ctx,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> columnsByAlias,
        Dictionary<string, HashSet<string>> outerAliasMap,
        ref bool hasWildcard)
    {
        var left = BuildTableReference(qj.FirstTableReference, ctx, tablesByAlias, columnsByAlias, outerAliasMap, ref hasWildcard);
        if (left is LogUnmodeled)
        {
            return left;
        }

        var right = BuildTableReference(qj.SecondTableReference, ctx, tablesByAlias, columnsByAlias, outerAliasMap, ref hasWildcard);
        if (right is LogUnmodeled)
        {
            return right;
        }

        var joinKind = qj.QualifiedJoinType switch
        {
            QualifiedJoinType.Inner => JoinKind.Inner,
            QualifiedJoinType.LeftOuter => JoinKind.LeftOuter,
            QualifiedJoinType.RightOuter => JoinKind.RightOuter,
            QualifiedJoinType.FullOuter => JoinKind.FullOuter,
            _ => (JoinKind?)null,
        };

        if (joinKind is null)
        {
            return new LogUnmodeled("Unsupported join type.");
        }

        var leftAliases = CollectOpAliases(left, outerAliasMap);
        var rightAliases = CollectOpAliases(right, outerAliasMap);
        var (joinPreds, onFiltersByAlias, residualOnPreds) = ExtractJoinPredicatesAndFilters(qj.SearchCondition, tablesByAlias, leftAliases, rightAliases);
        var joinResiduals = new List<IFilterPredicate>();
        if (onFiltersByAlias.Count > 0)
        {
            if (joinKind == JoinKind.Inner)
            {
                var leftResidual = new List<IFilterPredicate>();
                var rightResidual = new List<IFilterPredicate>();
                left = PushPredicatesToGets(left, FilterByAliases(onFiltersByAlias, leftAliases), outerAliasMap, simplifyOuterToInner: true, residual: leftResidual);
                right = PushPredicatesToGets(right, FilterByAliases(onFiltersByAlias, rightAliases), outerAliasMap, simplifyOuterToInner: true, residual: rightResidual);
                residualOnPreds.AddRange(leftResidual);
                residualOnPreds.AddRange(rightResidual);
            }
            else if (joinKind == JoinKind.RightOuter)
            {
                var leftResidual = new List<IFilterPredicate>();
                left = PushPredicatesToGets(left, FilterByAliases(onFiltersByAlias, leftAliases), outerAliasMap, simplifyOuterToInner: true, residual: leftResidual);
                if (leftResidual.Count > 0)
                {
                    left = CombineSelect(left, leftResidual.Count == 1 ? leftResidual[0] : new AndFilterPredicate(leftResidual));
                }

                foreach (var preds in FilterByAliases(onFiltersByAlias, rightAliases).Values)
                {
                    joinResiduals.AddRange(preds);
                }
            }
            else if (joinKind == JoinKind.LeftOuter)
            {
                var rightResidual = new List<IFilterPredicate>();
                right = PushPredicatesToGets(right, FilterByAliases(onFiltersByAlias, rightAliases), outerAliasMap, simplifyOuterToInner: true, residual: rightResidual);
                if (rightResidual.Count > 0)
                {
                    right = CombineSelect(right, rightResidual.Count == 1 ? rightResidual[0] : new AndFilterPredicate(rightResidual));
                }

                foreach (var preds in FilterByAliases(onFiltersByAlias, leftAliases).Values)
                {
                    joinResiduals.AddRange(preds);
                }
            }
            else if (joinKind == JoinKind.FullOuter)
            {
                foreach (var preds in onFiltersByAlias.Values)
                {
                    joinResiduals.AddRange(preds);
                }
            }
        }

        if (joinKind != JoinKind.Inner && residualOnPreds.Count > 0)
        {
            joinResiduals.AddRange(residualOnPreds);
        }

        if (joinPreds.Count > 0)
        {
            if (joinKind is JoinKind.Inner or JoinKind.RightOuter)
            {
                var leftNullRejecting = ResolveNullRejectingLeafAliases(
                    left,
                    joinPreds.Where(jp => jp.LeftTableAlias is not null).Select(jp => (jp.LeftTableAlias!, (string?)jp.LeftColumnName)),
                    outerAliasMap);
                if (leftNullRejecting.Count > 0)
                {
                    left = SimplifyOuterJoinsForNullRejectingAliases(left, leftNullRejecting, outerAliasMap);
                }
            }

            if (joinKind is JoinKind.Inner or JoinKind.LeftOuter)
            {
                var rightNullRejecting = ResolveNullRejectingLeafAliases(
                    right,
                    joinPreds.Where(jp => jp.RightTableAlias is not null).Select(jp => (jp.RightTableAlias!, (string?)jp.RightColumnName)),
                    outerAliasMap);
                if (rightNullRejecting.Count > 0)
                {
                    right = SimplifyOuterJoinsForNullRejectingAliases(right, rightNullRejecting, outerAliasMap);
                }
            }
        }

        ILogicalOp joinOp = new LogJoin(
            left,
            right,
            joinKind.Value,
            joinPreds,
            joinResiduals.Count > 0 ? joinResiduals : null);
        if (joinKind == JoinKind.Inner && residualOnPreds.Count > 0)
        {
            var combinedResidual = residualOnPreds.Count == 1 ? residualOnPreds[0] : new AndFilterPredicate(residualOnPreds);
            joinOp = new LogSelect(joinOp, combinedResidual);
        }

        return joinOp;
    }

    private static Dictionary<string, List<IFilterPredicate>> FilterByAliases(
        Dictionary<string, List<IFilterPredicate>> source,
        HashSet<string> allowedAliases)
    {
        var result = new Dictionary<string, List<IFilterPredicate>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (alias, preds) in source)
        {
            if (allowedAliases.Contains(alias))
            {
                result[alias] = preds;
            }
        }

        return result;
    }

    private static HashSet<string> CollectOpAliases(ILogicalOp op, Dictionary<string, HashSet<string>>? outerAliasMap = null)
    {
        var leafAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Walk(ILogicalOp current)
        {
            switch (current)
            {
                case LogGet get:
                    leafAliases.Add(get.Alias);
                    set.Add(get.Alias);
                    break;
                case LogSelect sel:
                    Walk(sel.Child);
                    break;
                case LogJoin j:
                    Walk(j.Left);
                    Walk(j.Right);
                    break;
                case LogGroupBy gb:
                    Walk(gb.Child);
                    break;
                case LogSort sort:
                    Walk(sort.Child);
                    break;
                case LogSequenceProject seqProj:
                    Walk(seqProj.Child);
                    break;
                case LogTop top:
                    Walk(top.Child);
                    break;
                case LogUnionAll u:
                    Walk(u.Left);
                    Walk(u.Right);
                    break;
            }
        }

        Walk(op);
        if (outerAliasMap is { Count: > 0 })
        {
            foreach (var (outerAlias, innerSet) in outerAliasMap)
            {
                if (innerSet.Overlaps(leafAliases))
                {
                    set.Add(outerAlias);
                }
            }
        }

        return set;
    }

    private static HashSet<string> CollectLeafAliases(ILogicalOp op)
    {
        var leafAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in CollectGets(op))
        {
            leafAliases.Add(g.Alias);
        }

        return leafAliases;
    }

    private static (List<JoinPredicate> JoinPredicates, Dictionary<string, List<IFilterPredicate>> SingleTableFilters, List<IFilterPredicate> ResidualPredicates) ExtractJoinPredicatesAndFilters(
        BooleanExpression? expr,
        Dictionary<string, CatalogTable> tablesByAlias,
        HashSet<string> leftAliases,
        HashSet<string> rightAliases)
    {
        var predicates = new List<JoinPredicate>();
        var singleFilters = new Dictionary<string, List<IFilterPredicate>>(StringComparer.OrdinalIgnoreCase);
        var residuals = new List<IFilterPredicate>();
        if (expr is null)
        {
            return (predicates, singleFilters, residuals);
        }

        foreach (var conjunct in FlattenAnd(expr))
        {
            if (TryExtractOrientedJoinPredicate(conjunct, tablesByAlias, leftAliases, rightAliases, out var joinPred))
            {
                predicates.Add(joinPred);
                continue;
            }

            var (pred, aliases) = TranslatePredicate(conjunct, tablesByAlias);
            if (aliases.Count == 1)
            {
                var alias = aliases.First();
                if (!singleFilters.TryGetValue(alias, out var list))
                {
                    list = [];
                    singleFilters[alias] = list;
                }

                list.Add(pred);
            }
            else
            {
                residuals.Add(pred);
            }
        }

        return (predicates, singleFilters, residuals);
    }

    private static bool TryExtractOrientedJoinPredicate(
        BooleanExpression conjunct,
        Dictionary<string, CatalogTable> tablesByAlias,
        HashSet<string> leftAliases,
        HashSet<string> rightAliases,
        out JoinPredicate predicate)
    {
        if (conjunct is BooleanComparisonExpression cmp
            && TryMapComparisonOperator(cmp.ComparisonType, out var op)
            && TryResolveColumnRef(cmp.FirstExpression, tablesByAlias, out var firstAlias, out var firstCol)
            && TryResolveColumnRef(cmp.SecondExpression, tablesByAlias, out var secondAlias, out var secondCol)
            && !string.Equals(firstAlias, secondAlias, StringComparison.OrdinalIgnoreCase))
        {
            if (rightAliases.Contains(firstAlias) && leftAliases.Contains(secondAlias))
            {
                predicate = new JoinPredicate(secondCol, firstCol, FlipOperator(op), secondAlias, firstAlias);
                return true;
            }

            if (leftAliases.Contains(firstAlias) && rightAliases.Contains(secondAlias))
            {
                predicate = new JoinPredicate(firstCol, secondCol, op, firstAlias, secondAlias);
                return true;
            }
        }

        predicate = null!;
        return false;
    }

    private static LogUnionAll? UnwrapToUnionAll(ILogicalOp op) => op switch
    {
        LogUnionAll u => u,
        LogSort s => UnwrapToUnionAll(s.Child),
        LogTop t => UnwrapToUnionAll(t.Child),
        _ => null,
    };

    private static void CollectReferencedColumns(
        QuerySpecification spec,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> columnsByAlias,
        HashSet<string> wildcardAliases,
        ref bool hasWildcard,
        bool ignoreSelectList = false)
    {
        if (!ignoreSelectList)
        {
            foreach (var star in spec.SelectElements.OfType<SelectStarExpression>())
            {
                if (star.Qualifier?.Identifiers is { Count: > 0 } ids)
                {
                    wildcardAliases.Add(ids[^1].Value);
                }
                else
                {
                    hasWildcard = true;
                }
            }
        }

        var collector = new ColumnCollector(tablesByAlias, columnsByAlias);
        if (ignoreSelectList)
        {
            spec.FromClause?.Accept(collector);
            spec.WhereClause?.Accept(collector);
            spec.GroupByClause?.Accept(collector);
            spec.HavingClause?.Accept(collector);
        }
        else
        {
            spec.Accept(collector);
        }
    }

    private static ILogicalOp PopulateRequiredColumns(
        ILogicalOp op,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> columnsByAlias,
        Dictionary<string, HashSet<string>> outerAliasMap,
        bool hasWildcard,
        HashSet<string>? wildcardAliases = null)
    {
        var innerOpCols = CollectInnerOperatorColumns(op);
        return PopulateRequiredColumnsCore(op, tablesByAlias, columnsByAlias, outerAliasMap, innerOpCols, hasWildcard, wildcardAliases);
    }

    private static ILogicalOp PopulateRequiredColumnsCore(
        ILogicalOp op,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> columnsByAlias,
        Dictionary<string, HashSet<string>> outerAliasMap,
        HashSet<string> innerOpCols,
        bool hasWildcard,
        HashSet<string>? wildcardAliases)
    {
        return op switch
        {
            LogGet get => get with
            {
                RequiredColumns = ResolveGetRequiredColumns(get, tablesByAlias, columnsByAlias, outerAliasMap, innerOpCols, hasWildcard, wildcardAliases),
            },
            LogSelect sel => sel with
            {
                Child = PopulateRequiredColumnsCore(sel.Child, tablesByAlias, columnsByAlias, outerAliasMap, innerOpCols, hasWildcard, wildcardAliases),
            },
            LogGroupBy grp => grp with
            {
                Child = PopulateRequiredColumnsCore(grp.Child, tablesByAlias, columnsByAlias, outerAliasMap, innerOpCols, hasWildcard, wildcardAliases),
            },
            LogSort sort => sort with
            {
                Child = PopulateRequiredColumnsCore(sort.Child, tablesByAlias, columnsByAlias, outerAliasMap, innerOpCols, hasWildcard, wildcardAliases),
            },
            LogSequenceProject seqProj => seqProj with
            {
                Child = PopulateRequiredColumnsCore(seqProj.Child, tablesByAlias, columnsByAlias, outerAliasMap, innerOpCols, hasWildcard, wildcardAliases),
            },
            LogTop top => top with
            {
                Child = PopulateRequiredColumnsCore(top.Child, tablesByAlias, columnsByAlias, outerAliasMap, innerOpCols, hasWildcard, wildcardAliases),
            },
            LogJoin join => join with
            {
                Left = PopulateRequiredColumnsCore(join.Left, tablesByAlias, columnsByAlias, outerAliasMap, innerOpCols, hasWildcard, wildcardAliases),
                Right = PopulateRequiredColumnsCore(join.Right, tablesByAlias, columnsByAlias, outerAliasMap, innerOpCols, hasWildcard, wildcardAliases),
            },
            LogUnionAll unionAll => unionAll with
            {
                Left = PopulateRequiredColumnsCore(unionAll.Left, tablesByAlias, columnsByAlias, outerAliasMap, innerOpCols, hasWildcard, wildcardAliases),
                Right = PopulateRequiredColumnsCore(unionAll.Right, tablesByAlias, columnsByAlias, outerAliasMap, innerOpCols, hasWildcard, wildcardAliases),
            },
            _ => op,
        };
    }

    private static List<string> ResolveGetRequiredColumns(
        LogGet get,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> columnsByAlias,
        Dictionary<string, HashSet<string>> outerAliasMap,
        HashSet<string> innerOpCols,
        bool hasWildcard,
        HashSet<string>? wildcardAliases)
    {
        var aliasMap = tablesByAlias as AliasTableMap;
        var matchesWildcard = hasWildcard || (wildcardAliases is not null && wildcardAliases.Contains(get.Alias));
        HashSet<string>? outerCols = null;
        if (columnsByAlias.TryGetValue(get.Alias, out var directCols) && directCols.Count > 0)
        {
            outerCols = ExpandAliasColumns(directCols, get.Alias, aliasMap);
        }

        string? matchedOuterAlias = null;
        foreach (var (outerAlias, innerSet) in outerAliasMap)
        {
            if (innerSet.Contains(get.Alias))
            {
                matchedOuterAlias = outerAlias;
                if (wildcardAliases is not null && wildcardAliases.Contains(outerAlias))
                {
                    matchesWildcard = true;
                }

                if (columnsByAlias.TryGetValue(outerAlias, out var parentCols) && parentCols.Count > 0)
                {
                    var expandedParent = ExpandAliasColumns(parentCols, outerAlias, aliasMap);
                    outerCols = outerCols is null
                        ? expandedParent
                        : new HashSet<string>(outerCols.Concat(expandedParent), StringComparer.OrdinalIgnoreCase);
                }
            }
        }

        if (matchesWildcard)
        {
            return get.RequiredColumns.Count == 0
                ? get.Table.Columns.Select(c => c.Name).ToList()
                : [.. get.RequiredColumns];
        }

        if (matchedOuterAlias is not null && outerCols is { Count: > 0 })
        {
            var pruned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in outerCols)
            {
                if (get.Table.FindColumn(c) is not null)
                {
                    pruned.Add(c);
                }
            }

            foreach (var c in innerOpCols)
            {
                if (get.Table.FindColumn(c) is not null)
                {
                    pruned.Add(c);
                }
            }

            if (pruned.Count > 0)
            {
                return [.. pruned];
            }
        }

        return outerCols is { Count: > 0 }
            ? MergeRequiredColumns(get.RequiredColumns, outerCols)
            : [.. get.RequiredColumns];
    }

    private static HashSet<string> ExpandAliasColumns(HashSet<string> cols, string alias, AliasTableMap? aliasMap)
    {
        if (aliasMap is null)
        {
            return cols;
        }

        var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in cols)
        {
            if (aliasMap.TryGetComputedColumnInputs(alias, col, out var inputs))
            {
                foreach (var input in inputs)
                {
                    expanded.Add(aliasMap.TryMapColumn(alias, input, out var mapped) ? mapped : input);
                }
            }
            else
            {
                expanded.Add(aliasMap.TryMapColumn(alias, col, out var mapped) ? mapped : col);
            }
        }

        return expanded;
    }

    private static HashSet<string> CollectInnerOperatorColumns(ILogicalOp op)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Walk(ILogicalOp current)
        {
            switch (current)
            {
                case LogSelect sel:
                    CollectPredicateColumnsInto(sel.Predicate, cols);
                    Walk(sel.Child);
                    break;
                case LogJoin join:
                    foreach (var jp in join.Predicates)
                    {
                        cols.Add(jp.LeftColumnName);
                        cols.Add(jp.RightColumnName);
                    }

                    if (join.ResidualPredicates is not null)
                    {
                        foreach (var rp in join.ResidualPredicates)
                        {
                            CollectPredicateColumnsInto(rp, cols);
                        }
                    }

                    Walk(join.Left);
                    Walk(join.Right);
                    break;
                case LogGroupBy gb:
                    foreach (var c in gb.GroupByColumns)
                    {
                        cols.Add(c);
                    }

                    if (gb.InputColumns is not null)
                    {
                        foreach (var c in gb.InputColumns)
                        {
                            cols.Add(c);
                        }
                    }

                    Walk(gb.Child);
                    break;
                case LogSort sort:
                    foreach (var k in sort.OrderBy)
                    {
                        cols.Add(k.ColumnName);
                    }

                    Walk(sort.Child);
                    break;
                case LogSequenceProject sp:
                    foreach (var c in sp.PartitionByColumns)
                    {
                        cols.Add(c);
                    }

                    foreach (var k in sp.OrderBy)
                    {
                        cols.Add(k.ColumnName);
                    }

                    if (sp.InputColumns is not null)
                    {
                        foreach (var c in sp.InputColumns)
                        {
                            cols.Add(c);
                        }
                    }

                    Walk(sp.Child);
                    break;
                case LogTop top:
                    Walk(top.Child);
                    break;
                case LogUnionAll u:
                    Walk(u.Left);
                    Walk(u.Right);
                    break;
            }
        }

        Walk(op);
        return cols;
    }

    private static ILogicalOp ApplyWhereClause(
        ILogicalOp root,
        BooleanExpression whereExpr,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> outerAliasMap,
        ExpansionContext ctx,
        HashSet<BooleanExpression>? excludedWhereConjuncts = null)
    {
        var conjuncts = FlattenAnd(whereExpr);
        if (excludedWhereConjuncts is { Count: > 0 })
        {
            conjuncts = conjuncts.Where(c => !excludedWhereConjuncts.Contains(c)).ToList();
        }

        if (conjuncts.Count == 0)
        {
            return root;
        }
        var pushedByAlias = new Dictionary<string, List<IFilterPredicate>>(StringComparer.OrdinalIgnoreCase);
        var semiJoins = new List<(ILogicalOp Right, JoinKind Kind, List<JoinPredicate> Preds, bool IsNullAware)>();

        var current = root;
        var remainingResidual = new List<IFilterPredicate>();
        foreach (var conjunct in conjuncts)
        {
            if (TryTranslateSubqueryConjunct(conjunct, tablesByAlias, ctx, out var semiJoin))
            {
                if (semiJoin.Right is LogUnmodeled unmodeled)
                {
                    return unmodeled;
                }

                semiJoins.Add(semiJoin);
                continue;
            }

            if (TryAttachWhereJoinPredicate(current, conjunct, tablesByAlias, outerAliasMap, out var updatedJoin))
            {
                current = updatedJoin;
                continue;
            }

            AddWhereConjunct(conjunct, tablesByAlias, pushedByAlias, remainingResidual);
        }

        current = PushPredicatesToGets(current, pushedByAlias, outerAliasMap, simplifyOuterToInner: true, remainingResidual);
        foreach (var (right, kind, preds, isNullAware) in semiJoins)
        {
            if (right is LogUnmodeled)
            {
                return right;
            }

            if (kind == JoinKind.LeftSemi && preds.Count > 0)
            {
                var semiNullRejecting = ResolveNullRejectingLeafAliases(
                    current,
                    preds.Where(p => p.LeftTableAlias is not null).Select(p => (p.LeftTableAlias!, (string?)p.LeftColumnName)),
                    outerAliasMap);
                if (semiNullRejecting.Count > 0)
                {
                    current = SimplifyOuterJoinsForNullRejectingAliases(current, semiNullRejecting, outerAliasMap);
                }
            }

            current = new LogJoin(current, right, kind, preds, IsNullAware: isNullAware);
        }

        if (remainingResidual.Count > 0)
        {
            var combined = remainingResidual.Count == 1 ? remainingResidual[0] : new AndFilterPredicate(remainingResidual);
            current = CombineSelect(current, combined);
        }

        current = PropagateTransitiveEquivalencePredicates(current);
        return current;
    }

    private static ILogicalOp PropagateTransitiveEquivalencePredicates(ILogicalOp root)
    {
        var edges = new List<(string LeftAlias, string LeftCol, string RightAlias, string RightCol)>();
        var predsByAlias = new Dictionary<string, List<IFilterPredicate>>(StringComparer.OrdinalIgnoreCase);
        CollectEquivalenceInputs(root, edges, predsByAlias);
        if (edges.Count == 0 || predsByAlias.Count == 0)
        {
            return root;
        }

        var parent = new Dictionary<(string Alias, string Col), (string Alias, string Col)>(EqMemberComparer.Instance);
        (string Alias, string Col) Find((string Alias, string Col) x)
        {
            if (!parent.TryGetValue(x, out var p))
            {
                parent[x] = x;
                return x;
            }

            if (!EqMemberComparer.Instance.Equals(p, x))
            {
                parent[x] = Find(p);
            }

            return parent[x];
        }

        void Union((string Alias, string Col) a, (string Alias, string Col) b)
        {
            var ra = Find(a);
            var rb = Find(b);
            if (!EqMemberComparer.Instance.Equals(ra, rb))
            {
                parent[rb] = ra;
            }
        }

        foreach (var (la, lc, ra, rc) in edges)
        {
            Union((la, lc), (ra, rc));
        }

        var classes = new Dictionary<(string Alias, string Col), List<(string Alias, string Col)>>(EqMemberComparer.Instance);
        foreach (var member in parent.Keys.ToList())
        {
            var r = Find(member);
            if (!classes.TryGetValue(r, out var list))
            {
                list = [];
                classes[r] = list;
            }

            list.Add(member);
        }

        var inferredByAlias = new Dictionary<string, List<IFilterPredicate>>(StringComparer.OrdinalIgnoreCase);
        foreach (var members in classes.Values)
        {
            if (members.Count < 2)
            {
                continue;
            }

            var classPreds = new List<IFilterPredicate>();
            foreach (var (alias, col) in members)
            {
                if (!predsByAlias.TryGetValue(alias, out var aliasPreds))
                {
                    continue;
                }

                foreach (var p in aliasPreds)
                {
                    foreach (var conjunct in FilterPredicateSubsumption.FlattenAndConjuncts(p))
                    {
                        if (TryRebindConstantSargablePredicate(conjunct, col, out var template))
                        {
                            classPreds.Add(template);
                        }
                    }
                }
            }

            if (classPreds.Count == 0)
            {
                continue;
            }

            foreach (var (alias, col) in members)
            {
                foreach (var template in classPreds)
                {
                    if (TryRebindConstantSargablePredicate(template, null, out var rebound, col)
                        && !AlreadyHasPredicate(predsByAlias, inferredByAlias, alias, rebound))
                    {
                        AddPredicateToMap(inferredByAlias, alias, rebound);
                    }
                }
            }
        }

        return inferredByAlias.Count == 0 ? root : AttachInferredPredicatesToGets(root, inferredByAlias);
    }

    private static void CollectEquivalenceInputs(
        ILogicalOp op,
        List<(string LeftAlias, string LeftCol, string RightAlias, string RightCol)> edges,
        Dictionary<string, List<IFilterPredicate>> predsByAlias)
    {
        switch (op)
        {
            case LogSelect sel when sel.Child is LogGet get:
                if (!predsByAlias.TryGetValue(get.Alias, out var list))
                {
                    list = [];
                    predsByAlias[get.Alias] = list;
                }

                list.Add(sel.Predicate);
                break;
            case LogSelect sel:
                CollectEquivalenceInputs(sel.Child, edges, predsByAlias);
                break;
            case LogJoin join:
                if (join.Kind == JoinKind.Inner)
                {
                    foreach (var jp in join.Predicates)
                    {
                        if (jp.Operator == ComparisonOperator.Equal
                            && !jp.IsNullSafeEqual
                            && jp.LeftTableAlias is not null
                            && jp.RightTableAlias is not null)
                        {
                            edges.Add((jp.LeftTableAlias, jp.LeftColumnName, jp.RightTableAlias, jp.RightColumnName));
                        }
                    }
                }

                CollectEquivalenceInputs(join.Left, edges, predsByAlias);
                CollectEquivalenceInputs(join.Right, edges, predsByAlias);
                break;
            case LogSort sort:
                CollectEquivalenceInputs(sort.Child, edges, predsByAlias);
                break;
            case LogSequenceProject sp:
                CollectEquivalenceInputs(sp.Child, edges, predsByAlias);
                break;
            case LogTop top:
                CollectEquivalenceInputs(top.Child, edges, predsByAlias);
                break;
            case LogGroupBy gb:
                CollectEquivalenceInputs(gb.Child, edges, predsByAlias);
                break;
        }
    }

    private static bool TryRebindConstantSargablePredicate(
        IFilterPredicate pred,
        string? requiredColumn,
        out IFilterPredicate rebound,
        string? targetColumn = null)
    {
        switch (pred)
        {
            case ColumnComparisonPredicate { IsUnknownVariable: false, ConstantValue: not null } cmp
                when cmp.Operator is ComparisonOperator.Equal or ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual or ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual
                && (requiredColumn is null || string.Equals(cmp.ColumnName, requiredColumn, StringComparison.OrdinalIgnoreCase)):
                rebound = targetColumn is null ? cmp : cmp with { ColumnName = targetColumn };
                return true;
            case ColumnBetweenPredicate { IsUnknownVariable: false } btw
                when requiredColumn is null || string.Equals(btw.ColumnName, requiredColumn, StringComparison.OrdinalIgnoreCase):
                rebound = targetColumn is null ? btw : btw with { ColumnName = targetColumn };
                return true;
            case ColumnInListPredicate { IsNot: false, HasUnknownVariables: false } inList
                when requiredColumn is null || string.Equals(inList.ColumnName, requiredColumn, StringComparison.OrdinalIgnoreCase):
                rebound = targetColumn is null ? inList : inList with { ColumnName = targetColumn };
                return true;
            default:
                rebound = null!;
                return false;
        }
    }

    private static bool AlreadyHasPredicate(
        Dictionary<string, List<IFilterPredicate>> existing,
        Dictionary<string, List<IFilterPredicate>> inferred,
        string alias,
        IFilterPredicate candidate)
    {
        if (existing.TryGetValue(alias, out var exList)
            && exList.Any(p => FilterPredicateSubsumption.FlattenAndConjuncts(p).Any(c => Equals(c, candidate))))
        {
            return true;
        }

        return inferred.TryGetValue(alias, out var infList) && infList.Any(c => Equals(c, candidate));
    }

    private static ILogicalOp AttachInferredPredicatesToGets(
        ILogicalOp op,
        Dictionary<string, List<IFilterPredicate>> inferredByAlias) => op switch
        {
            LogGet get when inferredByAlias.TryGetValue(get.Alias, out var preds) =>
                CombineSelect(get, preds.Count == 1 ? preds[0] : new AndFilterPredicate(preds)),
            LogSelect sel => sel with { Child = AttachInferredPredicatesToGets(sel.Child, inferredByAlias) },
            LogJoin join => join with
            {
                Left = AttachInferredPredicatesToGets(join.Left, inferredByAlias),
                Right = AttachInferredPredicatesToGets(join.Right, inferredByAlias),
            },
            LogSort sort => sort with { Child = AttachInferredPredicatesToGets(sort.Child, inferredByAlias) },
            LogSequenceProject sp => sp with { Child = AttachInferredPredicatesToGets(sp.Child, inferredByAlias) },
            LogTop top => top with { Child = AttachInferredPredicatesToGets(top.Child, inferredByAlias) },
            LogGroupBy gb => gb with { Child = AttachInferredPredicatesToGets(gb.Child, inferredByAlias) },
            _ => op,
        };

    private sealed class EqMemberComparer : IEqualityComparer<(string Alias, string Col)>
    {
        public static readonly EqMemberComparer Instance = new();

        public bool Equals((string Alias, string Col) x, (string Alias, string Col) y) =>
            string.Equals(x.Alias, y.Alias, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Col, y.Col, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Alias, string Col) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Alias),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Col));
    }

    private static void AddWhereConjunct(
        BooleanExpression conjunct,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, List<IFilterPredicate>> pushedByAlias,
        List<IFilterPredicate> remainingResidual)
    {
        var (pred, aliases) = TranslatePredicate(conjunct, tablesByAlias);
        if (aliases.Count != 1)
        {
            remainingResidual.Add(pred);
            return;
        }

        var alias = aliases.First();
        if (!pushedByAlias.TryGetValue(alias, out var list))
        {
            list = [];
            pushedByAlias[alias] = list;
        }

        list.Add(pred);
    }

    private static bool TryAttachWhereJoinPredicate(
        ILogicalOp op,
        BooleanExpression conjunct,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> outerAliasMap,
        out ILogicalOp updated)
    {
        if (op is LogSelect sel)
        {
            if (TryAttachWhereJoinPredicate(sel.Child, conjunct, tablesByAlias, outerAliasMap, out var updatedChild))
            {
                updated = sel with { Child = updatedChild };
                return true;
            }

            updated = op;
            return false;
        }

        if (op is LogJoin join)
        {
            if (join.Kind is JoinKind.Inner or JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.FullOuter)
            {
                var leftAliases = CollectOpAliases(join.Left, outerAliasMap);
                var rightAliases = CollectOpAliases(join.Right, outerAliasMap);
                if (TryExtractOrientedJoinPredicate(conjunct, tablesByAlias, leftAliases, rightAliases, out var joinPred))
                {
                    var leftRefs = joinPred.LeftTableAlias is not null
                        ? ResolveNullRejectingLeafAliases(join.Left, [(joinPred.LeftTableAlias, joinPred.LeftColumnName)], outerAliasMap)
                        : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var rightRefs = joinPred.RightTableAlias is not null
                        ? ResolveNullRejectingLeafAliases(join.Right, [(joinPred.RightTableAlias, joinPred.RightColumnName)], outerAliasMap)
                        : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var simplifiedLeft = SimplifyOuterJoinsForNullRejectingAliases(join.Left, leftRefs, outerAliasMap);
                    var simplifiedRight = SimplifyOuterJoinsForNullRejectingAliases(join.Right, rightRefs, outerAliasMap);
                    updated = join with
                    {
                        Kind = JoinKind.Inner,
                        Left = simplifiedLeft,
                        Right = simplifiedRight,
                        Predicates = [.. join.Predicates, joinPred],
                    };
                    return true;
                }
            }

            if (join.Kind == JoinKind.Inner)
            {
                if (TryAttachWhereJoinPredicate(join.Left, conjunct, tablesByAlias, outerAliasMap, out var updatedLeft))
                {
                    updated = join with { Left = updatedLeft };
                    return true;
                }

                if (TryAttachWhereJoinPredicate(join.Right, conjunct, tablesByAlias, outerAliasMap, out var updatedRight))
                {
                    updated = join with { Right = updatedRight };
                    return true;
                }
            }
            else if (join.Kind == JoinKind.LeftOuter)
            {
                if (TryAttachWhereJoinPredicate(join.Left, conjunct, tablesByAlias, outerAliasMap, out var updatedLeftOuter))
                {
                    updated = join with { Left = updatedLeftOuter };
                    return true;
                }

                if (TryAttachWhereJoinPredicate(join.Right, conjunct, tablesByAlias, outerAliasMap, out var updatedRightInner))
                {
                    updated = join with { Kind = JoinKind.Inner, Right = updatedRightInner };
                    return true;
                }
            }
            else if (join.Kind == JoinKind.RightOuter)
            {
                if (TryAttachWhereJoinPredicate(join.Right, conjunct, tablesByAlias, outerAliasMap, out var updatedRightOuter))
                {
                    updated = join with { Right = updatedRightOuter };
                    return true;
                }

                if (TryAttachWhereJoinPredicate(join.Left, conjunct, tablesByAlias, outerAliasMap, out var updatedLeftInner))
                {
                    updated = join with { Kind = JoinKind.Inner, Left = updatedLeftInner };
                    return true;
                }
            }
            else if (join.Kind == JoinKind.FullOuter)
            {
                if (TryAttachWhereJoinPredicate(join.Left, conjunct, tablesByAlias, outerAliasMap, out var updatedLeftFull))
                {
                    updated = join with { Kind = JoinKind.LeftOuter, Left = updatedLeftFull };
                    return true;
                }

                if (TryAttachWhereJoinPredicate(join.Right, conjunct, tablesByAlias, outerAliasMap, out var updatedRightFull))
                {
                    updated = join with { Kind = JoinKind.RightOuter, Right = updatedRightFull };
                    return true;
                }
            }
        }

        updated = op;
        return false;
    }

    private static HashSet<string> ResolveNullRejectingLeafAliases(
        ILogicalOp op,
        IEnumerable<(string Alias, string? ColumnName)> aliasColumnPairs,
        Dictionary<string, HashSet<string>> outerAliasMap)
    {
        var leafGets = CollectGets(op);
        var resolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (alias, colName) in aliasColumnPairs)
        {
            if (outerAliasMap.TryGetValue(alias, out var innerAliases))
            {
                if (!string.IsNullOrEmpty(colName))
                {
                    var matchedGets = leafGets.Where(g => innerAliases.Contains(g.Alias) && g.Table.FindColumn(colName) is not null).ToList();
                    if (matchedGets.Count == 1)
                    {
                        resolved.Add(matchedGets[0].Alias);
                    }
                }
            }
            else
            {
                resolved.Add(alias);
            }
        }

        return resolved;
    }

    private static ILogicalOp SimplifyOuterJoinsForNullRejectingAliases(
        ILogicalOp op,
        HashSet<string> nullRejectingAliases,
        Dictionary<string, HashSet<string>> outerAliasMap)
    {
        if (nullRejectingAliases.Count == 0)
        {
            return op;
        }

        if (op is LogSelect sel)
        {
            return sel with { Child = SimplifyOuterJoinsForNullRejectingAliases(sel.Child, nullRejectingAliases, outerAliasMap) };
        }

        if (op is LogJoin join)
        {
            var kind = join.Kind;
            var leftAliases = CollectLeafAliases(join.Left);
            var rightAliases = CollectLeafAliases(join.Right);
            var hitsRight = rightAliases.Overlaps(nullRejectingAliases);
            var hitsLeft = leftAliases.Overlaps(nullRejectingAliases);
            if (kind == JoinKind.LeftOuter && hitsRight)
            {
                kind = JoinKind.Inner;
            }
            else if (kind == JoinKind.RightOuter && hitsLeft)
            {
                kind = JoinKind.Inner;
            }
            else if (kind == JoinKind.FullOuter)
            {
                if (hitsLeft && hitsRight)
                {
                    kind = JoinKind.Inner;
                }
                else if (hitsRight)
                {
                    kind = JoinKind.RightOuter;
                }
                else if (hitsLeft)
                {
                    kind = JoinKind.LeftOuter;
                }
            }

            var leftNullRejecting = nullRejectingAliases;
            var rightNullRejecting = nullRejectingAliases;
            if (kind != join.Kind && join.Predicates.Count > 0)
            {
                if (kind is JoinKind.Inner or JoinKind.RightOuter)
                {
                    var extraLeft = ResolveNullRejectingLeafAliases(
                        join.Left,
                        join.Predicates.Where(jp => jp.LeftTableAlias is not null).Select(jp => (jp.LeftTableAlias!, (string?)jp.LeftColumnName)),
                        outerAliasMap);
                    if (extraLeft.Count > 0)
                    {
                        leftNullRejecting = new HashSet<string>(nullRejectingAliases, StringComparer.OrdinalIgnoreCase);
                        leftNullRejecting.UnionWith(extraLeft);
                    }
                }

                if (kind is JoinKind.Inner or JoinKind.LeftOuter)
                {
                    var extraRight = ResolveNullRejectingLeafAliases(
                        join.Right,
                        join.Predicates.Where(jp => jp.RightTableAlias is not null).Select(jp => (jp.RightTableAlias!, (string?)jp.RightColumnName)),
                        outerAliasMap);
                    if (extraRight.Count > 0)
                    {
                        rightNullRejecting = new HashSet<string>(nullRejectingAliases, StringComparer.OrdinalIgnoreCase);
                        rightNullRejecting.UnionWith(extraRight);
                    }
                }
            }

            return join with
            {
                Kind = kind,
                Left = SimplifyOuterJoinsForNullRejectingAliases(join.Left, leftNullRejecting, outerAliasMap),
                Right = SimplifyOuterJoinsForNullRejectingAliases(join.Right, rightNullRejecting, outerAliasMap),
            };
        }

        return op;
    }

    private static bool TryTranslateSubqueryConjunct(
        BooleanExpression expr,
        Dictionary<string, CatalogTable> outerTables,
        ExpansionContext ctx,
        out (ILogicalOp Right, JoinKind Kind, List<JoinPredicate> Preds, bool IsNullAware) result)
    {
        result = default;

        if (expr is BooleanParenthesisExpression paren)
        {
            return TryTranslateSubqueryConjunct(paren.Expression, outerTables, ctx, out result);
        }

        if (expr is BooleanNotExpression notExpr)
        {
            var inner = UnwrapParens(notExpr.Expression);
            if (inner is ExistsPredicate notExists)
            {
                if (TryBuildExistsSemiJoin(notExists, isAnti: true, outerTables, ctx, out var existsResult))
                {
                    result = (existsResult.Right, existsResult.Kind, existsResult.Preds, false);
                    return true;
                }

                return false;
            }

            if (inner is InPredicate { Subquery: not null } notInPred
                && TryResolveColumnRef(notInPred.Expression, outerTables, out var notLeftAlias, out var notLeftCol))
            {
                var rightOp = BuildCorrelatedSubquery(notInPred.Subquery.QueryExpression, outerTables, ctx, out var corrPreds);
                var rightCol = ExtractFirstSelectColumnName(notInPred.Subquery.QueryExpression);
                if (rightCol is null)
                {
                    return false;
                }

                var kind = notInPred.NotDefined ? JoinKind.LeftSemi : JoinKind.LeftAntiSemi;
                var isNullAware = kind == JoinKind.LeftAntiSemi && IsNotInSubqueryNullable(outerTables, notLeftAlias, notLeftCol, rightOp, rightCol);
                var allPreds = new List<JoinPredicate>(corrPreds.Count + 1)
                {
                    new(notLeftCol, rightCol, ComparisonOperator.Equal, notLeftAlias),
                };
                allPreds.AddRange(corrPreds);
                result = (rightOp, kind, allPreds, isNullAware);
                return true;
            }
        }

        if (expr is ExistsPredicate exists)
        {
            if (TryBuildExistsSemiJoin(exists, isAnti: false, outerTables, ctx, out var existsResult))
            {
                result = (existsResult.Right, existsResult.Kind, existsResult.Preds, false);
                return true;
            }

            return false;
        }

        if (expr is InPredicate { Subquery: not null } inPred
            && TryResolveColumnRef(inPred.Expression, outerTables, out var leftAlias, out var leftCol))
        {
            var rightOp = BuildCorrelatedSubquery(inPred.Subquery.QueryExpression, outerTables, ctx, out var corrPreds);
            var rightCol = ExtractFirstSelectColumnName(inPred.Subquery.QueryExpression);
            if (rightCol is null)
            {
                return false;
            }

            var kind = inPred.NotDefined ? JoinKind.LeftAntiSemi : JoinKind.LeftSemi;
            var isNullAware = kind == JoinKind.LeftAntiSemi && IsNotInSubqueryNullable(outerTables, leftAlias, leftCol, rightOp, rightCol);
            var allPreds = new List<JoinPredicate>(corrPreds.Count + 1)
            {
                new(leftCol, rightCol, ComparisonOperator.Equal, leftAlias),
            };
            allPreds.AddRange(corrPreds);
            result = (rightOp, kind, allPreds, isNullAware);
            return true;
        }

        if (expr is BooleanComparisonExpression scalarCmp
            && TryMapComparisonOperator(scalarCmp.ComparisonType, out var cmpOp))
        {
            ScalarSubquery? scalarSubquery = null;
            ScalarExpression? otherSide = null;
            var flipped = false;
            if (UnwrapScalarParens(scalarCmp.SecondExpression) is ScalarSubquery rightSub)
            {
                scalarSubquery = rightSub;
                otherSide = scalarCmp.FirstExpression;
            }
            else if (UnwrapScalarParens(scalarCmp.FirstExpression) is ScalarSubquery leftSub)
            {
                scalarSubquery = leftSub;
                otherSide = scalarCmp.SecondExpression;
                flipped = true;
            }

            if (scalarSubquery is not null && otherSide is not null)
            {
                if (ContainsAnyOuterReference(scalarSubquery.QueryExpression, outerTables, ctx.Catalog))
                {
                    result = (new LogUnmodeled("Correlated scalar subquery in WHERE cannot be decorrelated."), JoinKind.Inner, [], false);
                    return true;
                }

                if (TryResolveColumnRef(otherSide, outerTables, out var colAlias, out var colName))
                {
                    var rightOp = BuildQueryExpression(scalarSubquery.QueryExpression, ctx.Deeper());
                    var rightCol = ExtractFirstSelectColumnName(scalarSubquery.QueryExpression);
                    if (rightOp is LogUnmodeled)
                    {
                        result = (rightOp, JoinKind.Inner, [], false);
                        return true;
                    }

                    if (rightCol is not null)
                    {
                        var effectiveOp = flipped ? FlipOperator(cmpOp) : cmpOp;
                        result = (rightOp, JoinKind.Inner, [new JoinPredicate(colName, rightCol, effectiveOp, colAlias)], false);
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static ScalarExpression UnwrapScalarParens(ScalarExpression expr)
    {
        while (expr is ParenthesisExpression p)
        {
            expr = p.Expression;
        }

        return expr;
    }

    private static bool IsNotInSubqueryNullable(
        Dictionary<string, CatalogTable> outerTables,
        string leftAlias,
        string leftCol,
        ILogicalOp rightOp,
        string rightCol)
    {
        if (outerTables.TryGetValue(leftAlias, out var leftTbl)
            && leftTbl.FindColumn(leftCol) is { IsNullable: true })
        {
            return true;
        }

        if (HasNullRejectingFilterOnColumn(rightOp, rightCol))
        {
            return false;
        }

        if (HasEmptyGroupScalarAggregate(rightOp) || HasOuterJoinNullableColumn(rightOp, rightCol))
        {
            return true;
        }

        foreach (var g in CollectGets(rightOp))
        {
            if (g.Table.FindColumn(rightCol) is { IsNullable: true })
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasEmptyGroupScalarAggregate(ILogicalOp op) => op switch
    {
        LogGroupBy { GroupByColumns.Count: 0, HasAggregateExpressions: true } => true,
        LogSelect s => HasEmptyGroupScalarAggregate(s.Child),
        LogSort s => HasEmptyGroupScalarAggregate(s.Child),
        LogTop t => HasEmptyGroupScalarAggregate(t.Child),
        LogSequenceProject sp => HasEmptyGroupScalarAggregate(sp.Child),
        _ => false,
    };

    private static bool HasOuterJoinNullableColumn(ILogicalOp op, string columnName) => op switch
    {
        LogJoin { Kind: JoinKind.LeftOuter } j => CollectGets(j.Right).Any(g => g.Table.FindColumn(columnName) is not null) || HasOuterJoinNullableColumn(j.Left, columnName) || HasOuterJoinNullableColumn(j.Right, columnName),
        LogJoin { Kind: JoinKind.RightOuter } j => CollectGets(j.Left).Any(g => g.Table.FindColumn(columnName) is not null) || HasOuterJoinNullableColumn(j.Left, columnName) || HasOuterJoinNullableColumn(j.Right, columnName),
        LogJoin { Kind: JoinKind.FullOuter } j => CollectGets(j.Left).Any(g => g.Table.FindColumn(columnName) is not null) || CollectGets(j.Right).Any(g => g.Table.FindColumn(columnName) is not null),
        LogJoin j => HasOuterJoinNullableColumn(j.Left, columnName) || HasOuterJoinNullableColumn(j.Right, columnName),
        LogSelect s => HasOuterJoinNullableColumn(s.Child, columnName),
        LogSort s => HasOuterJoinNullableColumn(s.Child, columnName),
        LogTop t => HasOuterJoinNullableColumn(t.Child, columnName),
        LogGroupBy gb => HasOuterJoinNullableColumn(gb.Child, columnName),
        LogSequenceProject sp => HasOuterJoinNullableColumn(sp.Child, columnName),
        _ => false,
    };

    private static bool HasNullRejectingFilterOnColumn(ILogicalOp op, string columnName) => op switch
    {
        LogSelect sel => PredicateRejectsNullOnColumn(sel.Predicate, columnName) || HasNullRejectingFilterOnColumn(sel.Child, columnName),
        LogSort sort => HasNullRejectingFilterOnColumn(sort.Child, columnName),
        LogSequenceProject seqProj => HasNullRejectingFilterOnColumn(seqProj.Child, columnName),
        LogTop top => HasNullRejectingFilterOnColumn(top.Child, columnName),
        LogGroupBy gb => !gb.HasGroupingSets && HasNullRejectingFilterOnColumn(gb.Child, columnName),
        _ => false,
    };

    private static bool PredicateRejectsNullOnColumn(IFilterPredicate predicate, string columnName) => predicate switch
    {
        ColumnNullPredicate { IsNotNull: true } np => string.Equals(np.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        ColumnComparisonPredicate { IsDistinctFrom: false } cmp => string.Equals(cmp.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        ColumnBetweenPredicate btw => string.Equals(btw.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        ColumnInListPredicate { IsNot: false } inList => string.Equals(inList.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        ColumnLikePredicate like => string.Equals(like.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        AndFilterPredicate andPred => andPred.Children.Any(c => PredicateRejectsNullOnColumn(c, columnName)),
        _ => false,
    };

    private static bool CanDecorrelateSubquerySpec(QuerySpecification subSpec, bool allowRedundantPositiveTop = false) =>
        (subSpec.TopRowFilter is null || (allowRedundantPositiveTop && IsRedundantPositiveTop(subSpec.TopRowFilter)))
        && subSpec.OffsetClause is null
        && subSpec.GroupByClause is null
        && subSpec.HavingClause is null
        && !HasAggregates(subSpec);

    private static bool IsRedundantPositiveTop(TopRowFilter top)
    {
        if (top.WithTies)
        {
            return false;
        }

        var expr = top.Expression;
        while (expr is ParenthesisExpression paren)
        {
            expr = paren.Expression;
        }

        if (expr is IntegerLiteral intLit
            && long.TryParse(intLit.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var val))
        {
            return val >= 1;
        }

        return false;
    }

    private static bool ContainsAnyOuterReference(
        QueryExpression queryExpr,
        Dictionary<string, CatalogTable> outerTables,
        DatabaseCatalog catalog)
    {
        if (outerTables.Count == 0)
        {
            return false;
        }

        if (queryExpr is QuerySpecification spec)
        {
            var (innerAliases, innerTables) = CollectFromClauseScope(spec.FromClause, catalog);
            return ContainsUnextractedOuterReference(spec, outerTables, innerAliases, innerTables, excludedConjuncts: null);
        }

        if (queryExpr is QueryParenthesisExpression paren)
        {
            return ContainsAnyOuterReference(paren.QueryExpression, outerTables, catalog);
        }

        if (queryExpr is BinaryQueryExpression bin)
        {
            return ContainsAnyOuterReference(bin.FirstQueryExpression, outerTables, catalog)
                || ContainsAnyOuterReference(bin.SecondQueryExpression, outerTables, catalog);
        }

        return false;
    }

    private static bool ContainsUnextractedOuterReference(
        QuerySpecification subSpec,
        Dictionary<string, CatalogTable> outerTables,
        HashSet<string> innerAliases,
        Dictionary<string, CatalogTable> innerTables,
        HashSet<BooleanExpression>? excludedConjuncts)
    {
        if (outerTables.Count == 0)
        {
            return false;
        }

        var detector = new OuterReferenceDetector(outerTables, innerAliases, innerTables, excludedConjuncts);
        subSpec.Accept(detector);
        return detector.Found;
    }

    private sealed class OuterReferenceDetector(
        Dictionary<string, CatalogTable> outerTables,
        HashSet<string> innerAliases,
        Dictionary<string, CatalogTable> innerTables,
        HashSet<BooleanExpression>? excludedConjuncts) : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void ExplicitVisit(BooleanComparisonExpression node)
        {
            if (Found || (excludedConjuncts is not null && excludedConjuncts.Contains(node)))
            {
                return;
            }

            node.AcceptChildren(this);
        }

        public override void ExplicitVisit(BooleanParenthesisExpression node)
        {
            if (Found || (excludedConjuncts is not null && excludedConjuncts.Contains(node)))
            {
                return;
            }

            node.AcceptChildren(this);
        }

        public override void ExplicitVisit(ColumnReferenceExpression node)
        {
            if (Found || node.MultiPartIdentifier?.Identifiers is not { Count: > 0 } ids)
            {
                return;
            }

            var qualifier = ids.Count >= 2 ? ids[^2].Value : null;
            var colName = ids[^1].Value;
            if (qualifier is not null)
            {
                if (!innerAliases.Contains(qualifier) && outerTables.ContainsKey(qualifier))
                {
                    Found = true;
                }

                return;
            }

            var inInner = innerTables.Values.Any(t => t.FindColumn(colName) is not null);
            if (!inInner && outerTables.Values.Any(t => t.FindColumn(colName) is not null))
            {
                Found = true;
            }
        }
    }

    private static ILogicalOp BuildCorrelatedSubquery(
        QueryExpression queryExpr,
        Dictionary<string, CatalogTable> outerTables,
        ExpansionContext ctx,
        out List<JoinPredicate> correlatedPreds)
    {
        correlatedPreds = [];
        HashSet<BooleanExpression>? correlatedConjuncts = null;

        if (queryExpr is QuerySpecification subSpec)
        {
            var (innerAliases, innerTables) = CollectFromClauseScope(subSpec.FromClause, ctx.Catalog);
            if (!CanDecorrelateSubquerySpec(subSpec))
            {
                if (ContainsUnextractedOuterReference(subSpec, outerTables, innerAliases, innerTables, excludedConjuncts: null))
                {
                    return new LogUnmodeled("Correlated subquery cannot be decorrelated.");
                }
            }
            else
            {
                if (subSpec.WhereClause?.SearchCondition is { } subWhere)
                {
                    foreach (var conjunct in FlattenAnd(subWhere))
                    {
                        if (conjunct is BooleanComparisonExpression cmp
                            && TryMapComparisonOperator(cmp.ComparisonType, out var op)
                            && TryExtractCrossScopeJoinPredicate(cmp, op, outerTables, innerAliases, innerTables, out var jp))
                        {
                            correlatedPreds.Add(jp);
                            correlatedConjuncts ??= [];
                            correlatedConjuncts.Add(conjunct);
                        }
                    }
                }

                if (ContainsUnextractedOuterReference(subSpec, outerTables, innerAliases, innerTables, correlatedConjuncts))
                {
                    return new LogUnmodeled("Correlated subquery cannot be decorrelated.");
                }
            }
        }
        else if (ContainsAnyOuterReference(queryExpr, outerTables, ctx.Catalog))
        {
            return new LogUnmodeled("Correlated subquery cannot be decorrelated.");
        }

        return correlatedConjuncts is { Count: > 0 } && queryExpr is QuerySpecification specWithWhere
            ? BuildQuerySpecification(specWithWhere, ctx.Deeper(), correlatedConjuncts)
            : BuildQueryExpression(queryExpr, ctx.Deeper());
    }

    private static BooleanExpression UnwrapParens(BooleanExpression expr)
    {
        while (expr is BooleanParenthesisExpression paren)
        {
            expr = paren.Expression;
        }

        return expr;
    }

    private static bool TryBuildExistsSemiJoin(
        ExistsPredicate exists,
        bool isAnti,
        Dictionary<string, CatalogTable> outerTables,
        ExpansionContext ctx,
        out (ILogicalOp Right, JoinKind Kind, List<JoinPredicate> Preds) result)
    {
        var preds = new List<JoinPredicate>();
        HashSet<BooleanExpression>? correlatedConjuncts = null;
        var stripRedundantTop = false;

        if (exists.Subquery.QueryExpression is QuerySpecification subSpec)
        {
            var (innerAliases, innerTables) = CollectFromClauseScope(subSpec.FromClause, ctx.Catalog);
            if (!CanDecorrelateSubquerySpec(subSpec, allowRedundantPositiveTop: true))
            {
                if (ContainsUnextractedOuterReference(subSpec, outerTables, innerAliases, innerTables, excludedConjuncts: null))
                {
                    result = (new LogUnmodeled("Correlated EXISTS subquery cannot be decorrelated."), isAnti ? JoinKind.LeftAntiSemi : JoinKind.LeftSemi, []);
                    return true;
                }
            }
            else
            {
                stripRedundantTop = subSpec.TopRowFilter is not null;
                if (subSpec.WhereClause?.SearchCondition is { } subWhere)
                {
                    foreach (var conjunct in FlattenAnd(subWhere))
                    {
                        if (conjunct is BooleanComparisonExpression cmp
                            && TryMapComparisonOperator(cmp.ComparisonType, out var op)
                            && TryExtractCrossScopeJoinPredicate(cmp, op, outerTables, innerAliases, innerTables, out var jp))
                        {
                            preds.Add(jp);
                            correlatedConjuncts ??= [];
                            correlatedConjuncts.Add(conjunct);
                        }
                    }
                }

                if (ContainsUnextractedOuterReference(subSpec, outerTables, innerAliases, innerTables, correlatedConjuncts))
                {
                    result = (new LogUnmodeled("Correlated EXISTS subquery cannot be decorrelated."), isAnti ? JoinKind.LeftAntiSemi : JoinKind.LeftSemi, []);
                    return true;
                }
            }
        }
        else if (ContainsAnyOuterReference(exists.Subquery.QueryExpression, outerTables, ctx.Catalog))
        {
            result = (new LogUnmodeled("Correlated EXISTS subquery cannot be decorrelated."), isAnti ? JoinKind.LeftAntiSemi : JoinKind.LeftSemi, []);
            return true;
        }

        ILogicalOp rightOp = exists.Subquery.QueryExpression is QuerySpecification existsSpec
            ? BuildQuerySpecification(existsSpec, ctx.Deeper(), correlatedConjuncts, ignoreSelectListForRequiredColumns: true)
            : BuildQueryExpression(exists.Subquery.QueryExpression, ctx.Deeper());

        if (stripRedundantTop)
        {
            while (rightOp is LogTop or LogSort)
            {
                rightOp = rightOp is LogTop t ? t.Child : ((LogSort)rightOp).Child;
            }
        }

        result = (rightOp, isAnti ? JoinKind.LeftAntiSemi : JoinKind.LeftSemi, preds);
        return true;
    }

    private static (HashSet<string> Aliases, Dictionary<string, CatalogTable> Tables) CollectFromClauseScope(
        FromClause? fromClause,
        DatabaseCatalog catalog)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tables = new Dictionary<string, CatalogTable>(StringComparer.OrdinalIgnoreCase);
        if (fromClause is null)
        {
            return (set, tables);
        }

        void Walk(TableReference tr)
        {
            switch (tr)
            {
                case NamedTableReference n:
                    var alias = n.Alias?.Value ?? n.SchemaObject.BaseIdentifier.Value;
                    set.Add(alias);
                    var qualified = SchemaObjectNameHelper.Qualify(n.SchemaObject);
                    var resolvedName = catalog.ResolveSynonymName(qualified);
                    var resolved = catalog.Find(resolvedName) ?? catalog.Find(qualified) ?? catalog.Find(n.SchemaObject.BaseIdentifier.Value);
                    if (resolved is not null)
                    {
                        tables[alias] = resolved;
                    }
                    break;
                case VariableTableReference v:
                    var varAlias = v.Alias?.Value ?? v.Variable.Name;
                    set.Add(varAlias);
                    if (catalog.Find(v.Variable.Name) is { } varTbl)
                    {
                        tables[varAlias] = varTbl;
                    }
                    break;
                case SchemaObjectFunctionTableReference tvf:
                    var tvfAlias = tvf.Alias?.Value ?? tvf.SchemaObject.BaseIdentifier.Value;
                    set.Add(tvfAlias);
                    if (catalog.Find(SchemaObjectNameHelper.Qualify(tvf.SchemaObject)) is { } tvfTbl)
                    {
                        tables[tvfAlias] = tvfTbl;
                    }
                    break;
                case GlobalFunctionTableReference gft:
                    set.Add(gft.Alias?.Value ?? gft.Name.Value);
                    break;
                case OpenJsonTableReference oj:
                    set.Add(oj.Alias?.Value ?? "OPENJSON");
                    break;
                case InlineDerivedTable idt when idt.Alias?.Value is { } idtAlias:
                    set.Add(idtAlias);
                    break;
                case QueryDerivedTable d when d.Alias?.Value is { } da:
                    set.Add(da);
                    break;
                case JoinTableReference j:
                    Walk(j.FirstTableReference);
                    Walk(j.SecondTableReference);
                    break;
                case JoinParenthesisTableReference p:
                    Walk(p.Join);
                    break;
            }
        }

        foreach (var tr in fromClause.TableReferences)
        {
            Walk(tr);
        }

        return (set, tables);
    }

    private static bool TryExtractCrossScopeJoinPredicate(
        BooleanComparisonExpression cmp,
        ComparisonOperator op,
        Dictionary<string, CatalogTable> outerTables,
        HashSet<string> innerAliases,
        Dictionary<string, CatalogTable> innerTables,
        out JoinPredicate predicate)
    {
        predicate = null!;
        if (cmp.FirstExpression is not ColumnReferenceExpression { MultiPartIdentifier.Identifiers.Count: > 0 } first
            || cmp.SecondExpression is not ColumnReferenceExpression { MultiPartIdentifier.Identifiers.Count: > 0 } second)
        {
            return false;
        }

        var firstQualifier = first.MultiPartIdentifier.Identifiers.Count >= 2 ? first.MultiPartIdentifier.Identifiers[^2].Value : null;
        var secondQualifier = second.MultiPartIdentifier.Identifiers.Count >= 2 ? second.MultiPartIdentifier.Identifiers[^2].Value : null;
        var firstName = first.MultiPartIdentifier.Identifiers[^1].Value;
        var secondName = second.MultiPartIdentifier.Identifiers[^1].Value;

        var firstIsInner = firstQualifier is not null
            ? innerAliases.Contains(firstQualifier)
            : innerTables.Values.Any(t => t.FindColumn(firstName) is not null);
        var secondIsInner = secondQualifier is not null
            ? innerAliases.Contains(secondQualifier)
            : innerTables.Values.Any(t => t.FindColumn(secondName) is not null);

        var firstCol = string.Empty;
        var secondCol = string.Empty;
        var firstOuterAlias = string.Empty;
        var secondOuterAlias = string.Empty;
        var firstIsOuter = !firstIsInner && TryResolveColumnRef(first, outerTables, out firstOuterAlias, out firstCol);
        var secondIsOuter = !secondIsInner && TryResolveColumnRef(second, outerTables, out secondOuterAlias, out secondCol);

        if (firstIsOuter && secondIsInner)
        {
            var innerAlias = ResolveInnerAlias(secondQualifier, secondName, innerTables);
            predicate = new JoinPredicate(firstCol, secondName, op, firstOuterAlias, innerAlias);
            return true;
        }

        if (firstIsInner && secondIsOuter)
        {
            var innerAlias = ResolveInnerAlias(firstQualifier, firstName, innerTables);
            predicate = new JoinPredicate(secondCol, firstName, FlipOperator(op), secondOuterAlias, innerAlias);
            return true;
        }

        return false;
    }

    private static string? ResolveInnerAlias(
        string? qualifier,
        string columnName,
        Dictionary<string, CatalogTable> innerTables)
    {
        if (qualifier is not null)
        {
            return qualifier;
        }

        foreach (var (alias, table) in innerTables)
        {
            if (table.FindColumn(columnName) is not null)
            {
                return alias;
            }
        }

        return null;
    }

    private static string? ExtractFirstSelectColumnName(QueryExpression queryExpr)
    {
        var spec = UnwrapLeadingQuerySpecification(queryExpr);
        if (spec is not null
            && spec.SelectElements.FirstOrDefault() is SelectScalarExpression { Expression: ColumnReferenceExpression { MultiPartIdentifier.Identifiers.Count: > 0 } colRef })
        {
            return colRef.MultiPartIdentifier.Identifiers[^1].Value;
        }

        return null;
    }

    private static ILogicalOp PushPredicatesToGets(
        ILogicalOp op,
        Dictionary<string, List<IFilterPredicate>> pushedByAlias,
        Dictionary<string, HashSet<string>> outerAliasMap,
        bool simplifyOuterToInner,
        List<IFilterPredicate>? residual)
    {
        if (op is LogGet get)
        {
            var matched = new List<IFilterPredicate>();
            foreach (var (alias, preds) in pushedByAlias)
            {
                var exactMatch = string.Equals(alias, get.Alias, StringComparison.OrdinalIgnoreCase);
                var outerMatch = !exactMatch && outerAliasMap.TryGetValue(alias, out var innerSet) && innerSet.Contains(get.Alias);
                if (exactMatch)
                {
                    matched.AddRange(preds);
                }
                else if (outerMatch)
                {
                    foreach (var pred in preds)
                    {
                        var cols = CollectPredicateColumns(pred);
                        if (cols.Count > 0 && cols.All(c => get.Table.FindColumn(c) is not null))
                        {
                            matched.Add(pred);
                        }
                        else if (residual is not null)
                        {
                            residual.Add(pred);
                        }
                    }
                }
                else if (preds.Count > 0)
                {
                    if (residual is not null)
                    {
                        residual.AddRange(preds);
                    }
                    else
                    {
                        matched.AddRange(preds);
                    }
                }
            }

            if (matched.Count > 0)
            {
                return new LogSelect(get, matched.Count == 1 ? matched[0] : new AndFilterPredicate(matched));
            }

            return get;
        }

        if (op is LogSelect sel)
        {
            var pushedChild = PushPredicatesToGets(sel.Child, pushedByAlias, outerAliasMap, simplifyOuterToInner, residual);
            return CombineSelect(pushedChild, sel.Predicate);
        }

        if (op is LogJoin join)
        {
            return PushPredicatesThroughJoin(join, pushedByAlias, outerAliasMap, simplifyOuterToInner, residual);
        }

        if (op is LogSort sort)
        {
            return sort with { Child = PushPredicatesToGets(sort.Child, pushedByAlias, outerAliasMap, simplifyOuterToInner, residual) };
        }

        if (op is LogSequenceProject seqProj && pushedByAlias.Count > 0)
        {
            if (seqProj.PartitionByColumns.Count > 0)
            {
                var partSet = new HashSet<string>(seqProj.PartitionByColumns, StringComparer.OrdinalIgnoreCase);
                var pushable = new Dictionary<string, List<IFilterPredicate>>(StringComparer.OrdinalIgnoreCase);
                var nonPushable = new List<IFilterPredicate>();
                foreach (var (alias, preds) in pushedByAlias)
                {
                    foreach (var pred in preds)
                    {
                        var predCols = CollectPredicateColumns(pred);
                        if (predCols.Count > 0 && predCols.All(partSet.Contains))
                        {
                            AddPredicateToMap(pushable, alias, pred);
                        }
                        else
                        {
                            nonPushable.Add(pred);
                        }
                    }
                }

                if (pushable.Count > 0)
                {
                    var pushedSeq = seqProj with { Child = PushPredicatesToGets(seqProj.Child, pushable, outerAliasMap, simplifyOuterToInner, residual) };
                    if (nonPushable.Count > 0)
                    {
                        if (residual is not null)
                        {
                            residual.AddRange(nonPushable);
                        }
                        else
                        {
                            return new LogSelect(pushedSeq, nonPushable.Count == 1 ? nonPushable[0] : new AndFilterPredicate(nonPushable));
                        }
                    }

                    return pushedSeq;
                }
            }
        }

        if (op is LogUnionAll unionAll)
        {
            return PushPredicatesThroughUnionAll(unionAll, pushedByAlias, outerAliasMap, simplifyOuterToInner, residual);
        }

        if (op is LogGroupBy gb && !gb.HasGroupingSets && gb.GroupByColumns.Count > 0 && pushedByAlias.Count > 0)
        {
            var gbSet = new HashSet<string>(gb.GroupByColumns, StringComparer.OrdinalIgnoreCase);
            var pushable = new Dictionary<string, List<IFilterPredicate>>(StringComparer.OrdinalIgnoreCase);
            var nonPushable = new List<IFilterPredicate>();
            foreach (var (alias, preds) in pushedByAlias)
            {
                foreach (var pred in preds)
                {
                    var predCols = CollectPredicateColumns(pred);
                    if (predCols.Count > 0 && predCols.All(gbSet.Contains))
                    {
                        AddPredicateToMap(pushable, alias, pred);
                    }
                    else
                    {
                        nonPushable.Add(pred);
                    }
                }
            }

            if (pushable.Count > 0)
            {
                var pushedGb = gb with { Child = PushPredicatesToGets(gb.Child, pushable, outerAliasMap, simplifyOuterToInner, residual) };
                if (nonPushable.Count > 0)
                {
                    if (residual is not null)
                    {
                        residual.AddRange(nonPushable);
                    }
                    else
                    {
                        return new LogSelect(pushedGb, nonPushable.Count == 1 ? nonPushable[0] : new AndFilterPredicate(nonPushable));
                    }
                }

                return pushedGb;
            }
        }

        if (pushedByAlias.Count > 0)
        {
            var unpushed = pushedByAlias.Values.SelectMany(p => p).ToList();
            if (unpushed.Count > 0)
            {
                if (residual is not null)
                {
                    residual.AddRange(unpushed);
                }
                else
                {
                    return new LogSelect(op, unpushed.Count == 1 ? unpushed[0] : new AndFilterPredicate(unpushed));
                }
            }
        }

        return op;
    }

    private static ILogicalOp PushPredicatesThroughJoin(
        LogJoin join,
        Dictionary<string, List<IFilterPredicate>> pushedByAlias,
        Dictionary<string, HashSet<string>> outerAliasMap,
        bool simplifyOuterToInner,
        List<IFilterPredicate>? residual)
    {
        var kind = join.Kind;
        var leftAliases = CollectOpAliases(join.Left, outerAliasMap);
        var rightAliases = CollectOpAliases(join.Right, outerAliasMap);

        var leftMap = new Dictionary<string, List<IFilterPredicate>>(StringComparer.OrdinalIgnoreCase);
        var rightMap = new Dictionary<string, List<IFilterPredicate>>(StringComparer.OrdinalIgnoreCase);
        HashSet<string>? leftCols = null;
        HashSet<string>? rightCols = null;
        var blockRightPush = kind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi;

        foreach (var (alias, preds) in pushedByAlias)
        {
            if (preds.Count == 0)
            {
                continue;
            }

            var inLeft = leftAliases.Contains(alias);
            var inRight = !blockRightPush && rightAliases.Contains(alias);
            if (inLeft && inRight)
            {
                leftCols ??= CollectOpColumns(join.Left);
                rightCols ??= CollectOpColumns(join.Right);
                foreach (var pred in preds)
                {
                    var predCols = CollectPredicateColumns(pred);
                    var leftOwns = predCols.Count > 0 && predCols.All(c => leftCols.Contains(c));
                    var rightOwns = predCols.Count > 0 && predCols.All(c => rightCols.Contains(c));
                    if (leftOwns && !rightOwns)
                    {
                        AddPredicateToMap(leftMap, alias, pred);
                    }
                    else if (rightOwns && !leftOwns)
                    {
                        AddPredicateToMap(rightMap, alias, pred);
                    }
                    else
                    {
                        residual?.Add(pred);
                    }
                }
            }
            else if (inLeft)
            {
                leftMap[alias] = [.. preds];
            }
            else if (inRight)
            {
                rightMap[alias] = [.. preds];
            }
            else
            {
                residual?.AddRange(preds);
            }
        }

        if (kind is JoinKind.LeftOuter or JoinKind.FullOuter)
        {
            if (simplifyOuterToInner)
            {
                rightMap = PartitionNullableSidePredicates(rightMap, residual, ref kind, JoinKind.LeftOuter);
            }
            else if (rightMap.Count > 0)
            {
                foreach (var preds in rightMap.Values)
                {
                    residual?.AddRange(preds);
                }

                rightMap.Clear();
            }
        }

        if (kind is JoinKind.RightOuter or JoinKind.FullOuter)
        {
            if (simplifyOuterToInner)
            {
                leftMap = PartitionNullableSidePredicates(leftMap, residual, ref kind, JoinKind.RightOuter);
            }
            else if (leftMap.Count > 0)
            {
                foreach (var preds in leftMap.Values)
                {
                    residual?.AddRange(preds);
                }

                leftMap.Clear();
            }
        }

        var leftChild = PushPredicatesToGets(join.Left, leftMap, outerAliasMap, simplifyOuterToInner, residual);
        var rightChild = PushPredicatesToGets(join.Right, rightMap, outerAliasMap, simplifyOuterToInner, residual);
        if (kind != join.Kind && kind == JoinKind.Inner && join.Predicates.Count > 0)
        {
            var leftCascade = ResolveNullRejectingLeafAliases(
                leftChild,
                join.Predicates.Where(jp => jp.LeftTableAlias is not null).Select(jp => (jp.LeftTableAlias!, (string?)jp.LeftColumnName)),
                outerAliasMap);
            var rightCascade = ResolveNullRejectingLeafAliases(
                rightChild,
                join.Predicates.Where(jp => jp.RightTableAlias is not null).Select(jp => (jp.RightTableAlias!, (string?)jp.RightColumnName)),
                outerAliasMap);
            if (leftCascade.Count > 0)
            {
                leftChild = SimplifyOuterJoinsForNullRejectingAliases(leftChild, leftCascade, outerAliasMap);
            }

            if (rightCascade.Count > 0)
            {
                rightChild = SimplifyOuterJoinsForNullRejectingAliases(rightChild, rightCascade, outerAliasMap);
            }
        }

        return join with
        {
            Kind = kind,
            Left = leftChild,
            Right = rightChild,
        };
    }

    private static void AddPredicateToMap(
        Dictionary<string, List<IFilterPredicate>> map,
        string alias,
        IFilterPredicate pred)
    {
        if (!map.TryGetValue(alias, out var list))
        {
            list = [];
            map[alias] = list;
        }

        list.Add(pred);
    }

    private static HashSet<string> CollectOpColumns(ILogicalOp op)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectOpColumnsInto(op, cols);
        return cols;
    }

    private static void CollectOpColumnsInto(ILogicalOp op, HashSet<string> cols)
    {
        switch (op)
        {
            case LogGet get:
                foreach (var c in get.Table.Columns)
                {
                    cols.Add(c.Name);
                }
                break;
            case LogSelect sel:
                CollectOpColumnsInto(sel.Child, cols);
                break;
            case LogGroupBy grp:
                CollectOpColumnsInto(grp.Child, cols);
                foreach (var c in grp.GroupByColumns)
                {
                    cols.Add(c);
                }
                break;
            case LogSort sort:
                CollectOpColumnsInto(sort.Child, cols);
                break;
            case LogSequenceProject seqProj:
                CollectOpColumnsInto(seqProj.Child, cols);
                break;
            case LogTop top:
                CollectOpColumnsInto(top.Child, cols);
                break;
            case LogJoin join:
                CollectOpColumnsInto(join.Left, cols);
                CollectOpColumnsInto(join.Right, cols);
                break;
            case LogUnionAll unionAll:
                CollectOpColumnsInto(unionAll.Left, cols);
                CollectOpColumnsInto(unionAll.Right, cols);
                break;
        }
    }

    private static HashSet<string> CollectPredicateColumns(IFilterPredicate predicate)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectPredicateColumnsInto(predicate, cols);
        return cols;
    }

    private static void CollectPredicateColumnsInto(IFilterPredicate predicate, HashSet<string> cols)
    {
        switch (predicate)
        {
            case ColumnComparisonPredicate cmp:
                cols.Add(cmp.ColumnName);
                break;
            case ColumnToColumnPredicate colCmp:
                cols.Add(colCmp.LeftColumn);
                cols.Add(colCmp.RightColumn);
                break;
            case ColumnBetweenPredicate between:
                cols.Add(between.ColumnName);
                break;
            case ColumnInListPredicate inList:
                cols.Add(inList.ColumnName);
                break;
            case ColumnLikePredicate like:
                cols.Add(like.ColumnName);
                break;
            case ColumnNullPredicate nullPred:
                cols.Add(nullPred.ColumnName);
                break;
            case AndFilterPredicate andPred:
                foreach (var child in andPred.Children)
                {
                    CollectPredicateColumnsInto(child, cols);
                }
                break;
            case OrFilterPredicate orPred:
                foreach (var child in orPred.Children)
                {
                    CollectPredicateColumnsInto(child, cols);
                }
                break;
        }
    }

    private static (IReadOnlyDictionary<string, string?>? LeftMap, IReadOnlyDictionary<string, string?>? RightMap) BuildUnionBranchColumnMaps(
        QueryExpression leftExpr,
        QueryExpression rightExpr)
    {
        var leftSpec = UnwrapLeadingQuerySpecification(leftExpr);
        var rightSpec = UnwrapLeadingQuerySpecification(rightExpr);
        if (leftSpec is null || rightSpec is null || leftSpec.SelectElements.Count == 0 || rightSpec.SelectElements.Count == 0)
        {
            return (null, null);
        }

        var leftItems = new List<(string? OutputName, string? SourceCol)>();
        foreach (var elem in leftSpec.SelectElements)
        {
            if (elem is not SelectScalarExpression scalar)
            {
                return (null, null);
            }

            var srcCol = scalar.Expression is ColumnReferenceExpression { MultiPartIdentifier.Identifiers.Count: > 0 } srcRef
                ? srcRef.MultiPartIdentifier.Identifiers[^1].Value
                : null;
            var outName = scalar.ColumnName?.Value ?? srcCol;
            leftItems.Add((outName, srcCol));
        }

        var rightSources = new List<string?>();
        foreach (var elem in rightSpec.SelectElements)
        {
            if (elem is not SelectScalarExpression scalar)
            {
                return (null, null);
            }

            var srcCol = scalar.Expression is ColumnReferenceExpression { MultiPartIdentifier.Identifiers.Count: > 0 } srcRef
                ? srcRef.MultiPartIdentifier.Identifiers[^1].Value
                : null;
            rightSources.Add(srcCol);
        }

        if (leftItems.Count != rightSources.Count)
        {
            return (null, null);
        }

        var leftIsBinary = UnwrapQueryParens(leftExpr) is BinaryQueryExpression;
        var rightIsBinary = UnwrapQueryParens(rightExpr) is BinaryQueryExpression;
        var leftMap = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var rightMap = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < leftItems.Count; i++)
        {
            if (string.IsNullOrEmpty(leftItems[i].OutputName))
            {
                continue;
            }

            var outName = leftItems[i].OutputName!;
            leftMap[outName] = leftIsBinary ? outName : leftItems[i].SourceCol;
            rightMap[outName] = rightIsBinary ? outName : rightSources[i];
        }

        return leftMap.Count > 0 ? (leftMap, rightMap) : (null, null);
    }

    private static QueryExpression UnwrapQueryParens(QueryExpression expr)
    {
        while (expr is QueryParenthesisExpression paren)
        {
            expr = paren.QueryExpression;
        }

        return expr;
    }

    private static ILogicalOp PushPredicatesThroughUnionAll(
        LogUnionAll unionAll,
        Dictionary<string, List<IFilterPredicate>> pushedByAlias,
        Dictionary<string, HashSet<string>> outerAliasMap,
        bool simplifyOuterToInner,
        List<IFilterPredicate>? residual)
    {
        if (pushedByAlias.Count == 0)
        {
            return unionAll;
        }

        var currentLeft = unionAll.Left;
        var currentRight = unionAll.Right;
        var unpushed = new List<IFilterPredicate>();

        foreach (var (alias, preds) in pushedByAlias)
        {
            foreach (var pred in preds)
            {
                var leftPred = pred;
                var rightPred = pred;
                if (unionAll.LeftColumnMap is not null && unionAll.RightColumnMap is not null)
                {
                    if (!TryRemapPredicate(pred, unionAll.LeftColumnMap, out leftPred)
                        || !TryRemapPredicate(pred, unionAll.RightColumnMap, out rightPred))
                    {
                        unpushed.Add(pred);
                        continue;
                    }
                }

                var leftMap = new Dictionary<string, List<IFilterPredicate>>(StringComparer.OrdinalIgnoreCase) { [alias] = [leftPred] };
                var rightMap = new Dictionary<string, List<IFilterPredicate>>(StringComparer.OrdinalIgnoreCase) { [alias] = [rightPred] };
                var leftResidual = new List<IFilterPredicate>();
                var rightResidual = new List<IFilterPredicate>();
                var nextLeft = PushPredicatesToGets(currentLeft, leftMap, outerAliasMap, simplifyOuterToInner, leftResidual);
                var nextRight = PushPredicatesToGets(currentRight, rightMap, outerAliasMap, simplifyOuterToInner, rightResidual);
                if (leftResidual.Count == 0 && rightResidual.Count == 0)
                {
                    currentLeft = nextLeft;
                    currentRight = nextRight;
                }
                else
                {
                    unpushed.Add(pred);
                }
            }
        }

        ILogicalOp result = unionAll with { Left = currentLeft, Right = currentRight };
        if (unpushed.Count > 0)
        {
            if (residual is not null)
            {
                residual.AddRange(unpushed);
            }
            else
            {
                result = new LogSelect(result, unpushed.Count == 1 ? unpushed[0] : new AndFilterPredicate(unpushed));
            }
        }

        return result;
    }

    private static bool TryRemapPredicate(
        IFilterPredicate predicate,
        IReadOnlyDictionary<string, string?> columnMap,
        out IFilterPredicate remapped)
    {
        switch (predicate)
        {
            case ColumnComparisonPredicate cmp:
                if (columnMap.TryGetValue(cmp.ColumnName, out var cmpTarget) && !string.IsNullOrEmpty(cmpTarget))
                {
                    remapped = cmp with { ColumnName = cmpTarget };
                    return true;
                }

                remapped = predicate;
                return false;
            case ColumnToColumnPredicate colCmp:
                if (columnMap.TryGetValue(colCmp.LeftColumn, out var leftTarget) && !string.IsNullOrEmpty(leftTarget)
                    && columnMap.TryGetValue(colCmp.RightColumn, out var rightTarget) && !string.IsNullOrEmpty(rightTarget))
                {
                    remapped = colCmp with { LeftColumn = leftTarget, RightColumn = rightTarget };
                    return true;
                }

                remapped = predicate;
                return false;
            case ColumnBetweenPredicate between:
                if (columnMap.TryGetValue(between.ColumnName, out var btwTarget) && !string.IsNullOrEmpty(btwTarget))
                {
                    remapped = between with { ColumnName = btwTarget };
                    return true;
                }

                remapped = predicate;
                return false;
            case ColumnInListPredicate inList:
                if (columnMap.TryGetValue(inList.ColumnName, out var inTarget) && !string.IsNullOrEmpty(inTarget))
                {
                    remapped = inList with { ColumnName = inTarget };
                    return true;
                }

                remapped = predicate;
                return false;
            case ColumnLikePredicate like:
                if (columnMap.TryGetValue(like.ColumnName, out var likeTarget) && !string.IsNullOrEmpty(likeTarget))
                {
                    remapped = like with { ColumnName = likeTarget };
                    return true;
                }

                remapped = predicate;
                return false;
            case ColumnNullPredicate nullPred:
                if (columnMap.TryGetValue(nullPred.ColumnName, out var nullTarget) && !string.IsNullOrEmpty(nullTarget))
                {
                    remapped = nullPred with { ColumnName = nullTarget };
                    return true;
                }

                remapped = predicate;
                return false;
            case AndFilterPredicate andPred:
                var andChildren = new List<IFilterPredicate>(andPred.Children.Count);
                foreach (var child in andPred.Children)
                {
                    if (!TryRemapPredicate(child, columnMap, out var remappedChild))
                    {
                        remapped = predicate;
                        return false;
                    }

                    andChildren.Add(remappedChild);
                }

                remapped = new AndFilterPredicate(andChildren);
                return true;
            case OrFilterPredicate orPred:
                var orChildren = new List<IFilterPredicate>(orPred.Children.Count);
                foreach (var child in orPred.Children)
                {
                    if (!TryRemapPredicate(child, columnMap, out var remappedChild))
                    {
                        remapped = predicate;
                        return false;
                    }

                    orChildren.Add(remappedChild);
                }

                remapped = new OrFilterPredicate(orChildren);
                return true;
            default:
                remapped = predicate;
                return false;
        }
    }

    private static Dictionary<string, List<IFilterPredicate>> PartitionNullableSidePredicates(
        Dictionary<string, List<IFilterPredicate>> sideMap,
        List<IFilterPredicate>? residual,
        ref JoinKind kind,
        JoinKind singleOuterSide)
    {
        var pushable = new Dictionary<string, List<IFilterPredicate>>(StringComparer.OrdinalIgnoreCase);
        var anyNullRejecting = false;

        foreach (var (alias, preds) in sideMap)
        {
            var rejecting = new List<IFilterPredicate>();
            foreach (var pred in preds)
            {
                if (IsNullRejecting(pred))
                {
                    rejecting.Add(pred);
                    anyNullRejecting = true;
                }
                else
                {
                    residual?.Add(pred);
                }
            }

            if (rejecting.Count > 0)
            {
                pushable[alias] = rejecting;
            }
        }

        if (anyNullRejecting)
        {
            if (kind == JoinKind.FullOuter)
            {
                kind = singleOuterSide == JoinKind.LeftOuter ? JoinKind.RightOuter : JoinKind.LeftOuter;
            }
            else
            {
                kind = JoinKind.Inner;
            }
        }

        return pushable;
    }

    private static bool IsNullRejecting(IFilterPredicate predicate) => predicate switch
    {
        ColumnComparisonPredicate cmp => !cmp.IsDistinctFrom || (cmp.Operator == ComparisonOperator.Equal && !cmp.IsUnknownVariable && cmp.ConstantValue is not null),
        ColumnToColumnPredicate colCmp => !colCmp.IsDistinctFrom,
        ColumnBetweenPredicate or ColumnInListPredicate or ColumnLikePredicate => true,
        ColumnNullPredicate nullPred => nullPred.IsNotNull,
        AndFilterPredicate andPred => andPred.Children.Any(IsNullRejecting),
        OrFilterPredicate orPred => orPred.Children.Count > 0 && orPred.Children.All(IsNullRejecting),
        _ => false,
    };

    internal static IFilterPredicate? ParseFilterDefinition(string filterDefinition, CatalogTable table)
    {
        if (string.IsNullOrWhiteSpace(filterDefinition))
        {
            return null;
        }

        var parsed = SqlScriptParser.ParseText("filter.sql", $"SELECT 1 FROM [__filter_target] WHERE {filterDefinition};");
        if (parsed.HasErrors || parsed.Fragment is not TSqlScript script
            || script.Batches.Count == 0
            || script.Batches[0].Statements.Count == 0
            || script.Batches[0].Statements[0] is not SelectStatement select
            || select.QueryExpression is not QuerySpecification spec
            || spec.WhereClause?.SearchCondition is not { } condition)
        {
            return null;
        }

        var tablesByAlias = new Dictionary<string, CatalogTable>(StringComparer.OrdinalIgnoreCase)
        {
            ["__filter_target"] = table,
        };
        var (predicate, _) = TranslatePredicate(condition, tablesByAlias);
        return predicate;
    }

    private static (IFilterPredicate Predicate, HashSet<string> Aliases) TranslatePredicate(
        BooleanExpression expr,
        Dictionary<string, CatalogTable> tablesByAlias)
    {
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        switch (expr)
        {
            case BooleanParenthesisExpression paren:
                return TranslatePredicate(paren.Expression, tablesByAlias);

            case BooleanBinaryExpression bin:
                var (leftPred, leftAliases) = TranslatePredicate(bin.FirstExpression, tablesByAlias);
                var (rightPred, rightAliases) = TranslatePredicate(bin.SecondExpression, tablesByAlias);
                aliases.UnionWith(leftAliases);
                aliases.UnionWith(rightAliases);
                if (bin.BinaryExpressionType == BooleanBinaryExpressionType.And)
                {
                    var flatAnd = new List<IFilterPredicate>();
                    AddFlattenedAnd(flatAnd, leftPred);
                    AddFlattenedAnd(flatAnd, rightPred);
                    return (new AndFilterPredicate(flatAnd), aliases);
                }

                var flatOr = new List<IFilterPredicate>();
                AddFlattenedOr(flatOr, leftPred);
                AddFlattenedOr(flatOr, rightPred);
                return (new OrFilterPredicate(flatOr), aliases);

            case BooleanComparisonExpression cmp:
                return TranslateComparison(cmp, tablesByAlias);

            case BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between } btw:
                return TranslateBetween(btw, tablesByAlias);

            case BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.NotBetween } notBtw:
                var (btwPred, btwAliases) = TranslateBetween(notBtw, tablesByAlias);
                return (NegatePredicate(btwPred), btwAliases);

            case InPredicate inPred:
                return TranslateInPredicate(inPred, tablesByAlias);

            case BooleanIsNullExpression isNull:
                if (TryResolveColumnRef(isNull.Expression, tablesByAlias, out var nullAlias, out var nullCol))
                {
                    aliases.Add(nullAlias);
                    return (new ColumnNullPredicate(nullCol, isNull.IsNot), aliases);
                }

                aliases.UnionWith(CollectReferencedAliases(isNull.Expression, tablesByAlias));
                return (new OpaqueFilterPredicate(), aliases);

            case BooleanNotExpression notExpr:
                var (innerPred, innerAliases) = TranslatePredicate(notExpr.Expression, tablesByAlias);
                return (NegatePredicate(innerPred), innerAliases);

            case DistinctPredicate distinctPred:
                var distinctOp = distinctPred.IsNot ? ComparisonOperator.Equal : ComparisonOperator.NotEqual;
                if (TryResolveColumnRef(distinctPred.FirstExpression, tablesByAlias, out var distAlias, out var distCol))
                {
                    aliases.Add(distAlias);
                    if (TryResolveColumnRef(distinctPred.SecondExpression, tablesByAlias, out var rhsDistAlias, out var rhsDistCol))
                    {
                        aliases.Add(rhsDistAlias);
                        return (new ColumnToColumnPredicate(distCol, distinctOp, rhsDistCol, IsDistinctFrom: true), aliases);
                    }

                    var (distVal, distUnknown) = ExtractConstantOrVariable(distinctPred.SecondExpression);
                    return distVal is null && !distUnknown
                        ? (new ColumnNullPredicate(distCol, !distinctPred.IsNot), aliases)
                        : (new ColumnComparisonPredicate(distCol, distinctOp, distVal, distUnknown, IsDistinctFrom: true), aliases);
                }

                if (TryResolveColumnRef(distinctPred.SecondExpression, tablesByAlias, out var revDistAlias, out var revDistCol))
                {
                    aliases.Add(revDistAlias);
                    var (revVal, revUnknown) = ExtractConstantOrVariable(distinctPred.FirstExpression);
                    return revVal is null && !revUnknown
                        ? (new ColumnNullPredicate(revDistCol, !distinctPred.IsNot), aliases)
                        : (new ColumnComparisonPredicate(revDistCol, distinctOp, revVal, revUnknown, IsDistinctFrom: true), aliases);
                }

                aliases.UnionWith(CollectReferencedAliases(distinctPred.FirstExpression, tablesByAlias));
                aliases.UnionWith(CollectReferencedAliases(distinctPred.SecondExpression, tablesByAlias));
                return (new OpaqueFilterPredicate(), aliases);

            case LikePredicate likePred:
                if (TryResolveColumnRef(likePred.FirstExpression, tablesByAlias, out var likeAlias, out var likeCol))
                {
                    aliases.Add(likeAlias);
                    var likeRhsAliases = CollectReferencedAliases(likePred.SecondExpression, tablesByAlias);
                    if (likePred.EscapeExpression is not null)
                    {
                        likeRhsAliases.UnionWith(CollectReferencedAliases(likePred.EscapeExpression, tablesByAlias));
                    }

                    if (likeRhsAliases.Count > 0
                        || ContainsColumnReference(likePred.SecondExpression)
                        || (likePred.EscapeExpression is not null && ContainsColumnReference(likePred.EscapeExpression)))
                    {
                        aliases.UnionWith(likeRhsAliases);
                        return (new OpaqueFilterPredicate(CardinalityConstants.SelectivityLike), aliases);
                    }

                    var pattern = likePred.SecondExpression is StringLiteral lit ? lit.Value : null;
                    var avgWidth = tablesByAlias.TryGetValue(likeAlias, out var likeTable)
                        ? likeTable.FindColumn(likeCol)?.Type?.Length ?? 10
                        : 10;
                    return (new ColumnLikePredicate(likeCol, pattern, pattern is null, avgWidth > 0 ? avgWidth : 10, IsNot: likePred.NotDefined), aliases);
                }

                aliases.UnionWith(CollectReferencedAliases(likePred.FirstExpression, tablesByAlias));
                aliases.UnionWith(CollectReferencedAliases(likePred.SecondExpression, tablesByAlias));
                return (new OpaqueFilterPredicate(CardinalityConstants.SelectivityLike), aliases);

            default:
                aliases.UnionWith(CollectReferencedAliases(expr, tablesByAlias));
                return (new OpaqueFilterPredicate(), aliases);
        }
    }

    private static (IFilterPredicate Predicate, HashSet<string> Aliases) TranslateComparison(
        BooleanComparisonExpression cmp,
        Dictionary<string, CatalogTable> tablesByAlias)
    {
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!TryMapComparisonOperator(cmp.ComparisonType, out var op))
        {
            aliases.UnionWith(CollectReferencedAliases(cmp, tablesByAlias));
            return (new OpaqueFilterPredicate(), aliases);
        }

        if (TryResolveColumnRef(cmp.FirstExpression, tablesByAlias, out var alias, out var col))
        {
            aliases.Add(alias);
            if (TryResolveColumnRef(cmp.SecondExpression, tablesByAlias, out var rhsAlias, out var rhsCol))
            {
                aliases.Add(rhsAlias);
                return (new ColumnToColumnPredicate(col, op, rhsCol), aliases);
            }

            var rhsAliases = CollectReferencedAliases(cmp.SecondExpression, tablesByAlias);
            if (rhsAliases.Count > 0 || ContainsColumnReference(cmp.SecondExpression))
            {
                aliases.UnionWith(rhsAliases);
                return (new OpaqueFilterPredicate(op == ComparisonOperator.Equal ? CardinalityConstants.SelectivityEqual : CardinalityConstants.SelectivityUnknown), aliases);
            }

            var (value, isUnknown) = ExtractConstantOrVariable(cmp.SecondExpression);
            return (new ColumnComparisonPredicate(col, op, value, isUnknown), aliases);
        }

        if (TryResolveColumnRef(cmp.SecondExpression, tablesByAlias, out alias, out col))
        {
            aliases.Add(alias);
            var lhsAliases = CollectReferencedAliases(cmp.FirstExpression, tablesByAlias);
            if (lhsAliases.Count > 0 || ContainsColumnReference(cmp.FirstExpression))
            {
                aliases.UnionWith(lhsAliases);
                return (new OpaqueFilterPredicate(op == ComparisonOperator.Equal ? CardinalityConstants.SelectivityEqual : CardinalityConstants.SelectivityUnknown), aliases);
            }

            var (value, isUnknown) = ExtractConstantOrVariable(cmp.FirstExpression);
            return (new ColumnComparisonPredicate(col, FlipOperator(op), value, isUnknown), aliases);
        }

        aliases.UnionWith(CollectReferencedAliases(cmp.FirstExpression, tablesByAlias));
        aliases.UnionWith(CollectReferencedAliases(cmp.SecondExpression, tablesByAlias));
        return (new OpaqueFilterPredicate(op == ComparisonOperator.Equal ? CardinalityConstants.SelectivityEqual : CardinalityConstants.SelectivityUnknown), aliases);
    }

    private static (IFilterPredicate Predicate, HashSet<string> Aliases) TranslateBetween(
        BooleanTernaryExpression btw,
        Dictionary<string, CatalogTable> tablesByAlias)
    {
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!TryResolveColumnRef(btw.FirstExpression, tablesByAlias, out var alias, out var col))
        {
            aliases.UnionWith(CollectReferencedAliases(btw, tablesByAlias));
            return (new OpaqueFilterPredicate(), aliases);
        }

        aliases.Add(alias);
        var boundAliases = CollectReferencedAliases(btw.SecondExpression, tablesByAlias);
        boundAliases.UnionWith(CollectReferencedAliases(btw.ThirdExpression, tablesByAlias));
        if (boundAliases.Count > 0
            || ContainsColumnReference(btw.SecondExpression)
            || ContainsColumnReference(btw.ThirdExpression))
        {
            aliases.UnionWith(boundAliases);
            return (new OpaqueFilterPredicate(CardinalityConstants.SelectivityGreaterThan * CardinalityConstants.SelectivityGreaterThan), aliases);
        }

        var (low, lowUnknown) = ExtractConstantOrVariable(btw.SecondExpression);
        var (high, highUnknown) = ExtractConstantOrVariable(btw.ThirdExpression);
        return (new ColumnBetweenPredicate(col, low, high, lowUnknown || highUnknown), aliases);
    }

    private static (IFilterPredicate Predicate, HashSet<string> Aliases) TranslateInPredicate(
        InPredicate inPred,
        Dictionary<string, CatalogTable> tablesByAlias)
    {
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!TryResolveColumnRef(inPred.Expression, tablesByAlias, out var alias, out var col))
        {
            aliases.UnionWith(CollectReferencedAliases(inPred.Expression, tablesByAlias));
            return (new OpaqueFilterPredicate(), aliases);
        }

        aliases.Add(alias);
        if (inPred.Subquery is not null)
        {
            return (new OpaqueFilterPredicate(inPred.NotDefined ? CardinalityConstants.SelectivityNotEqual : CardinalityConstants.SelectivityEqual), aliases);
        }

        var itemAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasColRefInItems = false;
        foreach (var item in inPred.Values)
        {
            itemAliases.UnionWith(CollectReferencedAliases(item, tablesByAlias));
            if (ContainsColumnReference(item))
            {
                hasColRefInItems = true;
            }
        }

        if (itemAliases.Count > 0 || hasColRefInItems)
        {
            aliases.UnionWith(itemAliases);
            return (new OpaqueFilterPredicate(inPred.NotDefined ? CardinalityConstants.SelectivityNotEqual : CardinalityConstants.SelectivityEqual), aliases);
        }

        var values = new List<object?>();
        var hasUnknown = false;
        foreach (var item in inPred.Values)
        {
            var (val, unknown) = ExtractConstantOrVariable(item);
            values.Add(val);
            hasUnknown |= unknown;
        }

        return (new ColumnInListPredicate(col, values, hasUnknown, IsNot: inPred.NotDefined), aliases);
    }

    private static (object? Value, bool IsUnknown) ExtractConstantOrVariable(ScalarExpression expr)
    {
        return expr switch
        {
            ParenthesisExpression paren => ExtractConstantOrVariable(paren.Expression),
            IntegerLiteral intLit when long.TryParse(intLit.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) => (i, false),
            NumericLiteral numLit when decimal.TryParse(numLit.Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) => (d, false),
            RealLiteral realLit when double.TryParse(realLit.Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var r) => (r, false),
            StringLiteral strLit => (strLit.Value, false),
            NullLiteral => (null, false),
            UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative } neg
                when ExtractConstantOrVariable(neg.Expression) is ({ } inner, false) => NegateNumeric(inner),
            UnaryExpression { UnaryExpressionType: UnaryExpressionType.Positive } pos
                when ExtractConstantOrVariable(pos.Expression) is ({ } innerPos, false) => (innerPos, false),
            _ => (null, true),
        };
    }

    private static (object? Value, bool IsUnknown) NegateNumeric(object value) => value switch
    {
        long l => (-l, false),
        decimal d => (-d, false),
        double r => (-r, false),
        _ => (null, true),
    };

    private static IFilterPredicate NegatePredicate(IFilterPredicate predicate) => predicate switch
    {
        ColumnComparisonPredicate cmp => cmp with
        {
            Operator = cmp.Operator switch
            {
                ComparisonOperator.Equal => ComparisonOperator.NotEqual,
                ComparisonOperator.NotEqual => ComparisonOperator.Equal,
                ComparisonOperator.LessThan => ComparisonOperator.GreaterThanOrEqual,
                ComparisonOperator.LessThanOrEqual => ComparisonOperator.GreaterThan,
                ComparisonOperator.GreaterThan => ComparisonOperator.LessThanOrEqual,
                ComparisonOperator.GreaterThanOrEqual => ComparisonOperator.LessThan,
                _ => cmp.Operator,
            },
        },
        ColumnToColumnPredicate colCmp => colCmp with
        {
            Operator = colCmp.Operator switch
            {
                ComparisonOperator.Equal => ComparisonOperator.NotEqual,
                ComparisonOperator.NotEqual => ComparisonOperator.Equal,
                ComparisonOperator.LessThan => ComparisonOperator.GreaterThanOrEqual,
                ComparisonOperator.LessThanOrEqual => ComparisonOperator.GreaterThan,
                ComparisonOperator.GreaterThan => ComparisonOperator.LessThanOrEqual,
                ComparisonOperator.GreaterThanOrEqual => ComparisonOperator.LessThan,
                _ => colCmp.Operator,
            },
        },
        ColumnBetweenPredicate btw => new OrFilterPredicate(
        [
            new ColumnComparisonPredicate(btw.ColumnName, btw.LowInclusive ? ComparisonOperator.LessThan : ComparisonOperator.LessThanOrEqual, btw.LowValue, btw.IsUnknownVariable || btw.LowValue is null),
            new ColumnComparisonPredicate(btw.ColumnName, btw.HighInclusive ? ComparisonOperator.GreaterThan : ComparisonOperator.GreaterThanOrEqual, btw.HighValue, btw.IsUnknownVariable || btw.HighValue is null),
        ]),
        ColumnNullPredicate nullPred => nullPred with { IsNotNull = !nullPred.IsNotNull },
        ColumnInListPredicate inList => inList with { IsNot = !inList.IsNot },
        ColumnLikePredicate likePred => likePred with { IsNot = !likePred.IsNot },
        AndFilterPredicate andPred => new OrFilterPredicate(andPred.Children.Select(NegatePredicate).ToList()),
        OrFilterPredicate orPred => new AndFilterPredicate(orPred.Children.Select(NegatePredicate).ToList()),
        _ => new OpaqueFilterPredicate(),
    };

    private static bool HasAggregates(QuerySpecification spec) =>
        spec.SelectElements.OfType<SelectScalarExpression>().Any(s => ContainsAggregateCall(s.Expression))
        || (spec.HavingClause?.SearchCondition is { } havingCondition && ContainsAggregateCall(havingCondition));

    private static ILogicalOp ApplyGroupByIfPresent(
        ILogicalOp op,
        QuerySpecification spec,
        Dictionary<string, CatalogTable> tablesByAlias)
    {
        var hasAggregates = HasAggregates(spec);

        if (spec.GroupByClause is null && !hasAggregates)
        {
            return op;
        }

        var groupCols = new List<string>();
        var hasGroupingSets = false;
        if (spec.GroupByClause is not null)
        {
            foreach (var grouping in spec.GroupByClause.GroupingSpecifications)
            {
                CollectGroupingColumns(grouping, tablesByAlias, groupCols, ref hasGroupingSets);
            }
        }

        var aggInputCols = new List<string>();
        if (hasAggregates)
        {
            var aggCollector = new AggregateInputColumnCollector(aggInputCols);
            foreach (var elem in spec.SelectElements)
            {
                elem.Accept(aggCollector);
            }

            spec.HavingClause?.SearchCondition?.Accept(aggCollector);
        }

        return new LogGroupBy(op, groupCols, hasAggregates, hasGroupingSets, aggInputCols.Count > 0 ? aggInputCols : null);
    }

    private sealed class AggregateInputColumnCollector(List<string> cols) : TSqlFragmentVisitor
    {
        public override void ExplicitVisit(ScalarSubquery node)
        {
        }

        public override void ExplicitVisit(FunctionCall node)
        {
            if (node.OverClause is null && AggregateFunctions.Names.Contains(node.FunctionName.Value))
            {
                foreach (var param in node.Parameters)
                {
                    param.Accept(new GroupingColumnCollector(cols));
                }

                return;
            }

            base.ExplicitVisit(node);
        }
    }

    private static void CollectGroupingColumns(
        GroupingSpecification grouping,
        Dictionary<string, CatalogTable> tablesByAlias,
        List<string> groupCols,
        ref bool hasGroupingSets)
    {
        switch (grouping)
        {
            case ExpressionGroupingSpecification exprSpec:
                if (TryResolveColumnRef(exprSpec.Expression, tablesByAlias, out _, out var col))
                {
                    groupCols.Add(col);
                }
                else
                {
                    var exprCols = new List<string>();
                    exprSpec.Expression.Accept(new GroupingColumnCollector(exprCols));
                    groupCols.Add(exprCols.Count > 0 ? exprCols[0] : "ExprGroup");
                }
                break;
            case RollupGroupingSpecification rollup:
                hasGroupingSets = true;
                foreach (var arg in rollup.Arguments)
                {
                    CollectGroupingColumns(arg, tablesByAlias, groupCols, ref hasGroupingSets);
                }
                break;
            case CubeGroupingSpecification cube:
                hasGroupingSets = true;
                foreach (var arg in cube.Arguments)
                {
                    CollectGroupingColumns(arg, tablesByAlias, groupCols, ref hasGroupingSets);
                }
                break;
            case GroupingSetsGroupingSpecification sets:
                if (sets.Sets.Count > 1)
                {
                    hasGroupingSets = true;
                }

                foreach (var set in sets.Sets)
                {
                    CollectGroupingColumns(set, tablesByAlias, groupCols, ref hasGroupingSets);
                }
                break;
            case CompositeGroupingSpecification comp:
                foreach (var item in comp.Items)
                {
                    CollectGroupingColumns(item, tablesByAlias, groupCols, ref hasGroupingSets);
                }
                break;
        }
    }

    private sealed class GroupingColumnCollector(List<string> cols) : TSqlFragmentVisitor
    {
        public override void ExplicitVisit(ColumnReferenceExpression node)
        {
            if (node.MultiPartIdentifier?.Identifiers.Count > 0)
            {
                cols.Add(node.MultiPartIdentifier.Identifiers[^1].Value);
            }
        }
    }

    private static bool ContainsAggregateCall(TSqlFragment expr)
    {
        var finder = new AggregateFunctionFinder();
        expr.Accept(finder);
        return finder.Found;
    }

    private static ILogicalOp ApplyOrderByAndTop(
        ILogicalOp op,
        QuerySpecification spec,
        Dictionary<string, CatalogTable>? tablesByAlias = null) =>
        ApplyOrderByAndOffset(op, spec.OrderByClause, spec.OffsetClause, spec.TopRowFilter, tablesByAlias);

    private static ILogicalOp ApplyOrderByAndOffset(
        ILogicalOp op,
        OrderByClause? orderByClause,
        OffsetClause? offsetClause,
        TopRowFilter? topFilter,
        Dictionary<string, CatalogTable>? tablesByAlias = null)
    {
        var current = op;
        var orderKeys = ExtractOrderByKeys(orderByClause, tablesByAlias);
        if (orderKeys.Count > 0)
        {
            current = new LogSort(current, orderKeys);
        }

        if (offsetClause is not null)
        {
            var (offsetVal, offsetVar) = ExtractConstantOrVariable(offsetClause.OffsetExpression);
            long? offsetCount = !offsetVar && TryConvertToInt64(offsetVal, out var parsedOffset) ? parsedOffset : null;
            long? fetchCount = null;
            var fetchVar = false;
            if (offsetClause.FetchExpression is { } fetchExpr)
            {
                var (fetchVal, isFetchVar) = ExtractConstantOrVariable(fetchExpr);
                if (!isFetchVar && TryConvertToInt64(fetchVal, out var parsedFetch))
                {
                    fetchCount = parsedFetch;
                }
                else
                {
                    fetchVar = true;
                }
            }

            current = new LogTop(current, fetchCount, null, offsetCount, fetchVar);
        }
        else if (topFilter is not null)
        {
            current = ApplyTopFilter(current, topFilter);
        }

        return current;
    }

    private static LogTop ApplyTopFilter(ILogicalOp child, TopRowFilter topFilter)
    {
        var (constVal, isVar) = ExtractConstantOrVariable(topFilter.Expression);
        if (topFilter.Percent)
        {
            if (!isVar && TryConvertToDouble(constVal, out var percent))
            {
                return new LogTop(child, null, percent, null, false, topFilter.WithTies);
            }

            return new LogTop(child, null, null, null, true, topFilter.WithTies);
        }

        if (!isVar && TryConvertToInt64(constVal, out var constantCount))
        {
            return new LogTop(child, constantCount, null, null, false, topFilter.WithTies);
        }

        return new LogTop(child, null, null, null, true, topFilter.WithTies);
    }

    private static bool TryConvertToInt64(object? value, out long result)
    {
        switch (value)
        {
            case long l:
                result = l;
                return true;
            case int i:
                result = i;
                return true;
            case short s:
                result = s;
                return true;
            case byte b:
                result = b;
                return true;
            case decimal d when d >= long.MinValue && d <= long.MaxValue:
                result = (long)d;
                return true;
            case double dbl when !double.IsNaN(dbl) && !double.IsInfinity(dbl) && dbl >= long.MinValue && dbl <= long.MaxValue:
                result = (long)dbl;
                return true;
            case string str when long.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed):
                result = parsed;
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private static bool TryConvertToDouble(object? value, out double result)
    {
        switch (value)
        {
            case double dbl when !double.IsNaN(dbl) && !double.IsInfinity(dbl):
                result = dbl;
                return true;
            case decimal d:
                result = (double)d;
                return true;
            case long l:
                result = l;
                return true;
            case int i:
                result = i;
                return true;
            case short s:
                result = s;
                return true;
            case byte b:
                result = b;
                return true;
            case string str when double.TryParse(str, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && !double.IsNaN(parsed) && !double.IsInfinity(parsed):
                result = parsed;
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private static bool ContainsColumnReference(TSqlFragment fragment)
    {
        var finder = new AnyColumnReferenceFinder();
        fragment.Accept(finder);
        return finder.Found;
    }

    private sealed class AnyColumnReferenceFinder : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void ExplicitVisit(ColumnReferenceExpression node)
        {
            Found = true;
        }
    }

    private static LogSelect CombineSelect(ILogicalOp child, IFilterPredicate predicate)
    {
        if (child is LogSelect inner)
        {
            var merged = new List<IFilterPredicate>();
            AddFlattenedAnd(merged, inner.Predicate);
            AddFlattenedAnd(merged, predicate);
            return new LogSelect(inner.Child, merged.Count == 1 ? merged[0] : new AndFilterPredicate(merged));
        }

        return new LogSelect(child, predicate);
    }

    private static void AddFlattenedAnd(List<IFilterPredicate> target, IFilterPredicate pred)
    {
        if (pred is AndFilterPredicate andPred)
        {
            target.AddRange(andPred.Children);
        }
        else
        {
            target.Add(pred);
        }
    }

    private static void AddFlattenedOr(List<IFilterPredicate> target, IFilterPredicate pred)
    {
        if (pred is OrFilterPredicate orPred)
        {
            target.AddRange(orPred.Children);
        }
        else
        {
            target.Add(pred);
        }
    }

    private static HashSet<string> CollectReferencedAliases(TSqlFragment expr, Dictionary<string, CatalogTable> tablesByAlias)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var collector = new AliasCollector(tablesByAlias, found);
        expr.Accept(collector);
        return found;
    }

    private sealed class AliasCollector(Dictionary<string, CatalogTable> tablesByAlias, HashSet<string> found) : TSqlFragmentVisitor
    {
        public override void ExplicitVisit(ColumnReferenceExpression node)
        {
            if (TryResolveColumnRef(node, tablesByAlias, out var alias, out _))
            {
                found.Add(alias);
            }
        }
    }

    private sealed class AggregateFunctionFinder : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void ExplicitVisit(FunctionCall node)
        {
            if (node.OverClause is null && AggregateFunctions.Names.Contains(node.FunctionName.Value))
            {
                Found = true;
                return;
            }

            node.AcceptChildren(this);
        }

        public override void ExplicitVisit(ScalarSubquery node)
        {
        }
    }

    private sealed class WindowFunctionFinder : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void ExplicitVisit(FunctionCall node)
        {
            if (node.OverClause is not null)
            {
                Found = true;
                return;
            }

            node.AcceptChildren(this);
        }

        public override void ExplicitVisit(ScalarSubquery node)
        {
        }
    }

    private static long ResolveBuiltInTvfRowCount(string baseName, IList<ScalarExpression>? parameters)
    {
        if (string.Equals(baseName, "GENERATE_SERIES", StringComparison.OrdinalIgnoreCase)
            && parameters is { Count: >= 2 })
        {
            var (startVal, startVar) = ExtractConstantOrVariable(parameters[0]);
            var (stopVal, stopVar) = ExtractConstantOrVariable(parameters[1]);
            if (!startVar && !stopVar
                && TryConvertToDouble(startVal, out var start)
                && TryConvertToDouble(stopVal, out var stop))
            {
                double step;
                if (parameters.Count >= 3)
                {
                    var (stepVal, stepVar) = ExtractConstantOrVariable(parameters[2]);
                    if (stepVar || !TryConvertToDouble(stepVal, out step))
                    {
                        return 50L;
                    }
                }
                else
                {
                    step = start <= stop ? 1.0 : -1.0;
                }

                if (step == 0.0)
                {
                    return 0L;
                }

                var diff = (stop - start) / step;
                if (diff < 0.0)
                {
                    return 0L;
                }

                var count = Math.Floor(diff) + 1.0;
                return count >= long.MaxValue ? long.MaxValue : Math.Max(0L, (long)count);
            }

            return 50L;
        }

        return IsKnownBuiltInTvfName(baseName) ? 50L : 100L;
    }

    private static bool ContainsWindowFunction(TSqlFragment fragment)
    {
        var finder = new WindowFunctionFinder();
        fragment.Accept(finder);
        return finder.Found;
    }

    private static List<string> MergeRequiredColumns(IReadOnlyList<string> existing, HashSet<string> additional)
    {
        if (existing.Count == 0)
        {
            return [.. additional];
        }

        var merged = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        merged.UnionWith(additional);
        return [.. merged];
    }

    private static List<SortKey> ExtractOrderByKeys(
        OrderByClause? orderByClause,
        Dictionary<string, CatalogTable>? tablesByAlias = null)
    {
        var keys = new List<SortKey>();
        if (orderByClause is not { OrderByElements.Count: > 0 })
        {
            return keys;
        }

        var elemIdx = 0;
        foreach (var elem in orderByClause.OrderByElements)
        {
            if (elem.Expression is ColumnReferenceExpression { MultiPartIdentifier.Count: > 0 } colRef)
            {
                var colName = tablesByAlias is not null && TryResolveColumnRef(colRef, tablesByAlias, out _, out var mapped)
                    ? mapped
                    : colRef.MultiPartIdentifier.Identifiers[^1].Value;
                keys.Add(new SortKey(colName, elem.SortOrder == SortOrder.Descending));
            }
            else
            {
                keys.Add(new SortKey($"__order_expr_{elemIdx}", elem.SortOrder == SortOrder.Descending));
            }

            elemIdx++;
        }

        return keys;
    }

    private static List<BooleanExpression> FlattenAnd(BooleanExpression expr)
    {
        var result = new List<BooleanExpression>();
        var stack = new Stack<BooleanExpression>();
        stack.Push(expr);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is BooleanParenthesisExpression paren)
            {
                stack.Push(paren.Expression);
            }
            else if (current is BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } andExpr)
            {
                stack.Push(andExpr.SecondExpression);
                stack.Push(andExpr.FirstExpression);
            }
            else
            {
                result.Add(current);
            }
        }

        return result;
    }

    private static bool TryResolveColumnRef(
        ScalarExpression expr,
        Dictionary<string, CatalogTable> tablesByAlias,
        out string alias,
        out string columnName)
    {
        alias = string.Empty;
        columnName = string.Empty;

        if (expr is not ColumnReferenceExpression { MultiPartIdentifier.Identifiers.Count: > 0 } colRef)
        {
            return false;
        }

        var parts = colRef.MultiPartIdentifier.Identifiers;
        var resolvedCol = parts[^1].Value;
        columnName = resolvedCol;

        var resolved = parts.Count >= 2
            ? TryResolveQualifiedColumn(parts[^2].Value, resolvedCol, tablesByAlias, out alias)
            : TryResolveUnqualifiedColumn(resolvedCol, tablesByAlias, out alias);
        if (resolved && tablesByAlias is AliasTableMap aliasMap)
        {
            if (aliasMap.IsComputedColumn(alias, resolvedCol))
            {
                alias = string.Empty;
                columnName = string.Empty;
                return false;
            }

            if (aliasMap.TryMapColumn(alias, resolvedCol, out var underlyingCol))
            {
                columnName = underlyingCol;
            }
        }

        return resolved;
    }

    private static bool TryResolveQualifiedColumn(
        string candidateAlias,
        string columnName,
        Dictionary<string, CatalogTable> tablesByAlias,
        out string alias)
    {
        if (tablesByAlias.TryGetValue(candidateAlias, out var tbl) && tbl.FindColumn(columnName) is not null)
        {
            alias = candidateAlias;
            return true;
        }

        alias = string.Empty;
        return false;
    }

    private static bool TryResolveUnqualifiedColumn(
        string columnName,
        Dictionary<string, CatalogTable> tablesByAlias,
        out string alias)
    {
        alias = string.Empty;
        var matches = tablesByAlias
            .Where(kvp => kvp.Value.FindColumn(columnName) is not null)
            .Select(kvp => kvp.Key)
            .ToList();

        if (matches.Count == 1)
        {
            alias = matches[0];
            return true;
        }

        return false;
    }

    private static bool TryMapComparisonOperator(BooleanComparisonType type, out ComparisonOperator op)
    {
        switch (type)
        {
            case BooleanComparisonType.Equals:
                op = ComparisonOperator.Equal;
                return true;
            case BooleanComparisonType.NotEqualToBrackets:
            case BooleanComparisonType.NotEqualToExclamation:
                op = ComparisonOperator.NotEqual;
                return true;
            case BooleanComparisonType.LessThan:
                op = ComparisonOperator.LessThan;
                return true;
            case BooleanComparisonType.LessThanOrEqualTo:
            case BooleanComparisonType.NotGreaterThan:
                op = ComparisonOperator.LessThanOrEqual;
                return true;
            case BooleanComparisonType.GreaterThan:
                op = ComparisonOperator.GreaterThan;
                return true;
            case BooleanComparisonType.GreaterThanOrEqualTo:
            case BooleanComparisonType.NotLessThan:
                op = ComparisonOperator.GreaterThanOrEqual;
                return true;
            default:
                op = ComparisonOperator.Equal;
                return false;
        }
    }

    private static ComparisonOperator FlipOperator(ComparisonOperator op) => op switch
    {
        ComparisonOperator.LessThan => ComparisonOperator.GreaterThan,
        ComparisonOperator.LessThanOrEqual => ComparisonOperator.GreaterThanOrEqual,
        ComparisonOperator.GreaterThan => ComparisonOperator.LessThan,
        ComparisonOperator.GreaterThanOrEqual => ComparisonOperator.LessThanOrEqual,
        _ => op,
    };

    private sealed class ColumnCollector(
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> columnsByAlias) : TSqlFragmentVisitor
    {
        public override void ExplicitVisit(ScalarSubquery node)
        {
        }

        public override void ExplicitVisit(QueryDerivedTable node)
        {
        }

        public override void ExplicitVisit(ColumnReferenceExpression node)
        {
            if (TryResolveColumnRef(node, tablesByAlias, out var alias, out var colName))
            {
                if (!columnsByAlias.TryGetValue(alias, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    columnsByAlias[alias] = set;
                }

                set.Add(colName);
            }
        }
    }
}
