using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Common;

public static class ConstantCondition
{
    public static bool? Evaluate(BooleanExpression condition)
    {
        condition = AstUnwrap.Boolean(condition);

        if (condition is not BooleanComparisonExpression comparison
            || AstUnwrap.Scalar(comparison.FirstExpression) is not IntegerLiteral { Value: var left }
            || AstUnwrap.Scalar(comparison.SecondExpression) is not IntegerLiteral { Value: var right }
            || !decimal.TryParse(left, System.Globalization.CultureInfo.InvariantCulture, out var leftValue)
            || !decimal.TryParse(right, System.Globalization.CultureInfo.InvariantCulture, out var rightValue))
        {
            return null;
        }

        return comparison.ComparisonType switch
        {
            BooleanComparisonType.Equals => leftValue == rightValue,
            BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation => leftValue != rightValue,
            BooleanComparisonType.LessThan => leftValue < rightValue,
            BooleanComparisonType.LessThanOrEqualTo => leftValue <= rightValue,
            BooleanComparisonType.GreaterThan => leftValue > rightValue,
            BooleanComparisonType.GreaterThanOrEqualTo => leftValue >= rightValue,
            _ => null,
        };
    }
}
