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

    public static bool ContainsNonInlineableScalarUdf(ScalarOp expr, DatabaseCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(catalog);

        switch (expr)
        {
            case ScaIntrinsic fn:
                if (catalog.TryGetScalarUdfInfo(fn.FunctionName, out var udfInfo) && udfInfo is not null && udfInfo.EngineIsInlineable == false)
                {
                    return true;
                }

                return fn.Arguments.Any(a => ContainsNonInlineableScalarUdf(a, catalog));

            case ScaLogical log:
                return log.Children.Any(c => ContainsNonInlineableScalarUdf(c, catalog));

            case ScaComp cmp:
                return ContainsNonInlineableScalarUdf(cmp.Left, catalog) || ContainsNonInlineableScalarUdf(cmp.Right, catalog);

            case ScaConvert cv:
                return ContainsNonInlineableScalarUdf(cv.Child, catalog);

            case ScaCase cs:
                return (cs.Else is not null && ContainsNonInlineableScalarUdf(cs.Else, catalog))
                    || cs.Branches.Any(b => ContainsNonInlineableScalarUdf(b.When, catalog) || ContainsNonInlineableScalarUdf(b.Then, catalog));

            default:
                return false;
        }
    }

    public static bool TreeContainsNonInlineableScalarUdf(RelOp op, DatabaseCatalog catalog) => op switch
    {
        RelSelect sel => ContainsNonInlineableScalarUdf(sel.Predicate, catalog) || TreeContainsNonInlineableScalarUdf(sel.Child, catalog),
        RelProject proj => proj.Assignments.Any(a => ContainsNonInlineableScalarUdf(a.Expression, catalog)) || TreeContainsNonInlineableScalarUdf(proj.Child, catalog),
        RelJoin join => (join.ResidualPredicate is not null && ContainsNonInlineableScalarUdf(join.ResidualPredicate, catalog))
            || TreeContainsNonInlineableScalarUdf(join.Left, catalog)
            || TreeContainsNonInlineableScalarUdf(join.Right, catalog),
        RelGroupBy gb => TreeContainsNonInlineableScalarUdf(gb.Child, catalog),
        RelSort sort => TreeContainsNonInlineableScalarUdf(sort.Child, catalog),
        RelSequenceProject seq => TreeContainsNonInlineableScalarUdf(seq.Child, catalog),
        RelTop top => TreeContainsNonInlineableScalarUdf(top.Child, catalog),
        RelUnionAll union => TreeContainsNonInlineableScalarUdf(union.Left, catalog) || TreeContainsNonInlineableScalarUdf(union.Right, catalog),
        _ => false,
    };
}
