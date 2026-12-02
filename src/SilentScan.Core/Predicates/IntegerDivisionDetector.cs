using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal static class IntegerDivisionDetector
{
    public static BinaryExpression? Detect(ScalarExpression parameter, bool targetHoldsFraction, Func<ScalarExpression, SqlType?> typeOf) =>
        targetHoldsFraction
            ? Divisions(parameter).FirstOrDefault(division => DividesIntegers(division, typeOf))
            : null;

    private static IEnumerable<BinaryExpression> Divisions(ScalarExpression expression)
    {
        switch (expression)
        {
            case ParenthesisExpression parenthesis:
                return Divisions(parenthesis.Expression);
            case UnaryExpression unary:
                return Divisions(unary.Expression);
            case BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add or BinaryExpressionType.Subtract or BinaryExpressionType.Multiply or BinaryExpressionType.Divide } binary:
                var inner = Divisions(binary.FirstExpression).Concat(Divisions(binary.SecondExpression));
                return binary.BinaryExpressionType == BinaryExpressionType.Divide ? inner.Prepend(binary) : inner;
            default:
                return [];
        }
    }

    private static bool DividesIntegers(BinaryExpression division, Func<ScalarExpression, SqlType?> typeOf) =>
        division.BinaryExpressionType == BinaryExpressionType.Divide
        && !(division.FirstExpression is Literal && division.SecondExpression is Literal)
        && IsInteger(typeOf(division.FirstExpression))
        && IsInteger(typeOf(division.SecondExpression));

    private static bool IsInteger(SqlType? type) =>
        type is { Category: SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt };
}
