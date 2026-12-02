using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Predicates.Normalization;
using SilentScan.Core.TypeInference;
using static SilentScan.Core.Predicates.Normalization.NumericLiteralFolding;

namespace SilentScan.Core.Predicates;

internal static class JoinedColumnRanges
{
    private const decimal FloatTolerance = 0.000000000001m;

    private const decimal RealTolerance = 0.000001m;

    internal readonly record struct JoinedColumn(string Qualifier, string Column, SqlType? Type);

    public static bool CannotMatch(IReadOnlyList<BooleanExpression> conjuncts, JoinedColumn first, JoinedColumn second)
    {
        var firstConstraints = ConstraintsOn(conjuncts, first);
        var secondConstraints = ConstraintsOn(conjuncts, second);
        return ComparedValueRanges.CannotMatch(firstConstraints, first.Type, secondConstraints, second.Type)
            ?? CannotMatchUnresolved(firstConstraints, first.Type, secondConstraints, second.Type);
    }

    private static bool CannotMatchUnresolved(
        IReadOnlyList<NumericConstraint> first, SqlType? firstType, IReadOnlyList<NumericConstraint> second, SqlType? secondType)
    {
        if (firstType is not null && secondType is not null && firstType.IsDateTimeFamily != secondType.IsDateTimeFamily)
        {
            return false;
        }

        if (IsVariant(firstType) != IsVariant(secondType) && !IsExactNumber(firstType) && !IsExactNumber(secondType))
        {
            return false;
        }

        var tolerance = ToleranceOf(firstType, secondType);
        return UnresolvedRange(first, firstType, tolerance).Intersect(UnresolvedRange(second, secondType, tolerance)).IsEmpty;
    }

    private static NumericValueRangeSet UnresolvedRange(IReadOnlyList<NumericConstraint> constraints, SqlType? type, decimal tolerance) =>
        constraints
            .Where(constraint => IsExactNumber(type) || IsApproximate(type) || IsIntegerSpelling(constraint.Literal))
            .Aggregate(
                NumericValueRangeSet.Universal,
                (range, constraint) => range.Intersect(ComparedValueRanges.WithinRelativeTolerance(constraint, tolerance)));

    private static decimal ToleranceOf(SqlType? first, SqlType? second)
    {
        if (first is null || second is null || first.Category == SqlTypeCategory.Real || second.Category == SqlTypeCategory.Real)
        {
            return RealTolerance;
        }

        return IsApproximate(first) || IsApproximate(second) ? FloatTolerance : 0;
    }

    private static bool IsVariant(SqlType? type) => type?.Category == SqlTypeCategory.SqlVariant;

    private static bool IsApproximate(SqlType? type) => type?.Category is SqlTypeCategory.Real or SqlTypeCategory.Float;

    private static bool IsExactNumber(SqlType? type) =>
        type is { Category: SqlTypeCategory.Bit } || type is { IsNumericFamily: true } && !IsApproximate(type);

    private static List<NumericConstraint> ConstraintsOn(IReadOnlyList<BooleanExpression> conjuncts, JoinedColumn column)
    {
        var constraints = new List<NumericConstraint>();

        void Add(CmpOp op, ScalarExpression literal)
        {
            if (TryGetNumericLiteral(literal) is { } value)
            {
                constraints.Add(new NumericConstraint(op, value, literal));
            }
        }

        foreach (var conjunct in conjuncts)
        {
            if (conjunct is BooleanComparisonExpression comparison
                && CmpOpHelper.ToCmpOp(comparison.ComparisonType) is { } op
                && ComparedWith(comparison, op, column) is var (literal, effectiveOp))
            {
                Add(effectiveOp, literal);
            }
            else if (conjunct is BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between } between
                && IsReferenceTo(between.FirstExpression, column))
            {
                Add(CmpOp.Ge, between.SecondExpression);
                Add(CmpOp.Le, between.ThirdExpression);
            }
        }

        return constraints;
    }

    private static (ScalarExpression Other, CmpOp Op)? ComparedWith(BooleanComparisonExpression comparison, CmpOp op, JoinedColumn column)
    {
        if (IsReferenceTo(comparison.FirstExpression, column))
        {
            return (comparison.SecondExpression, op);
        }

        return IsReferenceTo(comparison.SecondExpression, column) ? (comparison.FirstExpression, CmpOpHelper.Flip(op)) : null;
    }

    private static bool IsReferenceTo(ScalarExpression expression, JoinedColumn column) =>
        expression is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: { Count: >= 2 } ids }
        && string.Equals(ids[^2].Value, column.Qualifier, StringComparison.OrdinalIgnoreCase)
        && string.Equals(ids[^1].Value, column.Column, StringComparison.OrdinalIgnoreCase);
}
