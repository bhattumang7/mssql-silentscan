using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Algebrizer;

internal static class RecompileNullTestFold
{
    private const string Arena = "recompile";

    private const byte ConstantCoercibility = 5;

    public static RelOp Apply(RelOp op, ColRefTable colTable) => op switch
    {
        RelSelect select => Folded(select with { Child = Apply(select.Child, colTable) }, colTable),
        RelProject project => project with { Child = Apply(project.Child, colTable) },
        RelJoin join => join with { Left = Apply(join.Left, colTable), Right = Apply(join.Right, colTable) },
        RelGroupBy group => group with { Child = Apply(group.Child, colTable) },
        RelSort sort => sort with { Child = Apply(sort.Child, colTable) },
        RelSequenceProject sequence => sequence with { Child = Apply(sequence.Child, colTable) },
        RelTop top => top with { Child = Apply(top.Child, colTable) },
        RelUnionAll union => union with { Left = Apply(union.Left, colTable), Right = Apply(union.Right, colTable) },
        RelSpool spool => spool with { Child = Apply(spool.Child, colTable) },
        _ => op,
    };

    private static RelOp Folded(RelSelect select, ColRefTable colTable)
    {
        if (select.Child is not (RelJoin or RelSelect { Child: RelJoin }))
        {
            return select;
        }

        var properties = LogicalPropertyDeriver.Derive(select.Child, colTable);
        var input = new FoldInput(properties.OutputCols, properties.NotNullCols);
        var conjuncts = ScalarOp.FlattenConjuncts(select.Predicate).ToList();
        var kept = conjuncts.Where(conjunct => !FoldsToTrue(conjunct, input)).ToList();
        if (kept.Count == conjuncts.Count)
        {
            return select;
        }

        return kept.Count switch
        {
            0 => select.Child,
            1 => select with { Predicate = kept[0] },
            _ => select with { Predicate = new ScaLogical(LogicalBoolOp.And, EquatableList.From(kept)) },
        };
    }

    private static bool FoldsToTrue(ScalarOp conjunct, FoldInput input) => conjunct switch
    {
        ScaIsNull { Child: ScaColRef column } test => FoldsToTrue(
            test.IsNotNull ? OperatorTypeCallbacks.IsNotKind : OperatorTypeCallbacks.IsKind,
            column.ColRef,
            NullConstant(),
            input),
        ScaComp { Left: ScaColRef left, Right: ScaColRef right } comparison when left.ColRef == right.ColRef => FoldsToTrue(
            KindOf(comparison),
            left.ColRef,
            Identifier(),
            input),
        _ => false,
    };

    private static bool FoldsToTrue(int kind, ColRefId column, BoundExpression right, FoldInput input)
    {
        var comparison = new BoundExpression(new BoundComparison(Arena, kind), Identifier(), right);
        var folded = ComparisonFold.Fold(
            comparison,
            new FoldInputs(null, input),
            new ComparisonFoldContext { RecompileBit = true },
            Steps(column));
        return folded.Operator is BoundConstant { Value: { IsNull: false, Value: 1 } };
    }

    private static int KindOf(ScaComp comparison) => comparison.Operator switch
    {
        ComparisonOperator.Equal => comparison.IsNullSafe ? OperatorTypeCallbacks.IsKind : OperatorTypeCallbacks.EqualKind,
        ComparisonOperator.NotEqual => comparison.IsNullSafe ? OperatorTypeCallbacks.IsNotKind : OperatorTypeCallbacks.NotEqualKind,
        ComparisonOperator.LessThan => BoundComparison.LessKind,
        ComparisonOperator.LessThanOrEqual => BoundComparison.LessOrEqualKind,
        ComparisonOperator.GreaterThan => BoundComparison.GreaterKind,
        _ => BoundComparison.GreaterOrEqualKind,
    };

    private static BoundExpression Identifier() =>
        new(new IdentifierOperator(Arena, BoundOperator.EmptyType, 0, new ComputedValueReference(string.Empty, 0, false)));

    private static BoundExpression NullConstant() =>
        new(new BoundConstant(Arena, BoundOperator.EmptyType, new RuleConstant(false, true, 0), ConstantCoercibility));

    private static ComparisonFoldSteps Steps(ColRefId column) => new(
        _ => column,
        (_, _, _) => throw Unreached(),
        (_, _) => throw Unreached(),
        (_, _) => throw Unreached(),
        (_, _) => throw Unreached(),
        (_, _) => throw Unreached(),
        _ => false,
        expression => expression);

    private static NotSupportedException Unreached() => new("a comparison of a column with itself or with NULL converts nothing");
}
