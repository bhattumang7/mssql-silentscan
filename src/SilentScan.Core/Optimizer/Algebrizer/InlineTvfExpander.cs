using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Optimizer.Algebrizer;

internal static class InlineTvfExpander
{
    public static bool TryExpand(
        SchemaObjectFunctionTableReference tvf,
        string tvfName,
        string alias,
        SqlAlgebrizer.AlgebrizerContext ctx,
        SqlAlgebrizer.BindScope outerScope,
        out RelOp expandedOp,
        out SqlAlgebrizer.BindScope localScope)
    {
        expandedOp = null!;
        localScope = null!;

        if (ctx.ActiveViews.Contains(tvfName)
            || ctx.Depth >= SqlAlgebrizer.MaxExpansionDepth
            || !ctx.Catalog.TryGetTableValuedFunctionDefinitionText(tvfName, out var tvfSql))
        {
            return false;
        }

        var parsed = SqlScriptParser.ParseCatalogText(ctx.Catalog, tvfName, tvfSql);
        if (parsed.HasErrors
            || parsed.Fragment is not TSqlScript
            {
                Batches:
                [
                    {
                        Statements:
                        [
                            CreateFunctionStatement
                            {
                                ReturnType: SelectFunctionReturnType { SelectStatement: { } returnSelect }
                            } createFn
                        ]
                    }
                ]
            })
        {
            return false;
        }

        var paramBindings = new Dictionary<string, ScalarOp>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < createFn.Parameters.Count && i < tvf.Parameters.Count; i++)
        {
            var paramName = createFn.Parameters[i].VariableName.Value;
            var boundArg = SqlAlgebrizer.BindScalar(tvf.Parameters[i], ctx, outerScope);
            paramBindings[paramName] = boundArg;
        }

        ctx.ActiveViews.Add(tvfName);
        ctx.Depth++;
        ctx.PushParamBindings(paramBindings);
        try
        {
            expandedOp = SqlAlgebrizer.BindWithCtes(
                returnSelect.WithCtesAndXmlNamespaces,
                returnSelect.QueryExpression,
                ctx,
                outerScope,
                out var tvfScope);

            localScope = new SqlAlgebrizer.BindScope(outerScope.Parent);
            foreach (var (colName, colRef) in tvfScope.AllAliasColumns())
            {
                localScope.AddColumn(alias, colName, colRef);
            }

            return true;
        }
        finally
        {
            ctx.PopParamBindings();
            ctx.Depth--;
            ctx.ActiveViews.Remove(tvfName);
        }
    }
}
