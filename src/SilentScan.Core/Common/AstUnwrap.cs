using System.Diagnostics.CodeAnalysis;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Common;

public static class AstUnwrap
{
    [return: NotNullIfNotNull(nameof(expression))]
    public static ScalarExpression? Scalar(ScalarExpression? expression)
    {
        while (expression is ParenthesisExpression parenthesized)
        {
            expression = parenthesized.Expression;
        }

        return expression;
    }

    [return: NotNullIfNotNull(nameof(expression))]
    public static BooleanExpression? Boolean(BooleanExpression? expression)
    {
        while (expression is BooleanParenthesisExpression parenthesized)
        {
            expression = parenthesized.Expression;
        }

        return expression;
    }

    [return: NotNullIfNotNull(nameof(query))]
    public static QueryExpression? Query(QueryExpression? query)
    {
        while (query is QueryParenthesisExpression parenthesized)
        {
            query = parenthesized.QueryExpression;
        }

        return query;
    }
}
