using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Optimizer.Algebrizer;

public static class UnarySignPrecedence
{
    public static ScalarExpression Apply(BinaryExpression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (!BindsTighterThanSign(expression.BinaryExpressionType))
        {
            return expression;
        }

        var left = expression.FirstExpression is BinaryExpression nested ? Apply(nested) : expression.FirstExpression;
        if (IsSign(left, out var leading))
        {
            return Signed(leading, Apply(Join(expression.BinaryExpressionType, leading.Expression, expression.SecondExpression)));
        }

        if (left is BinaryExpression chain && BindsTighterThanSign(chain.BinaryExpressionType) && IsSign(chain.SecondExpression, out var inner))
        {
            var operand = Apply(Join(expression.BinaryExpressionType, inner.Expression, expression.SecondExpression));
            return Join(chain.BinaryExpressionType, chain.FirstExpression, Signed(inner, operand));
        }

        return ReferenceEquals(left, expression.FirstExpression) ? expression : Join(expression.BinaryExpressionType, left, expression.SecondExpression);
    }

    private static bool BindsTighterThanSign(BinaryExpressionType type) =>
        type is BinaryExpressionType.Multiply or BinaryExpressionType.Divide or BinaryExpressionType.Modulo;

    private static bool IsSign(ScalarExpression expression, out UnaryExpression sign)
    {
        sign = expression as UnaryExpression ?? new UnaryExpression();
        return expression is UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative or UnaryExpressionType.Positive };
    }

    private static BinaryExpression Join(BinaryExpressionType type, ScalarExpression first, ScalarExpression second) =>
        new() { BinaryExpressionType = type, FirstExpression = first, SecondExpression = second };

    private static UnaryExpression Signed(UnaryExpression sign, ScalarExpression operand) =>
        new() { UnaryExpressionType = sign.UnaryExpressionType, Expression = operand };
}
