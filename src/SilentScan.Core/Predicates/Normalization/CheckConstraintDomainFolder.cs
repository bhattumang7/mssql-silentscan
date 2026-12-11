using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Predicates.Normalization;

internal static class CheckConstraintDomainFolder
{
    public static NumericValueRangeSet? TryBuildRangeSet(BooleanExpression node, string columnName, StringComparer comparer) => node switch
    {
        BooleanParenthesisExpression paren => TryBuildRangeSet(paren.Expression, columnName, comparer),

        BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } and =>
            Combine(TryBuildRangeSet(and.FirstExpression, columnName, comparer), TryBuildRangeSet(and.SecondExpression, columnName, comparer), static (a, b) => a.Intersect(b)),

        BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or } or_ =>
            Combine(TryBuildRangeSet(or_.FirstExpression, columnName, comparer), TryBuildRangeSet(or_.SecondExpression, columnName, comparer), static (a, b) => a.Union(b)),

        BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between } between => TryBetweenRangeSet(between, columnName, comparer),

        BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.NotBetween } notBetween =>
            TryBetweenRangeSet(notBetween, columnName, comparer)?.ComplementNonNull(),

        BooleanNotExpression not => TryBuildRangeSet(not.Expression, columnName, comparer)?.ComplementNonNull(),

        InPredicate inPred => TryInRangeSet(inPred, columnName, comparer),

        BooleanComparisonExpression cmp => TryFoldLeaf(cmp, columnName, comparer),

        _ => null,
    };

    public static NumericValueRangeSet? TryBetweenRangeSet(BooleanTernaryExpression between, string columnName, StringComparer comparer)
    {
        if (!IsColumnReference(between.FirstExpression, columnName, comparer))
        {
            return null;
        }

        if (TryGetNumericLiteral(between.SecondExpression) is not { } lower || TryGetNumericLiteral(between.ThirdExpression) is not { } upper)
        {
            return null;
        }

        return NumericValueRangeSet.ForGreaterThanOrEqual(lower).Intersect(NumericValueRangeSet.ForLessThanOrEqual(upper));
    }

    private static NumericValueRangeSet? TryInRangeSet(InPredicate inPred, string columnName, StringComparer comparer)
    {
        if (inPred.Subquery is not null || inPred.Values.Count == 0 || !IsColumnReference(inPred.Expression, columnName, comparer))
        {
            return null;
        }

        var values = new List<decimal>(inPred.Values.Count);
        foreach (var valueExpr in inPred.Values)
        {
            if (TryGetNumericLiteral(valueExpr) is not { } value)
            {
                return null;
            }

            values.Add(value);
        }

        if (!inPred.NotDefined)
        {
            var union = NumericValueRangeSet.ForEquals(values[0]);
            for (var i = 1; i < values.Count; i++)
            {
                union = union.Union(NumericValueRangeSet.ForEquals(values[i]));
            }

            return union;
        }

        var intersection = NumericValueRangeSet.ForNotEquals(values[0]);
        for (var i = 1; i < values.Count; i++)
        {
            intersection = intersection.Intersect(NumericValueRangeSet.ForNotEquals(values[i]));
        }

        return intersection;
    }

    private static NumericValueRangeSet? Combine(NumericValueRangeSet? left, NumericValueRangeSet? right, Func<NumericValueRangeSet, NumericValueRangeSet, NumericValueRangeSet> combine) =>
        left is null || right is null ? null : combine(left, right);

    private static NumericValueRangeSet? TryFoldLeaf(BooleanComparisonExpression cmp, string columnName, StringComparer comparer)
    {
        if (IsColumnReference(cmp.FirstExpression, columnName, comparer))
        {
            return TryRangeSet(cmp.ComparisonType, cmp.SecondExpression, literalOnRight: true);
        }

        if (IsColumnReference(cmp.SecondExpression, columnName, comparer))
        {
            return TryRangeSet(cmp.ComparisonType, cmp.FirstExpression, literalOnRight: false);
        }

        return null;
    }

    public static NumericValueRangeSet? TryRangeSet(BooleanComparisonType comparisonType, ScalarExpression literalExpression, bool literalOnRight)
    {
        var op = CmpOpHelper.ToCmpOp(comparisonType);
        if (op is null)
        {
            return null;
        }

        var literal = TryGetNumericLiteral(literalExpression);
        if (literal is null)
        {
            return null;
        }

        var effectiveOp = literalOnRight ? op.Value : CmpOpHelper.Flip(op.Value);
        return NumericLiteralFolding.ToRangeSet(effectiveOp, literal.Value);
    }

    public static bool IsColumnReference(ScalarExpression expression, string columnName, StringComparer comparer)
    {
        while (expression is ParenthesisExpression parenthesis)
        {
            expression = parenthesis.Expression;
        }

        return expression is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: { Count: > 0 } identifiers }
            && comparer.Equals(identifiers[^1].Value, columnName);
    }

    public static decimal? TryGetNumericLiteral(ScalarExpression expression) =>
        NumericLiteralFolding.TryGetNumericLiteral(expression, skipParentheses: true);
}
