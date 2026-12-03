using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal readonly record struct ColumnTarget(string Column, SqlType? Type);

internal interface IFilterColumnResolver
{
    ColumnTarget? Resolve(ColumnReferenceExpression column);

    bool MayReference(ColumnReferenceExpression column);
}

internal sealed class FilteredIndexConstraintBuilder(IFilterColumnResolver columns)
{
    public ConjunctConstraint Convert(BooleanExpression expression) => expression switch
    {
        BooleanParenthesisExpression parenthesized => Convert(parenthesized.Expression),
        BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } and =>
            Combine(Convert(and.FirstExpression), Convert(and.SecondExpression), isAnd: true),
        BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or } or =>
            Combine(Convert(or.FirstExpression), Convert(or.SecondExpression), isAnd: false),
        BooleanComparisonExpression comparison => Comparison(comparison),
        BooleanIsNullExpression isNull => IsNull(isNull),
        InPredicate inList => InList(inList),
        BooleanTernaryExpression ternary => Between(ternary),
        LikePredicate like => Like(like),
        _ => Unmodelled(expression),
    };

    private static ConjunctConstraint Combine(ConjunctConstraint first, ConjunctConstraint second, bool isAnd)
    {
        if (first.Kind == ConjunctKind.Opaque || second.Kind == ConjunctKind.Opaque)
        {
            return ConjunctConstraint.Opaque;
        }

        if (first.Kind == ConjunctKind.Nothing || second.Kind == ConjunctKind.Nothing)
        {
            return isAnd ? Informative(first, second) : ConjunctConstraint.Nothing;
        }

        if (first.Kind == ConjunctKind.Multi || second.Kind == ConjunctKind.Multi
            || !string.Equals(first.Column, second.Column, StringComparison.OrdinalIgnoreCase))
        {
            return ConjunctConstraint.Multi;
        }

        var set = isAnd ? first.Set!.IntersectWith(second.Set!) : first.Set!.UnionWith(second.Set!);
        return set is null ? ConjunctConstraint.Opaque : ConjunctConstraint.On(first.Column!, set);
    }

    private static ConjunctConstraint Informative(ConjunctConstraint first, ConjunctConstraint second) =>
        first.Kind == ConjunctKind.Nothing ? second : first;

    private static BooleanComparisonType Reverse(BooleanComparisonType type) => type switch
    {
        BooleanComparisonType.GreaterThan => BooleanComparisonType.LessThan,
        BooleanComparisonType.LessThan => BooleanComparisonType.GreaterThan,
        BooleanComparisonType.GreaterThanOrEqualTo => BooleanComparisonType.LessThanOrEqualTo,
        BooleanComparisonType.LessThanOrEqualTo => BooleanComparisonType.GreaterThanOrEqualTo,
        _ => type,
    };

    private static ValueSet? Range(BooleanComparisonType type, IFilterValue value) => type switch
    {
        BooleanComparisonType.Equals => ValueSet.Point(value),
        BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation => ValueSet.Except(value),
        BooleanComparisonType.LessThan => ValueSet.Below(value, closed: false),
        BooleanComparisonType.LessThanOrEqualTo => ValueSet.Below(value, closed: true),
        BooleanComparisonType.GreaterThan => ValueSet.Above(value, closed: false),
        BooleanComparisonType.GreaterThanOrEqualTo => ValueSet.Above(value, closed: true),
        _ => null,
    };

    private ColumnTarget? Column(ScalarExpression expression) =>
        FilteredIndexLiterals.Unwrap(expression) is ColumnReferenceExpression reference ? columns.Resolve(reference) : null;

    private ConjunctConstraint Comparison(BooleanComparisonExpression comparison)
    {
        var left = Column(comparison.FirstExpression);
        var right = Column(comparison.SecondExpression);
        if ((left is null) == (right is null))
        {
            return Unmodelled(comparison);
        }

        return left is { } target
            ? Operand(target, comparison.ComparisonType, comparison.SecondExpression, comparison)
            : Operand(right!.Value, Reverse(comparison.ComparisonType), comparison.FirstExpression, comparison);
    }

    private ConjunctConstraint Operand(ColumnTarget target, BooleanComparisonType type, ScalarExpression operand, BooleanExpression whole)
    {
        if (FilteredIndexLiterals.Unwrap(operand) is VariableReference)
        {
            return ConjunctConstraint.On(target.Column, ColumnSet.ParameterValue);
        }

        var literal = FilteredIndexLiterals.Evaluate(operand, target.Type);
        if (literal.Outcome == LiteralOutcome.ConvertedColumn)
        {
            return ConjunctConstraint.On(target.Column, ColumnSet.NotNull);
        }

        return literal is { Outcome: LiteralOutcome.Value, Value: { } value } && Range(type, value) is { } values
            ? ConjunctConstraint.On(target.Column, new ColumnSet(false, values))
            : Unmodelled(whole);
    }

    private ConjunctConstraint IsNull(BooleanIsNullExpression isNull)
    {
        if (Column(isNull.Expression) is not { } target)
        {
            return Unmodelled(isNull);
        }

        var set = isNull.IsNot ? ColumnSet.NotNull : ColumnSet.NullOnly;
        return ConjunctConstraint.On(target.Column, set);
    }

    private ConjunctConstraint InList(InPredicate inList)
    {
        if (inList.Subquery is not null || Column(inList.Expression) is not { } target)
        {
            return Unmodelled(inList);
        }

        var accumulated = inList.NotDefined ? ColumnSet.NotNull : new ColumnSet(false, ValueSet.Empty);
        foreach (var element in inList.Values)
        {
            var next = ListElement(target, element, inList.NotDefined);
            var combined = next is null ? null : Accumulate(accumulated, next, inList.NotDefined);
            if (combined is null)
            {
                return ConjunctConstraint.Opaque;
            }

            accumulated = combined;
        }

        return ConjunctConstraint.On(target.Column, accumulated);
    }

    private static ColumnSet? Accumulate(ColumnSet accumulated, ColumnSet next, bool negated) =>
        negated ? accumulated.IntersectWith(next) : accumulated.UnionWith(next);

    private static ColumnSet? ListElement(ColumnTarget target, ScalarExpression element, bool negated)
    {
        if (FilteredIndexLiterals.Unwrap(element) is VariableReference)
        {
            return ColumnSet.ParameterValue;
        }

        var literal = FilteredIndexLiterals.Evaluate(element, target.Type);
        if (literal.Outcome == LiteralOutcome.ConvertedColumn)
        {
            return ColumnSet.NotNull;
        }

        if (literal is not { Outcome: LiteralOutcome.Value, Value: { } value })
        {
            return null;
        }

        return new ColumnSet(false, negated ? ValueSet.Except(value) : ValueSet.Point(value));
    }

    private ConjunctConstraint Between(BooleanTernaryExpression ternary)
    {
        if (ternary.TernaryExpressionType is not (BooleanTernaryExpressionType.Between or BooleanTernaryExpressionType.NotBetween)
            || Column(ternary.FirstExpression) is not { } target)
        {
            return Unmodelled(ternary);
        }

        var low = BoundOperand(target, ternary.SecondExpression);
        var high = BoundOperand(target, ternary.ThirdExpression);
        if (low is null || high is null)
        {
            return ConjunctConstraint.Opaque;
        }

        if (low.Value.Variable || high.Value.Variable)
        {
            return ConjunctConstraint.On(target.Column, ColumnSet.ParameterValue);
        }

        if (low.Value.Value is null || high.Value.Value is null)
        {
            return ConjunctConstraint.On(target.Column, ColumnSet.NotNull);
        }

        var inside = ValueSet.Above(low.Value.Value, closed: true).IntersectWith(ValueSet.Below(high.Value.Value, closed: true));
        var set = ternary.TernaryExpressionType == BooleanTernaryExpressionType.Between
            ? inside
            : ValueSet.Below(low.Value.Value, closed: false).UnionWith(ValueSet.Above(high.Value.Value, closed: false));
        return set is null ? ConjunctConstraint.Opaque : ConjunctConstraint.On(target.Column, new ColumnSet(false, set));
    }

    private static (bool Variable, IFilterValue? Value)? BoundOperand(ColumnTarget target, ScalarExpression operand)
    {
        if (FilteredIndexLiterals.Unwrap(operand) is VariableReference)
        {
            return (true, null);
        }

        var literal = FilteredIndexLiterals.Evaluate(operand, target.Type);
        return literal.Outcome switch
        {
            LiteralOutcome.Value => (false, literal.Value),
            LiteralOutcome.ConvertedColumn => (false, null),
            _ => null,
        };
    }

    private ConjunctConstraint Like(LikePredicate like) =>
        like.EscapeExpression is null
        && Column(like.FirstExpression) is { } target
        && FilteredIndexLiterals.Unwrap(like.SecondExpression) is VariableReference
            ? ConjunctConstraint.On(target.Column, ColumnSet.ParameterValue)
            : Unmodelled(like);

    private ConjunctConstraint Unmodelled(TSqlFragment fragment)
    {
        var visitor = new MentionVisitor(columns);
        fragment.Accept(visitor);
        return visitor.Found ? ConjunctConstraint.Opaque : ConjunctConstraint.Nothing;
    }

    private sealed class MentionVisitor(IFilterColumnResolver columns) : TSqlFragmentVisitor
    {
        private int _subqueryDepth;

        public bool Found { get; private set; }

        public override void ExplicitVisit(QuerySpecification node)
        {
            _subqueryDepth++;
            base.ExplicitVisit(node);
            _subqueryDepth--;
        }

        public override void ExplicitVisit(ColumnReferenceExpression node)
        {
            var mentions = _subqueryDepth > 0 ? columns.MayReference(node) : columns.Resolve(node) is not null;
            Found = Found || mentions;
        }
    }
}
