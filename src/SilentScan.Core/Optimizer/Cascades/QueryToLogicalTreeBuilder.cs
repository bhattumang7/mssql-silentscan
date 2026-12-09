using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Optimizer.Cascades;

public static class QueryToLogicalTreeBuilder
{
    private const int MaxExpansionDepth = 4;

    private sealed record ExpansionContext(
        DatabaseCatalog Catalog,
        Dictionary<string, QueryExpression> CtesByName,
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
                catalog),
            DeleteStatement delete => BuildFromUpdateOrDelete(
                delete.WithCtesAndXmlNamespaces,
                delete.DeleteSpecification.FromClause,
                delete.DeleteSpecification.Target,
                delete.DeleteSpecification.WhereClause,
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
        var cteMap = new Dictionary<string, QueryExpression>(StringComparer.OrdinalIgnoreCase);
        if (withClause is not null)
        {
            foreach (var cte in withClause.CommonTableExpressions)
            {
                if (cte.ExpressionName?.Value is { } name)
                {
                    cteMap[name] = cte.QueryExpression;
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

        var cteMap = new Dictionary<string, QueryExpression>(StringComparer.OrdinalIgnoreCase);
        if (withClause is not null)
        {
            foreach (var cte in withClause.CommonTableExpressions)
            {
                if (cte.ExpressionName?.Value is { } name)
                {
                    cteMap[name] = cte.QueryExpression;
                }
            }
        }

        var ctx = new ExpansionContext(catalog, cteMap, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0);
        var tablesByAlias = new Dictionary<string, CatalogTable>(StringComparer.OrdinalIgnoreCase);
        var columnsByAlias = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var hasWildcard = true;

        var op = BuildFromTree(tableRefs, ctx, tablesByAlias, columnsByAlias, ref hasWildcard);
        if (op is LogUnmodeled)
        {
            return op;
        }

        if (whereClause?.SearchCondition is { } whereExpr)
        {
            op = ApplyWhereClause(op, whereExpr, tablesByAlias, ctx);
        }

        return op;
    }

    private static ILogicalOp BuildQueryExpression(QueryExpression queryExpr, ExpansionContext ctx)
    {
        if (ctx.Depth > MaxExpansionDepth)
        {
            return new LogUnmodeled("Query nesting depth exceeded modeled limit.");
        }

        if (queryExpr is QueryParenthesisExpression paren)
        {
            return BuildQueryExpression(paren.QueryExpression, ctx);
        }

        if (queryExpr is BinaryQueryExpression bin)
        {
            if (bin.BinaryQueryExpressionType != BinaryQueryExpressionType.Union || !bin.All)
            {
                return new LogUnmodeled("Only UNION ALL set operations are modeled.");
            }

            var left = BuildQueryExpression(bin.FirstQueryExpression, ctx);
            if (left is LogUnmodeled)
            {
                return left;
            }

            var right = BuildQueryExpression(bin.SecondQueryExpression, ctx);
            return right is LogUnmodeled ? right : new LogUnionAll(left, right);
        }

        if (queryExpr is not QuerySpecification spec)
        {
            return new LogUnmodeled("Only query specifications and UNION ALL are modeled.");
        }

        return BuildQuerySpecification(spec, ctx);
    }

    private static ILogicalOp BuildQuerySpecification(QuerySpecification spec, ExpansionContext ctx)
    {
        if (spec.FromClause is null || spec.FromClause.TableReferences.Count == 0)
        {
            return new LogUnmodeled("Queries without a FROM clause are outside the modeled scope.");
        }

        if (HasWindowedSelectElement(spec))
        {
            return new LogUnmodeled("Window functions are outside the modeled scope.");
        }

        var tablesByAlias = new Dictionary<string, CatalogTable>(StringComparer.OrdinalIgnoreCase);
        var columnsByAlias = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var hasWildcard = false;

        var fromOp = BuildFromTree(spec.FromClause.TableReferences, ctx, tablesByAlias, columnsByAlias, ref hasWildcard);
        if (fromOp is LogUnmodeled)
        {
            return fromOp;
        }

        CollectReferencedColumns(spec, tablesByAlias, columnsByAlias, ref hasWildcard);
        fromOp = PopulateRequiredColumns(fromOp, tablesByAlias, columnsByAlias, hasWildcard);

        if (spec.WhereClause?.SearchCondition is { } whereExpr)
        {
            fromOp = ApplyWhereClause(fromOp, whereExpr, tablesByAlias, ctx);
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
            var (havingPred, _) = TranslatePredicate(havingExpr, tablesByAlias);
            fromOp = new LogSelect(fromOp, havingPred);
        }

        return ApplyOrderByAndTop(fromOp, spec);
    }

    private static bool HasWindowedSelectElement(QuerySpecification spec) =>
        spec.SelectElements.OfType<SelectScalarExpression>().Any(s => s.Expression is FunctionCall { OverClause: not null });

    private static ILogicalOp BuildFromTree(
        IList<TableReference> tableRefs,
        ExpansionContext ctx,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> columnsByAlias,
        ref bool hasWildcard)
    {
        ILogicalOp? current = null;
        foreach (var tableRef in tableRefs)
        {
            var next = BuildTableReference(tableRef, ctx, tablesByAlias, columnsByAlias, ref hasWildcard);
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
        ref bool hasWildcard)
    {
        return tableRef switch
        {
            NamedTableReference named => BuildNamedTableReference(named, ctx, tablesByAlias, columnsByAlias),
            QueryDerivedTable derived => BuildQueryExpression(derived.QueryExpression, ctx.Deeper()),
            QualifiedJoin qj => BuildQualifiedJoin(qj, ctx, tablesByAlias, columnsByAlias, ref hasWildcard),
            JoinParenthesisTableReference paren => BuildTableReference(paren.Join, ctx, tablesByAlias, columnsByAlias, ref hasWildcard),
            _ => new LogUnmodeled($"Unsupported table reference '{tableRef.GetType().Name}'."),
        };
    }

    private static ILogicalOp BuildNamedTableReference(
        NamedTableReference named,
        ExpansionContext ctx,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> columnsByAlias)
    {
        var rawName = named.SchemaObject.BaseIdentifier.Value;
        if (named.SchemaObject.SchemaIdentifier is null && ctx.CtesByName.TryGetValue(rawName, out var cteExpr))
        {
            if (ctx.ActiveNames.Contains(rawName))
            {
                return new LogUnmodeled($"Recursive CTE '{rawName}' is outside the modeled scope.");
            }

            return BuildQueryExpression(cteExpr, ctx.Enter(rawName));
        }

        var qualifiedName = SchemaObjectNameHelper.Qualify(named.SchemaObject);
        var table = ctx.Catalog.Find(qualifiedName);
        if (table is not null)
        {
            var alias = named.Alias?.Value ?? table.Name;
            tablesByAlias[alias] = table;
            columnsByAlias.TryAdd(alias, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            return new LogGet(table, alias, []);
        }

        if (ctx.Catalog.TryGetViewDefinitionText(qualifiedName, out var viewSql))
        {
            return ExpandView(qualifiedName, viewSql, ctx);
        }

        return new LogUnmodeled($"Unresolved table '{qualifiedName}'.");
    }

    private static ILogicalOp ExpandView(string qualifiedName, string viewSql, ExpansionContext ctx)
    {
        if (ctx.ActiveNames.Contains(qualifiedName) || ctx.Depth >= MaxExpansionDepth)
        {
            return new LogUnmodeled($"Cyclic or deep view '{qualifiedName}' is outside the modeled scope.");
        }

        var parsed = SqlScriptParser.ParseText(qualifiedName, viewSql);
        if (!parsed.HasErrors
            && parsed.Fragment is TSqlScript { Batches: [{ Statements: [CreateViewStatement viewStmt] }] })
        {
            return BuildQueryExpression(viewStmt.SelectStatement.QueryExpression, ctx.Enter(qualifiedName));
        }

        return new LogUnmodeled($"View '{qualifiedName}' could not be expanded.");
    }

    private static ILogicalOp BuildQualifiedJoin(
        QualifiedJoin qj,
        ExpansionContext ctx,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> columnsByAlias,
        ref bool hasWildcard)
    {
        var left = BuildTableReference(qj.FirstTableReference, ctx, tablesByAlias, columnsByAlias, ref hasWildcard);
        if (left is LogUnmodeled)
        {
            return left;
        }

        var right = BuildTableReference(qj.SecondTableReference, ctx, tablesByAlias, columnsByAlias, ref hasWildcard);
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

        var leftAliases = CollectOpAliases(left);
        var rightAliases = CollectOpAliases(right);
        var joinPreds = ExtractJoinPredicates(qj.SearchCondition, tablesByAlias, leftAliases, rightAliases);
        return new LogJoin(left, right, joinKind.Value, joinPreds);
    }

    private static HashSet<string> CollectOpAliases(ILogicalOp op)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Walk(ILogicalOp current)
        {
            switch (current)
            {
                case LogGet get:
                    set.Add(get.Alias);
                    set.Add(get.Table.Name);
                    set.Add(get.Table.QualifiedName);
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
        return set;
    }

    private static List<JoinPredicate> ExtractJoinPredicates(
        BooleanExpression? expr,
        Dictionary<string, CatalogTable> tablesByAlias,
        HashSet<string> leftAliases,
        HashSet<string> rightAliases)
    {
        var predicates = new List<JoinPredicate>();
        if (expr is null)
        {
            return predicates;
        }

        foreach (var conjunct in FlattenAnd(expr))
        {
            if (conjunct is BooleanComparisonExpression cmp
                && TryMapComparisonOperator(cmp.ComparisonType, out var op)
                && TryResolveColumnRef(cmp.FirstExpression, tablesByAlias, out var firstAlias, out var firstCol)
                && TryResolveColumnRef(cmp.SecondExpression, tablesByAlias, out var secondAlias, out var secondCol)
                && !string.Equals(firstAlias, secondAlias, StringComparison.OrdinalIgnoreCase))
            {
                if (rightAliases.Contains(firstAlias) && leftAliases.Contains(secondAlias))
                {
                    predicates.Add(new JoinPredicate(secondCol, firstCol, FlipOperator(op)));
                }
                else
                {
                    predicates.Add(new JoinPredicate(firstCol, secondCol, op));
                }
            }
        }

        return predicates;
    }

    private static void CollectReferencedColumns(
        QuerySpecification spec,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> columnsByAlias,
        ref bool hasWildcard)
    {
        if (spec.SelectElements.OfType<SelectStarExpression>().Any())
        {
            hasWildcard = true;
        }

        var collector = new ColumnCollector(tablesByAlias, columnsByAlias);
        spec.Accept(collector);
    }

    private static ILogicalOp PopulateRequiredColumns(
        ILogicalOp op,
        Dictionary<string, CatalogTable> tablesByAlias,
        Dictionary<string, HashSet<string>> columnsByAlias,
        bool hasWildcard)
    {
        return op switch
        {
            LogGet get => get with
            {
                RequiredColumns = hasWildcard || !columnsByAlias.TryGetValue(get.Alias, out var cols) || cols.Count == 0
                    ? get.Table.Columns.Select(c => c.Name).ToList()
                    : cols.ToList(),
            },
            LogJoin join => join with
            {
                Left = PopulateRequiredColumns(join.Left, tablesByAlias, columnsByAlias, hasWildcard),
                Right = PopulateRequiredColumns(join.Right, tablesByAlias, columnsByAlias, hasWildcard),
            },
            LogUnionAll unionAll => unionAll with
            {
                Left = PopulateRequiredColumns(unionAll.Left, tablesByAlias, columnsByAlias, hasWildcard),
                Right = PopulateRequiredColumns(unionAll.Right, tablesByAlias, columnsByAlias, hasWildcard),
            },
            _ => op,
        };
    }

    private static ILogicalOp ApplyWhereClause(
        ILogicalOp root,
        BooleanExpression whereExpr,
        Dictionary<string, CatalogTable> tablesByAlias,
        ExpansionContext ctx)
    {
        var conjuncts = FlattenAnd(whereExpr);
        var pushedByAlias = new Dictionary<string, List<IFilterPredicate>>(StringComparer.OrdinalIgnoreCase);
        var residual = new List<IFilterPredicate>();
        var semiJoins = new List<(ILogicalOp Right, JoinKind Kind, List<JoinPredicate> Preds)>();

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

            var (pred, aliases) = TranslatePredicate(conjunct, tablesByAlias);
            if (aliases.Count == 1)
            {
                var alias = aliases.First();
                if (!pushedByAlias.TryGetValue(alias, out var list))
                {
                    list = [];
                    pushedByAlias[alias] = list;
                }

                list.Add(pred);
            }
            else
            {
                residual.Add(pred);
            }
        }

        var current = PushPredicatesToGets(root, pushedByAlias);
        foreach (var (right, kind, preds) in semiJoins)
        {
            current = new LogJoin(current, right, kind, preds);
        }

        if (residual.Count > 0)
        {
            var combined = residual.Count == 1 ? residual[0] : new AndFilterPredicate(residual);
            current = new LogSelect(current, combined);
        }

        return current;
    }

    private static bool TryTranslateSubqueryConjunct(
        BooleanExpression expr,
        Dictionary<string, CatalogTable> outerTables,
        ExpansionContext ctx,
        out (ILogicalOp Right, JoinKind Kind, List<JoinPredicate> Preds) result)
    {
        result = default;

        if (expr is BooleanNotExpression { Expression: ExistsPredicate notExists })
        {
            return TryBuildExistsSemiJoin(notExists, isAnti: true, outerTables, ctx, out result);
        }

        if (expr is ExistsPredicate exists)
        {
            return TryBuildExistsSemiJoin(exists, isAnti: false, outerTables, ctx, out result);
        }

        if (expr is InPredicate { Subquery: not null } inPred
            && TryResolveColumnRef(inPred.Expression, outerTables, out _, out var leftCol))
        {
            var rightOp = BuildQueryExpression(inPred.Subquery.QueryExpression, ctx.Deeper());
            var rightCol = ExtractFirstSelectColumnName(inPred.Subquery.QueryExpression) ?? leftCol;
            var kind = inPred.NotDefined ? JoinKind.LeftAntiSemi : JoinKind.LeftSemi;
            result = (rightOp, kind, [new JoinPredicate(leftCol, rightCol, ComparisonOperator.Equal)]);
            return true;
        }

        return false;
    }

    private static bool TryBuildExistsSemiJoin(
        ExistsPredicate exists,
        bool isAnti,
        Dictionary<string, CatalogTable> outerTables,
        ExpansionContext ctx,
        out (ILogicalOp Right, JoinKind Kind, List<JoinPredicate> Preds) result)
    {
        var rightOp = BuildQueryExpression(exists.Subquery.QueryExpression, ctx.Deeper());
        var preds = new List<JoinPredicate>();

        if (exists.Subquery.QueryExpression is QuerySpecification subSpec
            && subSpec.WhereClause?.SearchCondition is { } subWhere)
        {
            foreach (var conjunct in FlattenAnd(subWhere))
            {
                if (conjunct is BooleanComparisonExpression cmp
                    && TryMapComparisonOperator(cmp.ComparisonType, out var op)
                    && TryExtractCrossScopeJoinPredicate(cmp, op, outerTables, out var jp))
                {
                    preds.Add(jp);
                }
            }
        }

        result = (rightOp, isAnti ? JoinKind.LeftAntiSemi : JoinKind.LeftSemi, preds);
        return true;
    }

    private static bool TryExtractCrossScopeJoinPredicate(
        BooleanComparisonExpression cmp,
        ComparisonOperator op,
        Dictionary<string, CatalogTable> outerTables,
        out JoinPredicate predicate)
    {
        predicate = null!;
        if (cmp.FirstExpression is not ColumnReferenceExpression { MultiPartIdentifier.Identifiers.Count: > 0 } first
            || cmp.SecondExpression is not ColumnReferenceExpression { MultiPartIdentifier.Identifiers.Count: > 0 } second)
        {
            return false;
        }

        var firstIsOuter = TryResolveColumnRef(first, outerTables, out _, out var firstCol);
        var secondIsOuter = TryResolveColumnRef(second, outerTables, out _, out var secondCol);

        if (firstIsOuter && !secondIsOuter)
        {
            predicate = new JoinPredicate(firstCol, second.MultiPartIdentifier.Identifiers[^1].Value, op);
            return true;
        }

        if (!firstIsOuter && secondIsOuter)
        {
            predicate = new JoinPredicate(secondCol, first.MultiPartIdentifier.Identifiers[^1].Value, FlipOperator(op));
            return true;
        }

        return false;
    }

    private static string? ExtractFirstSelectColumnName(QueryExpression queryExpr)
    {
        if (queryExpr is QuerySpecification spec
            && spec.SelectElements.FirstOrDefault() is SelectScalarExpression { Expression: ColumnReferenceExpression { MultiPartIdentifier.Identifiers.Count: > 0 } colRef })
        {
            return colRef.MultiPartIdentifier.Identifiers[^1].Value;
        }

        return null;
    }

    private static ILogicalOp PushPredicatesToGets(
        ILogicalOp op,
        Dictionary<string, List<IFilterPredicate>> pushedByAlias)
    {
        return op switch
        {
            LogGet get when pushedByAlias.TryGetValue(get.Alias, out var preds) && preds.Count > 0
                => new LogSelect(get, preds.Count == 1 ? preds[0] : new AndFilterPredicate(preds)),
            LogJoin join => join with
            {
                Left = PushPredicatesToGets(join.Left, pushedByAlias),
                Right = PushPredicatesToGets(join.Right, pushedByAlias),
            },
            _ => op,
        };
    }

    internal static IFilterPredicate? ParseFilterDefinition(string filterDefinition, CatalogTable table)
    {
        if (string.IsNullOrWhiteSpace(filterDefinition))
        {
            return null;
        }

        var parsed = SqlScriptParser.ParseText("filter.sql", $"SELECT 1 FROM {table.QualifiedName} WHERE {filterDefinition};");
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
            [table.Name] = table,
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
                var combined = bin.BinaryExpressionType == BooleanBinaryExpressionType.And
                    ? (IFilterPredicate)new AndFilterPredicate([leftPred, rightPred])
                    : new OrFilterPredicate([leftPred, rightPred]);
                return (combined, aliases);

            case BooleanComparisonExpression cmp:
                return TranslateComparison(cmp, tablesByAlias);

            case BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between } btw:
                return TranslateBetween(btw, tablesByAlias);

            case InPredicate inPred:
                return TranslateInPredicate(inPred, tablesByAlias);

            case BooleanIsNullExpression isNull:
                if (TryResolveColumnRef(isNull.Expression, tablesByAlias, out var nullAlias, out var nullCol))
                {
                    aliases.Add(nullAlias);
                    return (new ColumnNullPredicate(nullCol, isNull.IsNot), aliases);
                }

                return (new OpaqueFilterPredicate(), aliases);

            case LikePredicate likePred:
                if (TryResolveColumnRef(likePred.FirstExpression, tablesByAlias, out var likeAlias, out var likeCol))
                {
                    aliases.Add(likeAlias);
                    var pattern = likePred.SecondExpression is StringLiteral lit ? lit.Value : null;
                    return (new ColumnLikePredicate(likeCol, pattern, pattern is null), aliases);
                }

                return (new OpaqueFilterPredicate(CardinalityConstants.SelectivityLike), aliases);

            default:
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
            return (new OpaqueFilterPredicate(), aliases);
        }

        if (TryResolveColumnRef(cmp.FirstExpression, tablesByAlias, out var alias, out var col))
        {
            aliases.Add(alias);
            var (value, isUnknown) = ExtractConstantOrVariable(cmp.SecondExpression);
            return (new ColumnComparisonPredicate(col, op, value, isUnknown), aliases);
        }

        if (TryResolveColumnRef(cmp.SecondExpression, tablesByAlias, out alias, out col))
        {
            aliases.Add(alias);
            var (value, isUnknown) = ExtractConstantOrVariable(cmp.FirstExpression);
            return (new ColumnComparisonPredicate(col, FlipOperator(op), value, isUnknown), aliases);
        }

        return (new OpaqueFilterPredicate(), aliases);
    }

    private static (IFilterPredicate Predicate, HashSet<string> Aliases) TranslateBetween(
        BooleanTernaryExpression btw,
        Dictionary<string, CatalogTable> tablesByAlias)
    {
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!TryResolveColumnRef(btw.FirstExpression, tablesByAlias, out var alias, out var col))
        {
            return (new OpaqueFilterPredicate(), aliases);
        }

        aliases.Add(alias);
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
            return (new OpaqueFilterPredicate(), aliases);
        }

        aliases.Add(alias);
        var values = new List<object?>();
        var hasUnknown = false;
        foreach (var item in inPred.Values)
        {
            var (val, unknown) = ExtractConstantOrVariable(item);
            values.Add(val);
            hasUnknown |= unknown;
        }

        return (new ColumnInListPredicate(col, values, hasUnknown), aliases);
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
                when ExtractConstantOrVariable(neg.Expression) is ({ } inner, false) && inner is long l => (-l, false),
            _ => (null, true),
        };
    }

    private static ILogicalOp ApplyGroupByIfPresent(
        ILogicalOp op,
        QuerySpecification spec,
        Dictionary<string, CatalogTable> tablesByAlias)
    {
        var hasAggregates = spec.SelectElements
            .OfType<SelectScalarExpression>()
            .Any(s => ContainsAggregateCall(s.Expression));

        if (spec.GroupByClause is null && !hasAggregates)
        {
            return op;
        }

        var groupCols = new List<string>();
        if (spec.GroupByClause is not null)
        {
            foreach (var grouping in spec.GroupByClause.GroupingSpecifications)
            {
                if (grouping is ExpressionGroupingSpecification exprSpec
                    && TryResolveColumnRef(exprSpec.Expression, tablesByAlias, out _, out var col))
                {
                    groupCols.Add(col);
                }
                else
                {
                    return new LogUnmodeled("Unsupported GROUP BY specification.");
                }
            }
        }

        return new LogGroupBy(op, groupCols, hasAggregates);
    }

    private static bool ContainsAggregateCall(ScalarExpression expr) =>
        expr is FunctionCall fc && AggregateFunctions.Names.Contains(fc.FunctionName.Value);

    private static ILogicalOp ApplyOrderByAndTop(ILogicalOp op, QuerySpecification spec)
    {
        var current = op;
        var orderKeys = ExtractOrderByKeys(spec.OrderByClause);
        if (orderKeys.Count > 0)
        {
            current = new LogSort(current, orderKeys);
        }

        if (spec.TopRowFilter is { } topFilter)
        {
            var (constVal, isVar) = ExtractConstantOrVariable(topFilter.Expression);
            long? constantCount = !isVar && constVal is not null ? Convert.ToInt64(constVal, CultureInfo.InvariantCulture) : null;
            double? percent = topFilter.Percent && constVal is not null ? Convert.ToDouble(constVal, CultureInfo.InvariantCulture) : null;
            if (topFilter.Percent)
            {
                constantCount = null;
            }

            current = new LogTop(current, constantCount, percent, null, isVar);
        }

        return current;
    }

    private static List<SortKey> ExtractOrderByKeys(OrderByClause? orderByClause)
    {
        var keys = new List<SortKey>();
        if (orderByClause is not { OrderByElements.Count: > 0 })
        {
            return keys;
        }

        foreach (var elem in orderByClause.OrderByElements)
        {
            if (elem.Expression is ColumnReferenceExpression { MultiPartIdentifier.Count: > 0 } colRef)
            {
                var colName = colRef.MultiPartIdentifier.Identifiers[^1].Value;
                keys.Add(new SortKey(colName, elem.SortOrder == SortOrder.Descending));
            }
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

        return parts.Count >= 2
            ? TryResolveQualifiedColumn(parts[^2].Value, resolvedCol, tablesByAlias, out alias)
            : TryResolveUnqualifiedColumn(resolvedCol, tablesByAlias, out alias);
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
                op = ComparisonOperator.LessThanOrEqual;
                return true;
            case BooleanComparisonType.GreaterThan:
                op = ComparisonOperator.GreaterThan;
                return true;
            case BooleanComparisonType.GreaterThanOrEqualTo:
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
