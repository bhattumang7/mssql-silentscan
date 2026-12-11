using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Predicates;

internal static class NullRejection
{
    public static IEnumerable<ColumnReferenceExpression> Columns(BooleanExpression conjunct) =>
        Operands(conjunct).Select(SilentScan.Core.Common.AstUnwrap.Scalar).OfType<ColumnReferenceExpression>();

    public static IEnumerable<BooleanExpression?> PreservedInnerJoinConditions(FromClause? fromClause) =>
        fromClause is null ? [] : fromClause.TableReferences.SelectMany(PreservedInnerJoinConditions);

    private static IEnumerable<BooleanExpression?> PreservedInnerJoinConditions(TableReference reference) =>
        reference switch
        {
            QualifiedJoin { QualifiedJoinType: QualifiedJoinType.Inner } join =>
                [join.SearchCondition, .. PreservedInnerJoinConditions(join.FirstTableReference), .. PreservedInnerJoinConditions(join.SecondTableReference)],
            QualifiedJoin { QualifiedJoinType: QualifiedJoinType.LeftOuter } join => PreservedInnerJoinConditions(join.FirstTableReference),
            QualifiedJoin { QualifiedJoinType: QualifiedJoinType.RightOuter } join => PreservedInnerJoinConditions(join.SecondTableReference),
            _ => [],
        };

    private static IEnumerable<ScalarExpression> Operands(BooleanExpression conjunct) =>
        conjunct switch
        {
            BooleanIsNullExpression { IsNot: true } isNotNull => [isNotNull.Expression],
            BooleanComparisonExpression comparison when comparison.ComparisonType is not (BooleanComparisonType.IsDistinctFrom or BooleanComparisonType.IsNotDistinctFrom) =>
                [comparison.FirstExpression, comparison.SecondExpression],
            DistinctPredicate distinct => DistinctRejectedOperands(distinct),
            BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between } between =>
                [between.FirstExpression, between.SecondExpression, between.ThirdExpression],
            BooleanTernaryExpression ternary => [ternary.FirstExpression],
            InPredicate { Subquery: null } list => [list.Expression],
            InPredicate { NotDefined: false } membership => [membership.Expression],
            LikePredicate like => [like.FirstExpression, like.SecondExpression],
            _ => [],
        };

    private static IEnumerable<ScalarExpression> DistinctRejectedOperands(DistinctPredicate distinct)
    {
        if (distinct.IsNot)
        {
            if (IsNonNullLiteral(distinct.SecondExpression))
            {
                return [distinct.FirstExpression];
            }

            if (IsNonNullLiteral(distinct.FirstExpression))
            {
                return [distinct.SecondExpression];
            }

            return [];
        }

        if (SilentScan.Core.Common.AstUnwrap.Scalar(distinct.SecondExpression) is NullLiteral)
        {
            return [distinct.FirstExpression];
        }

        if (SilentScan.Core.Common.AstUnwrap.Scalar(distinct.FirstExpression) is NullLiteral)
        {
            return [distinct.SecondExpression];
        }

        return [];
    }

    private static bool IsNonNullLiteral(ScalarExpression expression) =>
        SilentScan.Core.Common.AstUnwrap.Scalar(expression) is Literal and not NullLiteral;
}
