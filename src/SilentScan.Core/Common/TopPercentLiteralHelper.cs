using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Common;

internal static class TopPercentLiteralHelper
{
    private readonly record struct Folded(decimal Value, bool IsInteger);

    public static bool IsHundredPercentLiteral(ScalarExpression expression) =>
        Unwrap(expression) is Literal and (IntegerLiteral or NumericLiteral or RealLiteral) and { Value: var text }
            ? double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent) && percent.Equals(100d)
            : Fold(expression) is { Value: 100m };

    public static bool ReturnsAtMostOneRow(TopRowFilter? topRowFilter) =>
        topRowFilter is { Percent: false, WithTies: false } filter && Unwrap(filter.Expression) is IntegerLiteral { Value: "1" };

    private static Folded? Fold(ScalarExpression expression) => expression switch
    {
        ParenthesisExpression parenthesis => Fold(parenthesis.Expression),
        IntegerLiteral integer when decimal.TryParse(integer.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) => new Folded(value, true),
        NumericLiteral numeric when decimal.TryParse(numeric.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) => new Folded(value, false),
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Positive } unary => Fold(unary.Expression),
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative } unary => Fold(unary.Expression) is { } operand ? operand with { Value = -operand.Value } : null,
        BinaryExpression binary when Fold(binary.FirstExpression) is { } left && Fold(binary.SecondExpression) is { } right => Combine(binary.BinaryExpressionType, left, right),
        _ => null,
    };

    private static Folded? Combine(BinaryExpressionType type, Folded left, Folded right)
    {
        var integer = left.IsInteger && right.IsInteger;
        return type switch
        {
            BinaryExpressionType.Add => new Folded(left.Value + right.Value, integer),
            BinaryExpressionType.Subtract => new Folded(left.Value - right.Value, integer),
            BinaryExpressionType.Multiply => new Folded(left.Value * right.Value, integer),
            BinaryExpressionType.Divide when integer && right.Value != 0 => new Folded(decimal.Truncate(left.Value / right.Value), true),
            _ => null,
        };
    }

    private static ScalarExpression Unwrap(ScalarExpression expression) =>
        expression is ParenthesisExpression parenthesis ? Unwrap(parenthesis.Expression) : expression;
}
