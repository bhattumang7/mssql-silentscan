using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal static class IntegerDivisionDetector
{
    public static BinaryExpression? Detect(ScalarExpression parameter, bool targetHoldsFraction, Func<ScalarExpression, SqlType?> typeOf) =>
        targetHoldsFraction
            ? Divisions(parameter).FirstOrDefault(division => DividesIntegers(division, typeOf))
            : null;

    public static bool RoundsUpBeforeDividing(BinaryExpression division) =>
        Unwrapped(division.FirstExpression) is BinaryExpression { BinaryExpressionType: BinaryExpressionType.Subtract, SecondExpression: IntegerLiteral { Value: "1" } } minusOne
        && Unwrapped(minusOne.FirstExpression) is BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add } sum
        && (SameText(sum.SecondExpression, division.SecondExpression) || SameText(sum.FirstExpression, division.SecondExpression))
        || Unwrapped(division.FirstExpression) is BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add } offset
        && IsOneLessThan(offset.SecondExpression, division.SecondExpression);

    private static bool IsOneLessThan(ScalarExpression addend, ScalarExpression divisor) =>
        (Unwrapped(addend), Unwrapped(divisor)) switch
        {
            (IntegerLiteral less, IntegerLiteral whole) => long.TryParse(less.Value, System.Globalization.CultureInfo.InvariantCulture, out var low)
                && long.TryParse(whole.Value, System.Globalization.CultureInfo.InvariantCulture, out var high)
                && low == high - 1,
            (BinaryExpression { BinaryExpressionType: BinaryExpressionType.Subtract, SecondExpression: IntegerLiteral { Value: "1" } } minus, var other) => SameText(minus.FirstExpression, other),
            _ => false,
        };

    private static ScalarExpression Unwrapped(ScalarExpression expression) =>
        expression is ParenthesisExpression parenthesis ? Unwrapped(parenthesis.Expression) : expression;

    private static bool SameText(ScalarExpression left, ScalarExpression right) =>
        string.Equals(Text(Unwrapped(left)), Text(Unwrapped(right)), StringComparison.OrdinalIgnoreCase);

    private static string Text(TSqlFragment fragment) => GlobalReadAfterResetDetector.TextOf(fragment, fragment);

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
