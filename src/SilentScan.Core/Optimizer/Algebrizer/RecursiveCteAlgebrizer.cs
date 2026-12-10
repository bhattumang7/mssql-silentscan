using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Algebrizer;

internal static class RecursiveCteAlgebrizer
{
    public static bool IsSelfReferential(CommonTableExpression cte)
    {
        var cteName = cte.ExpressionName.Value;
        if (cte.QueryExpression is not BinaryQueryExpression { BinaryQueryExpressionType: BinaryQueryExpressionType.Union, All: true } bin)
        {
            return false;
        }

        var finder = new SelfReferenceFinder(cteName);
        bin.SecondQueryExpression.Accept(finder);
        return finder.Found;
    }

    public static RelOp BindRecursiveCte(
        CommonTableExpression cte,
        string alias,
        SqlAlgebrizer.AlgebrizerContext ctx,
        SqlAlgebrizer.BindScope outerScope,
        out SqlAlgebrizer.BindScope localScope)
    {
        var cteName = cte.ExpressionName.Value;
        var anchorExprs = new List<QueryExpression>();
        var recursiveExprs = new List<QueryExpression>();
        SplitMembers(cte.QueryExpression, cteName, anchorExprs, recursiveExprs);

        if (anchorExprs.Count == 0)
        {
            localScope = new SqlAlgebrizer.BindScope(outerScope.Parent);
            return new RelUnmodeled($"Recursive CTE '{cteName}' has no anchor member.");
        }

        var anchorOp = SqlAlgebrizer.BindQueryExpression(anchorExprs[0], ctx, outerScope, out var anchorScope);
        var anchorCols = anchorScope.AllAliasColumns();
        for (var i = 1; i < anchorExprs.Count; i++)
        {
            var nextAnchor = SqlAlgebrizer.BindQueryExpression(anchorExprs[i], ctx, outerScope, out var nextScope);
            var nextCols = nextScope.AllAliasColumns();
            (anchorOp, anchorCols) = BuildUnionAll(anchorOp, nextAnchor, anchorCols, nextCols, ctx);
        }

        var spoolCols = new List<ColRefId>(anchorCols.Count);
        var spoolNames = new List<string>(anchorCols.Count);
        localScope = new SqlAlgebrizer.BindScope(outerScope.Parent);

        for (var i = 0; i < anchorCols.Count; i++)
        {
            var colName = cte.Columns is { Count: > 0 } && i < cte.Columns.Count
                ? cte.Columns[i].Value
                : anchorCols[i].ColName;
            var meta = ctx.ColRefs.Get(anchorCols[i].ColRef);
            var spoolCol = ctx.ColRefs.AllocateComputed(colName, meta.Type, meta.IsNullable);
            spoolCols.Add(spoolCol);
            spoolNames.Add(colName);
            localScope.AddColumn(alias, colName, spoolCol);
        }

        ctx.ActiveRecursiveCtes[cteName] = new SqlAlgebrizer.RecursiveCteInfo(cteName, spoolCols, spoolNames);
        try
        {
            RelOp combined = anchorOp;
            var combinedCols = anchorCols;

            foreach (var recExpr in recursiveExprs)
            {
                var recOp = SqlAlgebrizer.BindQueryExpression(recExpr, ctx, outerScope, out var recScope);
                var recCols = recScope.AllAliasColumns();
                (combined, combinedCols) = BuildUnionAll(combined, recOp, combinedCols, recCols, ctx);
            }

            var finalMaps = new List<UnionColumnMap>(Math.Min(spoolCols.Count, combinedCols.Count));
            for (var i = 0; i < spoolCols.Count && i < combinedCols.Count; i++)
            {
                if (combined is RelUnionAll existingUnion && i < existingUnion.ColumnMappings.Count)
                {
                    var m = existingUnion.ColumnMappings[i];
                    finalMaps.Add(m with { OutputCol = spoolCols[i] });
                }
            }

            if (combined is RelUnionAll ua && finalMaps.Count == spoolCols.Count)
            {
                combined = ua with { ColumnMappings = EquatableList.From(finalMaps) };
            }

            return new RelSpool(combined, cteName, IsRecursive: true, EquatableList.From(spoolCols));
        }
        finally
        {
            ctx.ActiveRecursiveCtes.Remove(cteName);
        }
    }

    private static (RelOp UnionOp, List<(string ColName, ColRefId ColRef)> Cols) BuildUnionAll(
        RelOp left,
        RelOp right,
        List<(string ColName, ColRefId ColRef)> leftCols,
        List<(string ColName, ColRefId ColRef)> rightCols,
        SqlAlgebrizer.AlgebrizerContext ctx)
    {
        var count = Math.Min(leftCols.Count, rightCols.Count);
        var maps = new List<UnionColumnMap>(count);
        var outCols = new List<(string ColName, ColRefId ColRef)>(count);

        for (var i = 0; i < count; i++)
        {
            var lMeta = ctx.ColRefs.Get(leftCols[i].ColRef);
            var rMeta = ctx.ColRefs.Get(rightCols[i].ColRef);
            var outCol = ctx.ColRefs.AllocateComputed(
                leftCols[i].ColName,
                lMeta.Type ?? rMeta.Type,
                lMeta.IsNullable || rMeta.IsNullable);
            maps.Add(new UnionColumnMap(outCol, leftCols[i].ColRef, rightCols[i].ColRef));
            outCols.Add((leftCols[i].ColName, outCol));
        }

        return (new RelUnionAll(left, right, EquatableList.From(maps)), outCols);
    }

    private static void SplitMembers(
        QueryExpression expr,
        string cteName,
        List<QueryExpression> anchors,
        List<QueryExpression> recursives)
    {
        if (expr is BinaryQueryExpression { BinaryQueryExpressionType: BinaryQueryExpressionType.Union, All: true } bin)
        {
            SplitMembers(bin.FirstQueryExpression, cteName, anchors, recursives);
            SplitMembers(bin.SecondQueryExpression, cteName, anchors, recursives);
            return;
        }

        var finder = new SelfReferenceFinder(cteName);
        expr.Accept(finder);
        if (finder.Found)
        {
            recursives.Add(expr);
        }
        else
        {
            anchors.Add(expr);
        }
    }

    private sealed class SelfReferenceFinder(string cteName) : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void Visit(NamedTableReference node)
        {
            if (node.SchemaObject.SchemaIdentifier is null
                && string.Equals(node.SchemaObject.BaseIdentifier.Value, cteName, StringComparison.OrdinalIgnoreCase))
            {
                Found = true;
            }

            base.Visit(node);
        }
    }
}
