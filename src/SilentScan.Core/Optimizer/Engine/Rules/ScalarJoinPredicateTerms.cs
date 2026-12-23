using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Optimizer.Ir.Normalization;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class ScalarJoinPredicateTerms : IJoinPredicateTerms<ScalarOp>
{
    public static readonly ScalarJoinPredicateTerms Instance = new();

    public bool TryComparison(ScalarOp predicate, out int kind, out ScalarOp left, out ScalarOp right)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        if (predicate is not ScaComp { Operator: ComparisonOperator.Equal } comparison)
        {
            kind = 0;
            left = predicate;
            right = predicate;
            return false;
        }

        kind = comparison.IsNullSafe ? JoinComparisonKinds.NullSafeEqual : JoinComparisonKinds.Equal;
        left = comparison.Left;
        right = comparison.Right;
        return true;
    }

    public ColRefId? ColumnOf(ScalarOp side) => side is ScaColRef column ? column.ColRef : null;

    public ColRefSet UsedColumns(ScalarOp expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        return expression.UsedColRefs();
    }

    public bool BlocksComparand(ScalarOp expression) => expression switch
    {
        ScaConst or ScaParam or ScaColRef => false,
        ScaConvert convert => BlocksComparand(convert.Child),
        ScaArithmetic arithmetic => BlocksComparand(arithmetic.Left) || BlocksComparand(arithmetic.Right),
        _ => true,
    };

    public bool Matches(ScalarOp first, ScalarOp second) => Equals(first, second);

    public ScalarOp Identifier(ColRefId column) => new ScaColRef(column);

    public ScalarOp Comparison(int kind, ColRefId column, ScalarOp comparand) =>
        new ScaComp(ComparisonOperator.Equal, new ScaColRef(column), comparand, kind == JoinComparisonKinds.NullSafeEqual);
}
