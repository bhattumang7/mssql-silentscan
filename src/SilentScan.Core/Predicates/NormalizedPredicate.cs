using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Predicates;

internal abstract record NormalizedPredicate
{
    internal sealed record Comparison(BooleanComparisonType Operator, ScalarExpression First, ScalarExpression Second) : NormalizedPredicate;

    internal sealed record NullTest(ScalarExpression Operand, bool IsNot) : NormalizedPredicate;

    internal sealed record Conjunction(IReadOnlyList<NormalizedPredicate> Operands) : NormalizedPredicate;

    internal sealed record Disjunction(IReadOnlyList<NormalizedPredicate> Operands) : NormalizedPredicate;

    internal sealed record Unmatched : NormalizedPredicate;

    public static NormalizedPredicate From(BooleanExpression expression, bool negated = false) => expression switch
    {
        BooleanParenthesisExpression parenthesized => From(parenthesized.Expression, negated),
        BooleanNotExpression not => From(not.Expression, !negated),
        BooleanBinaryExpression binary => Combine(binary, negated),
        BooleanComparisonExpression comparison => FromComparison(comparison, negated),
        BooleanIsNullExpression isNull => new NullTest(isNull.Expression, isNull.IsNot != negated),
        _ => new Unmatched(),
    };

    public static bool Equivalent(NormalizedPredicate a, NormalizedPredicate b, Func<ScalarExpression, ScalarExpression, bool> scalarsEqual) => (a, b) switch
    {
        (Comparison x, Comparison y) => x.Operator == y.Operator
            && (scalarsEqual(x.First, y.First) && scalarsEqual(x.Second, y.Second)
                || x.Operator == BooleanComparisonType.Equals && scalarsEqual(x.First, y.Second) && scalarsEqual(x.Second, y.First)),
        (NullTest x, NullTest y) => x.IsNot == y.IsNot && scalarsEqual(x.Operand, y.Operand),
        (Conjunction x, Conjunction y) => SameOperandsInAnyOrder(x.Operands, y.Operands, scalarsEqual),
        (Disjunction x, Disjunction y) => x.Operands.Count == y.Operands.Count
            && x.Operands.Zip(y.Operands, (left, right) => Equivalent(left, right, scalarsEqual)).All(equal => equal),
        _ => false,
    };

    private static NormalizedPredicate Combine(BooleanBinaryExpression binary, bool negated)
    {
        var conjunction = (binary.BinaryExpressionType == BooleanBinaryExpressionType.And) != negated;
        List<NormalizedPredicate> operands = [];
        foreach (var child in new[] { From(binary.FirstExpression, negated), From(binary.SecondExpression, negated) })
        {
            switch (child)
            {
                case Conjunction nested when conjunction:
                    operands.AddRange(nested.Operands);
                    break;
                case Disjunction nested when !conjunction:
                    operands.AddRange(nested.Operands);
                    break;
                default:
                    operands.Add(child);
                    break;
            }
        }

        return conjunction ? new Conjunction(operands) : new Disjunction(operands);
    }

    private static NormalizedPredicate FromComparison(BooleanComparisonExpression comparison, bool negated)
    {
        var comparisonOperator = Canonical(comparison.ComparisonType);
        if (negated)
        {
            if (Opposite(comparisonOperator) is not { } opposite)
            {
                return new Unmatched();
            }

            comparisonOperator = opposite;
        }

        return new Comparison(comparisonOperator, comparison.FirstExpression, comparison.SecondExpression);
    }

    private static BooleanComparisonType Canonical(BooleanComparisonType type) => type switch
    {
        BooleanComparisonType.NotEqualToExclamation => BooleanComparisonType.NotEqualToBrackets,
        BooleanComparisonType.NotLessThan => BooleanComparisonType.GreaterThanOrEqualTo,
        BooleanComparisonType.NotGreaterThan => BooleanComparisonType.LessThanOrEqualTo,
        _ => type,
    };

    private static BooleanComparisonType? Opposite(BooleanComparisonType type) => type switch
    {
        BooleanComparisonType.Equals => BooleanComparisonType.NotEqualToBrackets,
        BooleanComparisonType.NotEqualToBrackets => BooleanComparisonType.Equals,
        BooleanComparisonType.LessThan => BooleanComparisonType.GreaterThanOrEqualTo,
        BooleanComparisonType.GreaterThanOrEqualTo => BooleanComparisonType.LessThan,
        BooleanComparisonType.GreaterThan => BooleanComparisonType.LessThanOrEqualTo,
        BooleanComparisonType.LessThanOrEqualTo => BooleanComparisonType.GreaterThan,
        _ => null,
    };

    private static bool SameOperandsInAnyOrder(
        IReadOnlyList<NormalizedPredicate> left, IReadOnlyList<NormalizedPredicate> right, Func<ScalarExpression, ScalarExpression, bool> scalarsEqual)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        var taken = new bool[right.Count];
        foreach (var operand in left)
        {
            var match = Enumerable.Range(0, right.Count).FirstOrDefault(i => !taken[i] && Equivalent(operand, right[i], scalarsEqual), -1);
            if (match < 0)
            {
                return false;
            }

            taken[match] = true;
        }

        return true;
    }
}
