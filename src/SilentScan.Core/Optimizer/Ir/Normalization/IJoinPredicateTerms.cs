namespace SilentScan.Core.Optimizer.Ir.Normalization;

public interface IJoinPredicateTerms<TExpression>
    where TExpression : class
{
    bool TryComparison(TExpression predicate, out int kind, out TExpression left, out TExpression right);

    ColRefId? ColumnOf(TExpression side);

    ColRefSet UsedColumns(TExpression expression);

    bool BlocksComparand(TExpression expression);

    bool Matches(TExpression first, TExpression second);

    TExpression Identifier(ColRefId column);

    TExpression Comparison(int kind, ColRefId column, TExpression comparand);
}
