using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Ir.Normalization;

public sealed class BoundJoinPredicateTerms(Normalizer normalizer, object arena) : IJoinPredicateTerms<BoundExpression>
{
    private const byte ComparisonCoercibility = 5;

    public bool TryComparison(BoundExpression predicate, out int kind, out BoundExpression left, out BoundExpression right)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        if (predicate.Operator is not BoundComparison { Kind: var found }
            || (found != JoinComparisonKinds.Equal && found != JoinComparisonKinds.NullSafeEqual))
        {
            kind = 0;
            left = predicate;
            right = predicate;
            return false;
        }

        kind = found;
        left = predicate.Children[0]!;
        right = predicate.Children[1]!;
        return true;
    }

    public ColRefId? ColumnOf(BoundExpression side)
    {
        ArgumentNullException.ThrowIfNull(side);
        return side.Operator is IdentifierOperator identifier && identifier.Value.Kind != ValueReferenceKind.Variable
            ? normalizer.Columns.Of(identifier.Value)
            : null;
    }

    public ColRefSet UsedColumns(BoundExpression expression) => normalizer.UsedColumns(expression);

    public bool BlocksComparand(BoundExpression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        return expression.Operator is ConstantOperator or IdentifierOperator
            ? false
            : throw new NotSupportedException("the scalar property that bars a compared expression from a class");
    }

    public bool Matches(BoundExpression first, BoundExpression second) =>
        ReferenceEquals(first, second)
            ? true
            : throw new NotSupportedException("matching two compared expressions");

    public BoundExpression Identifier(ColRefId column)
    {
        var reference = normalizer.Columns.ReferenceOf(column) as TableColumnValueReference
            ?? throw new NotSupportedException("an identifier of a computed column");
        return new BoundExpression(new IdentifierOperator(arena, reference.Type, 0, reference));
    }

    public BoundExpression Comparison(int kind, ColRefId column, BoundExpression comparand)
    {
        ArgumentNullException.ThrowIfNull(comparand);
        var comparison = new BoundComparison(arena, kind);
        var identifier = Identifier(column);
        if (kind == JoinComparisonKinds.Equal)
        {
            var nullable = ((identifier.Operator.Type.Flags & comparand.Operator.Type.Flags) & 1) == 0;
            comparison.SetType(TypeInfoConstruction.Create(TdsTypeCode.Bit, nullable));
        }

        return new BoundExpression(comparison, identifier, comparand);
    }

    public BoundExpression Conjunction(IReadOnlyList<BoundExpression> predicates)
    {
        ArgumentNullException.ThrowIfNull(predicates);
        if (predicates.Count > 1)
        {
            throw new NotSupportedException("folding a rebuilt conjunction");
        }

        return predicates.Count == 1
            ? predicates[0]
            : new BoundExpression(new BoundConstant(
                arena,
                TypeInfoConstruction.Create(TdsTypeCode.Bit, false),
                new RuleConstant(false, false, 1),
                ComparisonCoercibility));
    }
}
