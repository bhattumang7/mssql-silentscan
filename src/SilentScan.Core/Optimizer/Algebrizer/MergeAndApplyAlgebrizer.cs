using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Algebrizer;

public static class MergeAndApplyAlgebrizer
{
    public static RelOp BindMerge(MergeStatement merge, DatabaseCatalog catalog, ColRefTable colRefs)
    {
        ArgumentNullException.ThrowIfNull(merge);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(colRefs);

        var ctx = new SqlAlgebrizer.AlgebrizerContext(catalog, merge);
        return BindMerge(merge, ctx);
    }

    internal static RelOp BindMerge(MergeStatement merge, SqlAlgebrizer.AlgebrizerContext ctx)
    {
        ArgumentNullException.ThrowIfNull(merge);
        ArgumentNullException.ThrowIfNull(ctx);

        var spec = merge.MergeSpecification;
        if (spec?.Target is null || spec.TableReference is null)
        {
            return new RelUnmodeled("MERGE specification is incomplete.");
        }

        var savedCtes = new Dictionary<string, CommonTableExpression>(ctx.Ctes, StringComparer.OrdinalIgnoreCase);
        if (merge.WithCtesAndXmlNamespaces?.CommonTableExpressions is { Count: > 0 } ctes)
        {
            foreach (var cte in ctes)
            {
                ctx.Ctes[cte.ExpressionName.Value] = cte;
            }
        }

        try
        {
            var outerScope = new SqlAlgebrizer.BindScope();
            var targetOp = SqlAlgebrizer.BindTableReference(spec.Target, ctx, outerScope, out var rawTargetScope);
            var targetScope = rawTargetScope;
            if (spec.TableAlias is { Value: var targetAlias })
            {
                targetScope = new SqlAlgebrizer.BindScope(rawTargetScope.Parent);
                foreach (var (colName, colRef) in rawTargetScope.AllAliasColumns())
                {
                    targetScope.AddColumn(targetAlias, colName, colRef);
                }
            }

            var sourceOp = SqlAlgebrizer.BindTableReference(spec.TableReference, ctx, outerScope, out var sourceScope);

            var localScope = new SqlAlgebrizer.BindScope(outerScope.Parent);
            localScope.MergeFrom(targetScope);
            localScope.MergeFrom(sourceScope);

            var hasNotMatchedByTarget = spec.ActionClauses.Any(a => a.Condition == MergeCondition.NotMatchedByTarget || a.Condition == MergeCondition.NotMatched);
            var hasNotMatchedBySource = spec.ActionClauses.Any(a => a.Condition == MergeCondition.NotMatchedBySource);
            var joinKind = (hasNotMatchedByTarget, hasNotMatchedBySource) switch
            {
                (true, true) => JoinKind.FullOuter,
                (true, false) => JoinKind.RightOuter,
                (false, true) => JoinKind.LeftOuter,
                _ => JoinKind.Inner,
            };

            var joinPreds = new List<JoinColPredicate>();
            var residualList = new List<ScalarOp>();
            if (spec.SearchCondition is not null)
            {
                var boundCond = SqlAlgebrizer.BindScalar(spec.SearchCondition, ctx, localScope);
                SqlAlgebrizer.SplitJoinCondition(boundCond, targetScope, sourceScope, joinPreds, residualList);
            }

            var residual = SqlAlgebrizer.CombineAnd(residualList);
            ctx.ColRefs.MergeProbes = new MergeProbeSides(
                ColRefSet.From(targetScope.AllAliasColumns().Select(static column => column.ColRef)),
                ColRefSet.From(sourceScope.AllAliasColumns().Select(static column => column.ColRef)),
                hasNotMatchedByTarget,
                hasNotMatchedBySource);
            return new RelJoin(
                targetOp,
                sourceOp,
                joinKind,
                EquatableList.From(joinPreds),
                residual);
        }
        finally
        {
            ctx.Ctes.Clear();
            foreach (var (name, cte) in savedCtes)
            {
                ctx.Ctes[name] = cte;
            }
        }
    }

    public static bool ContainsNonInlineableScalarUdf(ScalarOp expr, DatabaseCatalog catalog) =>
        ContainsScalarUdf(expr, catalog, info => info.EngineIsInlineable == false);

    public static bool ContainsClrScalarUdfWithDataAccess(ScalarOp expr, DatabaseCatalog catalog) =>
        ContainsScalarUdf(expr, catalog, IsClrWithDataAccess);

    public static bool TreeContainsNonInlineableScalarUdf(RelOp op, DatabaseCatalog catalog) =>
        TreeContainsScalarUdf(op, catalog, info => info.EngineIsInlineable == false);

    public static bool TreeContainsClrScalarUdfWithDataAccess(RelOp op, DatabaseCatalog catalog) =>
        TreeContainsScalarUdf(op, catalog, IsClrWithDataAccess);

    private static bool IsClrWithDataAccess(ScalarUdfInfo info) =>
        info is { Kind: ScalarUdfKind.Clr, ClrDataAccess: true };

    private static bool ContainsScalarUdf(ScalarOp expr, DatabaseCatalog catalog, Func<ScalarUdfInfo, bool> matches)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(catalog);

        switch (expr)
        {
            case ScaIntrinsic fn:
                if (catalog.TryGetScalarUdfInfo(fn.FunctionName, out var udfInfo) && udfInfo is not null && matches(udfInfo))
                {
                    return true;
                }

                return fn.Arguments.Any(a => ContainsScalarUdf(a, catalog, matches));

            case ScaLogical log:
                return log.Children.Any(c => ContainsScalarUdf(c, catalog, matches));

            case ScaComp cmp:
                return ContainsScalarUdf(cmp.Left, catalog, matches) || ContainsScalarUdf(cmp.Right, catalog, matches);

            case ScaConvert cv:
                return ContainsScalarUdf(cv.Child, catalog, matches);

            case ScaCase cs:
                return (cs.Else is not null && ContainsScalarUdf(cs.Else, catalog, matches))
                    || cs.Branches.Any(b => ContainsScalarUdf(b.When, catalog, matches) || ContainsScalarUdf(b.Then, catalog, matches));

            default:
                return false;
        }
    }

    private static bool TreeContainsScalarUdf(RelOp op, DatabaseCatalog catalog, Func<ScalarUdfInfo, bool> matches) => op switch
    {
        RelSelect sel => ContainsScalarUdf(sel.Predicate, catalog, matches) || TreeContainsScalarUdf(sel.Child, catalog, matches),
        RelProject proj => proj.Assignments.Any(a => ContainsScalarUdf(a.Expression, catalog, matches)) || TreeContainsScalarUdf(proj.Child, catalog, matches),
        RelJoin join => (join.ResidualPredicate is not null && ContainsScalarUdf(join.ResidualPredicate, catalog, matches))
            || TreeContainsScalarUdf(join.Left, catalog, matches)
            || TreeContainsScalarUdf(join.Right, catalog, matches),
        RelGroupBy gb => TreeContainsScalarUdf(gb.Child, catalog, matches),
        RelSort sort => TreeContainsScalarUdf(sort.Child, catalog, matches),
        RelSequenceProject seq => TreeContainsScalarUdf(seq.Child, catalog, matches),
        RelTop top => TreeContainsScalarUdf(top.Child, catalog, matches),
        RelUnionAll union => TreeContainsScalarUdf(union.Left, catalog, matches) || TreeContainsScalarUdf(union.Right, catalog, matches),
        _ => false,
    };
}
