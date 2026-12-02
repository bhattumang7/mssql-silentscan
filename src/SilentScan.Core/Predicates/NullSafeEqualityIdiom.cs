using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Predicates;

internal static class NullSafeEqualityIdiom
{
    public static bool TryMatch(BooleanExpression expression, StringComparer identifierComparer, out ScalarExpression first, out ScalarExpression second)
    {
        first = second = null!;
        if (Unwrap(expression) is not BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or } disjunction)
        {
            return false;
        }

        foreach (var (equality, nullTests) in new[]
        {
            (disjunction.FirstExpression, disjunction.SecondExpression),
            (disjunction.SecondExpression, disjunction.FirstExpression),
        })
        {
            if (Unwrap(equality) is BooleanComparisonExpression
                {
                    ComparisonType: BooleanComparisonType.Equals,
                    FirstExpression: ColumnReferenceExpression { Collation: null } left,
                    SecondExpression: ColumnReferenceExpression { Collation: null } right,
                }
                && BothColumnsTestedForNull(nullTests, left, right, identifierComparer))
            {
                first = left;
                second = right;
                return true;
            }
        }

        return false;
    }

    private static bool BothColumnsTestedForNull(
        BooleanExpression expression, ColumnReferenceExpression left, ColumnReferenceExpression right, StringComparer identifierComparer)
    {
        if (Unwrap(expression) is not BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } conjunction
            || NullTestedColumn(conjunction.FirstExpression) is not { } tested
            || NullTestedColumn(conjunction.SecondExpression) is not { } otherTested)
        {
            return false;
        }

        var leftName = NameOf(left);
        var rightName = NameOf(right);
        return (identifierComparer.Equals(tested, leftName) && identifierComparer.Equals(otherTested, rightName))
            || (identifierComparer.Equals(tested, rightName) && identifierComparer.Equals(otherTested, leftName));
    }

    private static string? NullTestedColumn(BooleanExpression expression) =>
        Unwrap(expression) is BooleanIsNullExpression { IsNot: false, Expression: ColumnReferenceExpression { Collation: null } column }
            ? NameOf(column)
            : null;

    private static string NameOf(ColumnReferenceExpression column) =>
        string.Join('.', column.MultiPartIdentifier.Identifiers.Select(i => i.Value));

    private static BooleanExpression Unwrap(BooleanExpression expression)
    {
        while (expression is BooleanParenthesisExpression parenthesis)
        {
            expression = parenthesis.Expression;
        }

        return expression;
    }
}
