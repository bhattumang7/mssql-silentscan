using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Algebrizer;

public static class SqlAlgebrizer
{
    private const int MaxExpansionDepth = 12;

    private sealed class BindScope
    {
        private readonly Dictionary<string, Dictionary<string, ColRefId>> _byAlias = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ColRefId?> _unqualified = new(StringComparer.OrdinalIgnoreCase);

        public BindScope? Parent { get; }

        public BindScope(BindScope? parent = null)
        {
            Parent = parent;
        }

        public void AddColumn(string alias, string colName, ColRefId colRef)
        {
            if (!_byAlias.TryGetValue(alias, out var aliasMap))
            {
                aliasMap = new Dictionary<string, ColRefId>(StringComparer.OrdinalIgnoreCase);
                _byAlias[alias] = aliasMap;
            }

            aliasMap[colName] = colRef;

            if (_unqualified.ContainsKey(colName))
            {
                _unqualified[colName] = null;
            }
            else
            {
                _unqualified[colName] = colRef;
            }
        }

        public void MergeFrom(BindScope child)
        {
            foreach (var (alias, cols) in child._byAlias)
            {
                foreach (var (colName, colRef) in cols)
                {
                    AddColumn(alias, colName, colRef);
                }
            }
        }

        public List<ColRefId> AllLocalCols()
        {
            var result = new List<ColRefId>();
            foreach (var cols in _byAlias.Values)
            {
                result.AddRange(cols.Values);
            }

            return result;
        }

        public List<(string ColName, ColRefId ColRef)> AllAliasColumns(string? aliasFilter = null)
        {
            var result = new List<(string, ColRefId)>();
            if (aliasFilter is not null && _byAlias.TryGetValue(aliasFilter, out var specific))
            {
                foreach (var (k, v) in specific)
                {
                    result.Add((k, v));
                }

                return result;
            }

            foreach (var cols in _byAlias.Values)
            {
                foreach (var (k, v) in cols)
                {
                    result.Add((k, v));
                }
            }

            return result;
        }

        public bool TryResolve(ColumnReferenceExpression colExpr, out ColRefId colRef)
        {
            var ids = colExpr.MultiPartIdentifier?.Identifiers;
            if (ids is null || ids.Count == 0)
            {
                colRef = default;
                return false;
            }

            var colName = ids[^1].Value;
            if (ids.Count >= 2)
            {
                var qualifier = ids[^2].Value;
                if (_byAlias.TryGetValue(qualifier, out var aliasMap) && aliasMap.TryGetValue(colName, out colRef))
                {
                    return true;
                }
            }
            else if (_unqualified.TryGetValue(colName, out var found) && found.HasValue)
            {
                colRef = found.Value;
                return true;
            }

            if (Parent is not null)
            {
                return Parent.TryResolve(colExpr, out colRef);
            }

            colRef = default;
            return false;
        }
    }

    private sealed class AlgebrizerContext
    {
        public DatabaseCatalog Catalog { get; }
        public ColRefTable ColRefs { get; } = new();
        public Dictionary<string, CommonTableExpression> Ctes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ActiveViews { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int Depth { get; set; }

        public AlgebrizerContext(DatabaseCatalog catalog)
        {
            Catalog = catalog;
        }
    }

    public static BoundQuery Bind(TSqlStatement statement, DatabaseCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(catalog);

        var ctx = new AlgebrizerContext(catalog);
        var hints = new List<OptimizerHint>();
        RelOp root = statement switch
        {
            SelectStatement select => BindSelect(select, ctx, hints),
            InsertStatement { InsertSpecification.InsertSource: SelectInsertSource selSource } insert =>
                BindWithCtes(insert.WithCtesAndXmlNamespaces, selSource.Select, ctx, null, out _),
            UpdateStatement update => BindUpdateOrDelete(
                update.WithCtesAndXmlNamespaces,
                update.UpdateSpecification.FromClause,
                update.UpdateSpecification.Target,
                update.UpdateSpecification.WhereClause,
                update.UpdateSpecification.TopRowFilter,
                update.OptimizerHints,
                ctx,
                hints),
            DeleteStatement delete => BindUpdateOrDelete(
                delete.WithCtesAndXmlNamespaces,
                delete.DeleteSpecification.FromClause,
                delete.DeleteSpecification.Target,
                delete.DeleteSpecification.WhereClause,
                delete.DeleteSpecification.TopRowFilter,
                delete.OptimizerHints,
                ctx,
                hints),
            MergeStatement merge => MergeAndApplyAlgebrizer.BindMerge(merge, catalog, ctx.ColRefs),
            _ => new RelUnmodeled($"Statement '{statement.GetType().Name}' is outside algebrizer scope."),
        };

        return new BoundQuery(root, ctx.ColRefs, hints);
    }

    public static ScalarOp BindStandaloneFilter(
        BooleanExpression boolExpr,
        IReadOnlyDictionary<string, ColRefId> columnMap,
        ColRefTable colRefs)
    {
        ArgumentNullException.ThrowIfNull(boolExpr);
        ArgumentNullException.ThrowIfNull(columnMap);
        ArgumentNullException.ThrowIfNull(colRefs);

        var scope = new BindScope();
        foreach (var (colName, colRef) in columnMap)
        {
            scope.AddColumn("t", colName, colRef);
        }

        var dummyCatalog = new DatabaseCatalog();
        var ctx = new AlgebrizerContext(dummyCatalog);
        return BindScalarWithColTable(boolExpr, ctx, scope, colRefs);
    }

    public static BoundQuery Bind(SelectStatement statement, DatabaseCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(catalog);

        var ctx = new AlgebrizerContext(catalog);
        var hints = new List<OptimizerHint>();
        var root = BindSelect(statement, ctx, hints);
        return new BoundQuery(root, ctx.ColRefs, hints);
    }

    private static RelOp BindSelect(SelectStatement select, AlgebrizerContext ctx, List<OptimizerHint> hints)
    {
        if (select.OptimizerHints is { Count: > 0 })
        {
            hints.AddRange(select.OptimizerHints);
        }

        return BindWithCtes(select.WithCtesAndXmlNamespaces, select.QueryExpression, ctx, null, out _);
    }

    private static RelOp BindWithCtes(
        WithCtesAndXmlNamespaces? withClause,
        QueryExpression queryExpr,
        AlgebrizerContext ctx,
        BindScope? parentScope,
        out BindScope outputScope)
    {
        var savedCtes = new Dictionary<string, CommonTableExpression>(ctx.Ctes, StringComparer.OrdinalIgnoreCase);
        if (withClause?.CommonTableExpressions is { Count: > 0 } ctes)
        {
            foreach (var cte in ctes)
            {
                ctx.Ctes[cte.ExpressionName.Value] = cte;
            }
        }

        try
        {
            return BindQueryExpression(queryExpr, ctx, parentScope, out outputScope);
        }
        finally
        {
            ctx.Ctes.Clear();
            foreach (var kv in savedCtes)
            {
                ctx.Ctes[kv.Key] = kv.Value;
            }
        }
    }

    private static RelOp BindQueryExpression(
        QueryExpression queryExpr,
        AlgebrizerContext ctx,
        BindScope? parentScope,
        out BindScope outputScope)
    {
        switch (queryExpr)
        {
            case QueryParenthesisExpression paren:
                var inner = BindQueryExpression(paren.QueryExpression, ctx, parentScope, out outputScope);
                if (paren.OrderByClause is not null)
                {
                    inner = BindOrderBy(inner, paren.OrderByClause, outputScope);
                }

                return inner;

            case QuerySpecification spec:
                return BindQuerySpecification(spec, ctx, parentScope, out outputScope);

            case BinaryQueryExpression bin:
                return BindBinaryQuery(bin, ctx, parentScope, out outputScope);

            default:
                outputScope = new BindScope(parentScope);
                return new RelUnmodeled($"Unsupported QueryExpression '{queryExpr.GetType().Name}'.");
        }
    }

    private static RelOp BindQuerySpecification(
        QuerySpecification spec,
        AlgebrizerContext ctx,
        BindScope? parentScope,
        out BindScope outputScope)
    {
        var scope = new BindScope(parentScope);
        RelOp current;

        if (spec.FromClause is { TableReferences.Count: > 0 })
        {
            current = BindTableReference(spec.FromClause.TableReferences[0], ctx, scope, out var firstScope);
            scope.MergeFrom(firstScope);
            for (var i = 1; i < spec.FromClause.TableReferences.Count; i++)
            {
                var right = BindTableReference(spec.FromClause.TableReferences[i], ctx, scope, out var rightScope);
                scope.MergeFrom(rightScope);
                current = new RelJoin(current, right, JoinKind.Inner, EquatableList<JoinColPredicate>.Empty);
            }
        }
        else
        {
            current = new RelConstTableGet(1, EquatableList<ColRefId>.Empty);
        }

        if (spec.WhereClause?.SearchCondition is { } whereExpr)
        {
            var pred = BindScalar(whereExpr, ctx, scope);
            current = new RelSelect(current, pred);
        }

        var hasAggregates = ContainsAggregates(spec.SelectElements) || spec.HavingClause is not null;
        if (spec.GroupByClause is not null || hasAggregates)
        {
            var groupByCols = new List<ColRefId>();
            var hasGroupingSets = false;
            if (spec.GroupByClause is not null)
            {
                foreach (var gs in spec.GroupByClause.GroupingSpecifications)
                {
                    switch (gs)
                    {
                        case ExpressionGroupingSpecification exprGs:
                            if (BindScalar(exprGs.Expression, ctx, scope) is ScaColRef colRef)
                            {
                                groupByCols.Add(colRef.ColRef);
                            }

                            break;
                        case RollupGroupingSpecification:
                        case CubeGroupingSpecification:
                        case GroupingSetsGroupingSpecification:
                            hasGroupingSets = true;
                            break;
                    }
                }
            }

            var gbOutputs = new List<ColRefId>(groupByCols);
            var aggOutCol = ctx.ColRefs.AllocateComputed("agg", null, true);
            if (hasAggregates)
            {
                gbOutputs.Add(aggOutCol);
            }

            current = new RelGroupBy(
                current,
                EquatableList.From(groupByCols),
                EquatableList.From(gbOutputs),
                hasAggregates,
                hasGroupingSets);

            if (spec.HavingClause?.SearchCondition is { } havingExpr)
            {
                var havingPred = BindScalar(havingExpr, ctx, scope);
                current = new RelSelect(current, havingPred);
            }
        }

        var windowExprs = CollectWindowFunctions(spec.SelectElements);
        foreach (var winCall in windowExprs)
        {
            var partCols = new List<ColRefId>();
            if (winCall.OverClause?.Partitions is { Count: > 0 } partitions)
            {
                foreach (var partExpr in partitions)
                {
                    if (BindScalar(partExpr, ctx, scope) is ScaColRef partCol)
                    {
                        partCols.Add(partCol.ColRef);
                    }
                }
            }

            var winOrder = new List<ColRefSortKey>();
            if (winCall.OverClause?.OrderByClause is { OrderByElements.Count: > 0 } winOrderBy)
            {
                foreach (var elem in winOrderBy.OrderByElements)
                {
                    if (BindScalar(elem.Expression, ctx, scope) is ScaColRef ordCol)
                    {
                        winOrder.Add(new ColRefSortKey(ordCol.ColRef, elem.SortOrder == SortOrder.Descending));
                    }
                }
            }

            var winOutCol = ctx.ColRefs.AllocateComputed(winCall.FunctionName.Value, new SqlType(SqlTypeCategory.BigInt), false);
            var outList = new List<ColRefId>(scope.AllLocalCols()) { winOutCol };
            current = new RelSequenceProject(
                current,
                EquatableList.From(partCols),
                EquatableList.From(winOrder),
                EquatableList.From(outList),
                IsWindowAggregate: !IsRankingWindowFunction(winCall.FunctionName.Value));
        }

        var (projectedOp, projScope) = BindProjection(current, spec.SelectElements, ctx, scope);
        current = projectedOp;

        if (spec.UniqueRowFilter == UniqueRowFilter.Distinct)
        {
            var distinctCols = EquatableList.From(projScope.AllLocalCols());
            current = new RelGroupBy(current, distinctCols, distinctCols, HasAggregateExpressions: false);
        }

        if (spec.OrderByClause is not null)
        {
            current = BindOrderBy(current, spec.OrderByClause, projScope);
        }

        if (spec.TopRowFilter is not null || spec.OffsetClause is not null)
        {
            current = BindTop(current, spec.TopRowFilter, spec.OffsetClause);
        }

        outputScope = projScope;
        return current;
    }

    private static (RelOp Op, BindScope OutputScope) BindProjection(
        RelOp child,
        IList<SelectElement> selectElements,
        AlgebrizerContext ctx,
        BindScope inputScope)
    {
        var outputScope = new BindScope(inputScope.Parent);
        var outCols = new List<ColRefId>();
        var assignments = new List<ProjectAssignment>();

        foreach (var elem in selectElements)
        {
            switch (elem)
            {
                case SelectStarExpression star:
                    var qualifier = star.Qualifier?.Identifiers.LastOrDefault()?.Value;
                    foreach (var (colName, colRef) in inputScope.AllAliasColumns(qualifier))
                    {
                        outCols.Add(colRef);
                        outputScope.AddColumn(qualifier ?? "proj", colName, colRef);
                    }

                    break;

                case SelectScalarExpression scalarElem:
                    var boundExpr = BindScalar(scalarElem.Expression, ctx, inputScope);
                    var aliasName = scalarElem.ColumnName?.Value;
                    if (boundExpr is ScaColRef existingCol)
                    {
                        outCols.Add(existingCol.ColRef);
                        var resolvedName = aliasName ?? ctx.ColRefs.Get(existingCol.ColRef).BaseColumnName ?? "col";
                        outputScope.AddColumn("proj", resolvedName, existingCol.ColRef);
                    }
                    else
                    {
                        var compName = aliasName ?? $"expr{outCols.Count}";
                        var compCol = ctx.ColRefs.AllocateComputed(compName, null, true, boundExpr);
                        outCols.Add(compCol);
                        assignments.Add(new ProjectAssignment(compCol, boundExpr));
                        outputScope.AddColumn("proj", compName, compCol);
                    }

                    break;
            }
        }

        if (assignments.Count == 0 && outCols.Count == inputScope.AllLocalCols().Count)
        {
            return (child, outputScope);
        }

        var proj = new RelProject(child, EquatableList.From(outCols), EquatableList.From(assignments));
        return (proj, outputScope);
    }

    private static RelOp BindBinaryQuery(
        BinaryQueryExpression bin,
        AlgebrizerContext ctx,
        BindScope? parentScope,
        out BindScope outputScope)
    {
        var left = BindQueryExpression(bin.FirstQueryExpression, ctx, parentScope, out var leftScope);
        var right = BindQueryExpression(bin.SecondQueryExpression, ctx, parentScope, out var rightScope);

        var leftCols = leftScope.AllLocalCols();
        var rightCols = rightScope.AllLocalCols();
        var count = Math.Min(leftCols.Count, rightCols.Count);
        if (bin.BinaryQueryExpressionType is BinaryQueryExpressionType.Intersect or BinaryQueryExpressionType.Except)
        {
            outputScope = new BindScope(parentScope);
            var joinPreds = new List<JoinColPredicate>(count);
            var distinctCols = new List<ColRefId>(count);
            for (var i = 0; i < count; i++)
            {
                joinPreds.Add(new JoinColPredicate(leftCols[i], rightCols[i], ComparisonOperator.Equal, IsNullSafeEqual: true));
                var lMeta = ctx.ColRefs.Get(leftCols[i]);
                distinctCols.Add(leftCols[i]);
                outputScope.AddColumn("setop", lMeta.BaseColumnName ?? $"set_col_{i}", leftCols[i]);
            }

            var joinKind = bin.BinaryQueryExpressionType == BinaryQueryExpressionType.Intersect
                ? JoinKind.LeftSemi
                : JoinKind.LeftAntiSemi;
            RelOp setOp = new RelJoin(left, right, joinKind, EquatableList.From(joinPreds));
            var gbCols = EquatableList.From(distinctCols);
            setOp = new RelGroupBy(setOp, gbCols, gbCols, HasAggregateExpressions: false);
            if (bin.OrderByClause is not null)
            {
                setOp = BindOrderBy(setOp, bin.OrderByClause, outputScope);
            }

            return setOp;
        }

        var maps = new List<UnionColumnMap>(count);
        outputScope = new BindScope(parentScope);
        var outCols = new List<ColRefId>(count);

        for (var i = 0; i < count; i++)
        {
            var lMeta = ctx.ColRefs.Get(leftCols[i]);
            var rMeta = ctx.ColRefs.Get(rightCols[i]);
            var outCol = ctx.ColRefs.AllocateComputed(
                lMeta.BaseColumnName ?? $"union_col_{i}",
                lMeta.Type ?? rMeta.Type,
                lMeta.IsNullable || rMeta.IsNullable);
            maps.Add(new UnionColumnMap(outCol, leftCols[i], rightCols[i]));
            outCols.Add(outCol);
            outputScope.AddColumn("union", lMeta.BaseColumnName ?? $"union_col_{i}", outCol);
        }

        RelOp unionOp = new RelUnionAll(left, right, EquatableList.From(maps));
        if (bin.BinaryQueryExpressionType == BinaryQueryExpressionType.Union && !bin.All)
        {
            var gbCols = EquatableList.From(outCols);
            unionOp = new RelGroupBy(unionOp, gbCols, gbCols, HasAggregateExpressions: false);
        }

        if (bin.OrderByClause is not null)
        {
            unionOp = BindOrderBy(unionOp, bin.OrderByClause, outputScope);
        }

        return unionOp;
    }

    private static RelOp BindTableReference(
        TableReference tableRef,
        AlgebrizerContext ctx,
        BindScope outerScope,
        out BindScope localScope)
    {
        switch (tableRef)
        {
            case JoinParenthesisTableReference paren:
                return BindTableReference(paren.Join, ctx, outerScope, out localScope);

            case QualifiedJoin qJoin:
            {
                var left = BindTableReference(qJoin.FirstTableReference, ctx, outerScope, out var leftScope);
                var right = BindTableReference(qJoin.SecondTableReference, ctx, outerScope, out var rightScope);
                localScope = new BindScope(outerScope.Parent);
                localScope.MergeFrom(leftScope);
                localScope.MergeFrom(rightScope);

                var kind = qJoin.QualifiedJoinType switch
                {
                    QualifiedJoinType.Inner => JoinKind.Inner,
                    QualifiedJoinType.LeftOuter => JoinKind.LeftOuter,
                    QualifiedJoinType.RightOuter => JoinKind.RightOuter,
                    QualifiedJoinType.FullOuter => JoinKind.FullOuter,
                    _ => JoinKind.Inner,
                };

                var joinPreds = new List<JoinColPredicate>();
                var residualList = new List<ScalarOp>();
                if (qJoin.SearchCondition is not null)
                {
                    var boundCond = BindScalar(qJoin.SearchCondition, ctx, localScope);
                    SplitJoinCondition(boundCond, leftScope, rightScope, joinPreds, residualList);
                }

                var residual = CombineAnd(residualList);
                return new RelJoin(
                    left,
                    right,
                    kind,
                    EquatableList.From(joinPreds),
                    residual);
            }

            case UnqualifiedJoin uJoin:
            {
                var left = BindTableReference(uJoin.FirstTableReference, ctx, outerScope, out var leftScope);
                var applyScope = new BindScope(leftScope);
                var right = BindTableReference(uJoin.SecondTableReference, ctx, applyScope, out var rightScope);
                localScope = new BindScope(outerScope.Parent);
                localScope.MergeFrom(leftScope);
                localScope.MergeFrom(rightScope);

                var isApply = uJoin.UnqualifiedJoinType is UnqualifiedJoinType.CrossApply or UnqualifiedJoinType.OuterApply;
                var kind = uJoin.UnqualifiedJoinType == UnqualifiedJoinType.OuterApply
                    ? JoinKind.LeftOuter
                    : JoinKind.Inner;
                return new RelJoin(left, right, kind, EquatableList<JoinColPredicate>.Empty, IsApply: isApply);
            }

            case NamedTableReference named:
                return BindNamedTable(named, ctx, outerScope, out localScope);

            case QueryDerivedTable derived:
            {
                var inner = BindQueryExpression(derived.QueryExpression, ctx, outerScope, out var innerScope);
                var alias = derived.Alias?.Value ?? $"derived_{ctx.ColRefs.Count}";
                localScope = new BindScope(outerScope.Parent);
                var cols = innerScope.AllAliasColumns();
                for (var i = 0; i < cols.Count; i++)
                {
                    var name = derived.Columns is { Count: > 0 } && i < derived.Columns.Count
                        ? derived.Columns[i].Value
                        : cols[i].ColName;
                    localScope.AddColumn(alias, name, cols[i].ColRef);
                }

                return inner;
            }

            case VariableTableReference varTable:
                return BindCatalogTableByName(
                    varTable.Variable.Name,
                    varTable.Alias?.Value ?? varTable.Variable.Name,
                    hints: null,
                    tvfKind: null,
                    ctx,
                    outerScope,
                    out localScope);

            case SchemaObjectFunctionTableReference tvf:
            {
                var tvfName = SchemaObjectNameHelper.Qualify(tvf.SchemaObject);
                var tvfAlias = tvf.Alias?.Value ?? tvf.SchemaObject.BaseIdentifier.Value;
                TableValuedFunctionKind? tvfKind = ctx.Catalog.TryGetTableValuedFunctionKind(tvfName, out var k) ? k : null;
                return BindCatalogTableByName(tvfName, tvfAlias, hints: null, tvfKind, ctx, outerScope, out localScope);
            }

            case InlineDerivedTable inlineTbl:
            {
                var alias = inlineTbl.Alias?.Value ?? $"values_{ctx.ColRefs.Count}";
                localScope = new BindScope(outerScope.Parent);
                var outCols = new List<ColRefId>(inlineTbl.Columns.Count);
                foreach (var col in inlineTbl.Columns)
                {
                    var cid = ctx.ColRefs.AllocateComputed($"{alias}.{col.Value}", null, true);
                    outCols.Add(cid);
                    localScope.AddColumn(alias, col.Value, cid);
                }

                return new RelConstTableGet(inlineTbl.RowValues.Count, EquatableList.From(outCols));
            }

            default:
                localScope = new BindScope(outerScope.Parent);
                return new RelUnmodeled($"Unsupported TableReference '{tableRef.GetType().Name}'.");
        }
    }

    private static RelOp BindNamedTable(
        NamedTableReference named,
        AlgebrizerContext ctx,
        BindScope outerScope,
        out BindScope localScope)
    {
        var qualifiedName = SchemaObjectNameHelper.Qualify(named.SchemaObject);
        var baseName = named.SchemaObject.BaseIdentifier.Value;
        var alias = named.Alias?.Value ?? baseName;

        if (named.SchemaObject.SchemaIdentifier is null && ctx.Ctes.TryGetValue(baseName, out var cte))
        {
            if (ctx.Depth < MaxExpansionDepth)
            {
                ctx.Depth++;
                try
                {
                    var cteOp = BindQueryExpression(cte.QueryExpression, ctx, outerScope, out var cteScope);
                    localScope = new BindScope(outerScope.Parent);
                    var cteCols = cteScope.AllAliasColumns();
                    for (var i = 0; i < cteCols.Count; i++)
                    {
                        var colName = cte.Columns is { Count: > 0 } && i < cte.Columns.Count
                            ? cte.Columns[i].Value
                            : cteCols[i].ColName;
                        localScope.AddColumn(alias, colName, cteCols[i].ColRef);
                    }

                    return cteOp;
                }
                finally
                {
                    ctx.Depth--;
                }
            }
        }

        if (ctx.Catalog.TryGetViewDefinitionText(qualifiedName, out var viewSql)
            && !ctx.ActiveViews.Contains(qualifiedName)
            && ctx.Depth < MaxExpansionDepth)
        {
            var parsedView = SqlScriptParser.ParseText(qualifiedName, viewSql);
            if (!parsedView.HasErrors
                && parsedView.Fragment is TSqlScript { Batches: [{ Statements: [SelectStatement viewSelect] }] })
            {
                ctx.ActiveViews.Add(qualifiedName);
                ctx.Depth++;
                try
                {
                    var viewOp = BindWithCtes(viewSelect.WithCtesAndXmlNamespaces, viewSelect.QueryExpression, ctx, outerScope, out var viewScope);
                    localScope = new BindScope(outerScope.Parent);
                    foreach (var (colName, colRef) in viewScope.AllAliasColumns())
                    {
                        localScope.AddColumn(alias, colName, colRef);
                    }

                    return viewOp;
                }
                finally
                {
                    ctx.Depth--;
                    ctx.ActiveViews.Remove(qualifiedName);
                }
            }
        }

        var table = ctx.Catalog.Find(qualifiedName) ?? ctx.Catalog.Find(baseName);
        if (table is null)
        {
            localScope = new BindScope(outerScope.Parent);
            return new RelUnmodeled($"Unresolved table '{qualifiedName}'.");
        }

        localScope = new BindScope(outerScope.Parent);
        var outputCols = new List<ColRefId>(table.Columns.Count);
        var bindings = new List<ColumnBinding>(table.Columns.Count);

        foreach (var col in table.Columns)
        {
            var colRef = ctx.ColRefs.AllocateBaseColumn(table, col, alias);
            outputCols.Add(colRef);
            bindings.Add(new ColumnBinding(col.Name, colRef));
            localScope.AddColumn(alias, col.Name, colRef);
        }

        var hints = ExtractTableHints(named.TableHints);
        return new RelGet(
            table,
            alias,
            EquatableList.From(outputCols),
            EquatableList.From(bindings),
            TableHints: hints);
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

    private static void SplitJoinCondition(
        ScalarOp cond,
        BindScope leftScope,
        BindScope rightScope,
        List<JoinColPredicate> joinPreds,
        List<ScalarOp> residualList)
    {
        if (cond is ScaLogical { Operator: LogicalBoolOp.And } andOp)
        {
            foreach (var child in andOp.Children)
            {
                SplitJoinCondition(child, leftScope, rightScope, joinPreds, residualList);
            }

            return;
        }

        if (cond is ScaComp { Left: ScaColRef lCol, Right: ScaColRef rCol } cmp)
        {
            var leftCols = ColRefSet.From(leftScope.AllLocalCols());
            var rightCols = ColRefSet.From(rightScope.AllLocalCols());

            if (leftCols.Contains(lCol.ColRef) && rightCols.Contains(rCol.ColRef))
            {
                joinPreds.Add(new JoinColPredicate(lCol.ColRef, rCol.ColRef, cmp.Operator, cmp.IsNullSafe));
                return;
            }

            if (leftCols.Contains(rCol.ColRef) && rightCols.Contains(lCol.ColRef))
            {
                joinPreds.Add(new JoinColPredicate(rCol.ColRef, lCol.ColRef, FlipComparison(cmp.Operator), cmp.IsNullSafe));
                return;
            }
        }

        residualList.Add(cond);
    }

    private static ComparisonOperator FlipComparison(ComparisonOperator op) => op switch
    {
        ComparisonOperator.LessThan => ComparisonOperator.GreaterThan,
        ComparisonOperator.LessThanOrEqual => ComparisonOperator.GreaterThanOrEqual,
        ComparisonOperator.GreaterThan => ComparisonOperator.LessThan,
        ComparisonOperator.GreaterThanOrEqual => ComparisonOperator.LessThanOrEqual,
        _ => op,
    };

    private static RelOp BindOrderBy(RelOp child, OrderByClause orderBy, BindScope scope)
    {
        var keys = new List<ColRefSortKey>(orderBy.OrderByElements.Count);
        foreach (var elem in orderBy.OrderByElements)
        {
            if (elem.Expression is ColumnReferenceExpression colRefExpr && scope.TryResolve(colRefExpr, out var colRef))
            {
                keys.Add(new ColRefSortKey(colRef, elem.SortOrder == SortOrder.Descending));
            }
        }

        return keys.Count > 0 ? new RelSort(child, EquatableList.From(keys)) : child;
    }

    private static RelTop BindTop(RelOp child, TopRowFilter? topFilter, OffsetClause? offsetClause)
    {
        long? constantCount = null;
        double? percent = null;
        long? offset = null;
        var isVariable = false;
        var withTies = topFilter?.WithTies ?? false;

        if (topFilter is not null)
        {
            if (topFilter.Percent)
            {
                if (TryEvalLong(topFilter.Expression, out var pct))
                {
                    percent = pct;
                }
                else
                {
                    isVariable = true;
                }
            }
            else if (TryEvalLong(topFilter.Expression, out var cnt))
            {
                constantCount = cnt;
            }
            else
            {
                isVariable = true;
            }
        }

        if (offsetClause is not null)
        {
            if (TryEvalLong(offsetClause.OffsetExpression, out var off))
            {
                offset = off;
            }

            if (offsetClause.FetchExpression is not null && TryEvalLong(offsetClause.FetchExpression, out var fetch))
            {
                constantCount = fetch;
            }
        }

        return new RelTop(child, constantCount, percent, offset, isVariable, withTies);
    }

    private static ScalarOp BindScalar(TSqlFragment? fragment, AlgebrizerContext ctx, BindScope scope)
    {
        switch (fragment)
        {
            case null:
                return new ScaUnsupported("Null expression", ColRefSet.Empty);

            case BooleanParenthesisExpression bParen:
                return BindScalar(bParen.Expression, ctx, scope);

            case ParenthesisExpression paren:
                return BindScalar(paren.Expression, ctx, scope);

            case BooleanBinaryExpression bBin:
            {
                var op = bBin.BinaryExpressionType == BooleanBinaryExpressionType.And
                    ? LogicalBoolOp.And
                    : LogicalBoolOp.Or;
                var left = BindScalar(bBin.FirstExpression, ctx, scope);
                var right = BindScalar(bBin.SecondExpression, ctx, scope);
                return new ScaLogical(op, EquatableList.Of(left, right));
            }

            case BooleanNotExpression bNot:
                return new ScaLogical(LogicalBoolOp.Not, EquatableList.Of(BindScalar(bNot.Expression, ctx, scope)));

            case BooleanComparisonExpression cmp:
            {
                var op = MapComparison(cmp.ComparisonType);
                if (op is null)
                {
                    return new ScaUnsupported($"Unsupported comparison {cmp.ComparisonType}", ColRefSet.Empty);
                }

                return new ScaComp(op.Value, BindScalar(cmp.FirstExpression, ctx, scope), BindScalar(cmp.SecondExpression, ctx, scope));
            }

            case DistinctPredicate dist:
                return new ScaComp(
                    ComparisonOperator.Equal,
                    BindScalar(dist.FirstExpression, ctx, scope),
                    BindScalar(dist.SecondExpression, ctx, scope),
                    IsNullSafe: !dist.IsNot);

            case BooleanIsNullExpression isNull:
                return new ScaIsNull(BindScalar(isNull.Expression, ctx, scope), isNull.IsNot);

            case BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between or BooleanTernaryExpressionType.NotBetween } btw:
                return new ScaBetween(
                    BindScalar(btw.FirstExpression, ctx, scope),
                    BindScalar(btw.SecondExpression, ctx, scope),
                    BindScalar(btw.ThirdExpression, ctx, scope),
                    btw.TernaryExpressionType == BooleanTernaryExpressionType.NotBetween);

            case InPredicate inPred:
                if (inPred.Subquery is not null)
                {
                    var subOp = BindQueryExpression(inPred.Subquery.QueryExpression, ctx, scope, out _);
                    return new ScaSubquery(subOp, inPred.NotDefined ? SubqueryKind.NotIn : SubqueryKind.In, BindScalar(inPred.Expression, ctx, scope));
                }

                return new ScaInList(
                    BindScalar(inPred.Expression, ctx, scope),
                    EquatableList.From(inPred.Values.Select(v => BindScalar(v, ctx, scope))),
                    inPred.NotDefined);

            case LikePredicate like:
                return new ScaLike(
                    BindScalar(like.FirstExpression, ctx, scope),
                    BindScalar(like.SecondExpression, ctx, scope),
                    like.NotDefined);

            case ExistsPredicate exists:
                return new ScaSubquery(BindQueryExpression(exists.Subquery.QueryExpression, ctx, scope, out _), SubqueryKind.Exists);

            case ScalarSubquery subq:
                return new ScaSubquery(BindQueryExpression(subq.QueryExpression, ctx, scope, out _), SubqueryKind.Scalar);

            case ColumnReferenceExpression colRefExpr:
                if (scope.TryResolve(colRefExpr, out var colRef))
                {
                    return new ScaColRef(colRef);
                }

                return new ScaUnsupported($"Unresolved column '{FragmentTextRenderer.Render(colRefExpr)}'", ColRefSet.Empty);

            case Literal lit:
                return BindLiteral(lit);

            case UnaryExpression unary when unary.UnaryExpressionType == UnaryExpressionType.Negative && unary.Expression is IntegerLiteral intLit && long.TryParse(intLit.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var negVal):
                return new ScaConst(-negVal, new SqlType(SqlTypeCategory.Int), false);

            case VariableReference varRef:
                return new ScaConst(varRef.Name, null, false);

            case BinaryExpression binExpr:
                return new ScaArithmetic(
                    binExpr.BinaryExpressionType.ToString(),
                    BindScalar(binExpr.FirstExpression, ctx, scope),
                    BindScalar(binExpr.SecondExpression, ctx, scope));

            case CastCall cast:
                return new ScaConvert(BindScalar(cast.Parameter, ctx, scope), new SqlType(SqlTypeCategory.VarChar), false);

            case ConvertCall convert:
                return new ScaConvert(BindScalar(convert.Parameter, ctx, scope), new SqlType(SqlTypeCategory.VarChar), false);

            case SearchedCaseExpression searchedCase:
                return new ScaCase(
                    EquatableList.From(searchedCase.WhenClauses.Select(w => new ScaCaseBranch(BindScalar(w.WhenExpression, ctx, scope), BindScalar(w.ThenExpression, ctx, scope)))),
                    searchedCase.ElseExpression is not null ? BindScalar(searchedCase.ElseExpression, ctx, scope) : null);

            case FunctionCall func:
                return new ScaIntrinsic(
                    func.FunctionName.Value,
                    EquatableList.From(func.Parameters.Select(p => BindScalar(p, ctx, scope))),
                    RejectsNullArguments: false);

            default:
                return new ScaUnsupported(fragment.GetType().Name, ColRefSet.Empty);
        }
    }

    private static ScaConst BindLiteral(Literal lit) => lit switch
    {
        NullLiteral => new ScaConst(null, null, true),
        IntegerLiteral i when long.TryParse(i.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) =>
            new ScaConst(v, new SqlType(SqlTypeCategory.Int), false),
        NumericLiteral n when decimal.TryParse(n.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) =>
            new ScaConst(d, new SqlType(SqlTypeCategory.Decimal), false),
        StringLiteral s =>
            new ScaConst(s.Value, new SqlType(s.IsNational ? SqlTypeCategory.NVarChar : SqlTypeCategory.VarChar, Length: Math.Max(1, s.Value.Length)), false),
        _ => new ScaConst(lit.Value, null, false),
    };

    private static ComparisonOperator? MapComparison(BooleanComparisonType type) => type switch
    {
        BooleanComparisonType.Equals => ComparisonOperator.Equal,
        BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation => ComparisonOperator.NotEqual,
        BooleanComparisonType.LessThan => ComparisonOperator.LessThan,
        BooleanComparisonType.LessThanOrEqualTo => ComparisonOperator.LessThanOrEqual,
        BooleanComparisonType.GreaterThan => ComparisonOperator.GreaterThan,
        BooleanComparisonType.GreaterThanOrEqualTo => ComparisonOperator.GreaterThanOrEqual,
        _ => null,
    };

    private static bool TryEvalLong(ScalarExpression? expr, out long value)
    {
        while (expr is ParenthesisExpression p)
        {
            expr = p.Expression;
        }

        if (expr is IntegerLiteral intLit && long.TryParse(intLit.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static ScalarOp? CombineAnd(List<ScalarOp> conjuncts) => conjuncts.Count switch
    {
        0 => null,
        1 => conjuncts[0],
        _ => new ScaLogical(LogicalBoolOp.And, EquatableList.From(conjuncts)),
    };

    private static bool ContainsAggregates(IList<SelectElement> elements)
    {
        var finder = new AggregateFinderVisitor();
        foreach (var elem in elements)
        {
            elem.Accept(finder);
            if (finder.Found)
            {
                return true;
            }
        }

        return false;
    }

    private static List<FunctionCall> CollectWindowFunctions(IList<SelectElement> elements)
    {
        var collector = new WindowFunctionCollector();
        foreach (var elem in elements)
        {
            elem.Accept(collector);
        }

        return collector.Functions;
    }

    private static RelOp BindUpdateOrDelete(
        WithCtesAndXmlNamespaces? withClause,
        FromClause? fromClause,
        TableReference? target,
        WhereClause? whereClause,
        TopRowFilter? topRowFilter,
        IList<OptimizerHint>? stmtHints,
        AlgebrizerContext ctx,
        List<OptimizerHint> hints)
    {
        if (stmtHints is { Count: > 0 })
        {
            hints.AddRange(stmtHints);
        }

        var savedCtes = new Dictionary<string, CommonTableExpression>(ctx.Ctes, StringComparer.OrdinalIgnoreCase);
        if (withClause?.CommonTableExpressions is { Count: > 0 } ctes)
        {
            foreach (var cte in ctes)
            {
                ctx.Ctes[cte.ExpressionName.Value] = cte;
            }
        }

        try
        {
            var scope = new BindScope();
            RelOp current;
            if (fromClause is { TableReferences.Count: > 0 })
            {
                current = BindTableReference(fromClause.TableReferences[0], ctx, scope, out var firstScope);
                scope.MergeFrom(firstScope);
                for (var i = 1; i < fromClause.TableReferences.Count; i++)
                {
                    var right = BindTableReference(fromClause.TableReferences[i], ctx, scope, out var rightScope);
                    scope.MergeFrom(rightScope);
                    current = new RelJoin(current, right, JoinKind.Inner, EquatableList<JoinColPredicate>.Empty);
                }
            }
            else if (target is not null)
            {
                current = BindTableReference(target, ctx, scope, out var targetScope);
                scope.MergeFrom(targetScope);
            }
            else
            {
                return new RelUnmodeled("DML statement has no target or FROM clause.");
            }

            if (whereClause?.SearchCondition is { } whereExpr)
            {
                current = new RelSelect(current, BindScalar(whereExpr, ctx, scope));
            }

            if (topRowFilter is not null)
            {
                current = BindTop(current, topRowFilter, null);
            }

            return current;
        }
        finally
        {
            ctx.Ctes.Clear();
            foreach (var kv in savedCtes)
            {
                ctx.Ctes[kv.Key] = kv.Value;
            }
        }
    }

    private static RelOp BindCatalogTableByName(
        string name,
        string alias,
        LogGetTableHints? hints,
        TableValuedFunctionKind? tvfKind,
        AlgebrizerContext ctx,
        BindScope outerScope,
        out BindScope localScope)
    {
        var table = ctx.Catalog.Find(name);
        if (table is null)
        {
            localScope = new BindScope(outerScope.Parent);
            return new RelUnmodeled($"Unresolved table '{name}'.");
        }

        localScope = new BindScope(outerScope.Parent);
        var outputCols = new List<ColRefId>(table.Columns.Count);
        var bindings = new List<ColumnBinding>(table.Columns.Count);
        foreach (var col in table.Columns)
        {
            var colRef = ctx.ColRefs.AllocateBaseColumn(table, col, alias);
            outputCols.Add(colRef);
            bindings.Add(new ColumnBinding(col.Name, colRef));
            localScope.AddColumn(alias, col.Name, colRef);
        }

        return new RelGet(
            table,
            alias,
            EquatableList.From(outputCols),
            EquatableList.From(bindings),
            tvfKind,
            hints);
    }

    private static ScalarOp BindScalarWithColTable(
        TSqlFragment fragment,
        AlgebrizerContext ctx,
        BindScope scope,
        ColRefTable colRefs)
    {
        if (fragment is ColumnReferenceExpression colRefExpr && scope.TryResolve(colRefExpr, out var resolved))
        {
            return new ScaColRef(resolved);
        }

        return fragment switch
        {
            BooleanParenthesisExpression bp => BindScalarWithColTable(bp.Expression, ctx, scope, colRefs),
            BooleanBinaryExpression bb => new ScaLogical(
                bb.BinaryExpressionType == BooleanBinaryExpressionType.And ? LogicalBoolOp.And : LogicalBoolOp.Or,
                EquatableList.Of(
                    BindScalarWithColTable(bb.FirstExpression, ctx, scope, colRefs),
                    BindScalarWithColTable(bb.SecondExpression, ctx, scope, colRefs))),
            BooleanIsNullExpression isNull => new ScaIsNull(BindScalarWithColTable(isNull.Expression, ctx, scope, colRefs), isNull.IsNot),
            BooleanComparisonExpression cmp when MapComparison(cmp.ComparisonType) is { } op =>
                new ScaComp(op, BindScalarWithColTable(cmp.FirstExpression, ctx, scope, colRefs), BindScalarWithColTable(cmp.SecondExpression, ctx, scope, colRefs)),
            BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between or BooleanTernaryExpressionType.NotBetween } btw =>
                new ScaBetween(
                    BindScalarWithColTable(btw.FirstExpression, ctx, scope, colRefs),
                    BindScalarWithColTable(btw.SecondExpression, ctx, scope, colRefs),
                    BindScalarWithColTable(btw.ThirdExpression, ctx, scope, colRefs),
                    btw.TernaryExpressionType == BooleanTernaryExpressionType.NotBetween),
            InPredicate inPred when inPred.Subquery is null =>
                new ScaInList(
                    BindScalarWithColTable(inPred.Expression, ctx, scope, colRefs),
                    EquatableList.From(inPred.Values.Select(v => BindScalarWithColTable(v, ctx, scope, colRefs))),
                    inPred.NotDefined),
            _ => BindScalar(fragment, ctx, scope),
        };
    }

    private static bool IsRankingWindowFunction(string name) =>
        name.Equals("ROW_NUMBER", StringComparison.OrdinalIgnoreCase)
        || name.Equals("RANK", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DENSE_RANK", StringComparison.OrdinalIgnoreCase)
        || name.Equals("NTILE", StringComparison.OrdinalIgnoreCase);

    private sealed class AggregateFinderVisitor : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void Visit(FunctionCall node)
        {
            if (node.OverClause is null && AggregateFunctions.Names.Contains(node.FunctionName.Value))
            {
                Found = true;
            }

            base.Visit(node);
        }

        public override void Visit(QuerySpecification node)
        {
        }
    }

    private sealed class WindowFunctionCollector : TSqlFragmentVisitor
    {
        public List<FunctionCall> Functions { get; } = [];

        public override void Visit(FunctionCall node)
        {
            if (node.OverClause is not null)
            {
                Functions.Add(node);
            }

            base.Visit(node);
        }

        public override void Visit(QuerySpecification node)
        {
        }
    }
}
