using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Algebrizer;

internal static class IsNullFunctionFold
{
    private const string IsNullName = "ISNULL";

    public static RelOp Apply(RelOp op, ColRefTable colRefs) => op switch
    {
        RelSelect select => Unchanged(op, select with
        {
            Child = Apply(select.Child, colRefs),
            Predicate = Fold(select.Predicate, () => NotNull(select.Child, colRefs)),
        }),
        RelProject project => Unchanged(op, project with
        {
            Child = Apply(project.Child, colRefs),
            Assignments = EquatableList.From(project.Assignments.Select(assignment => assignment with
            {
                Expression = Fold(assignment.Expression, () => NotNull(project.Child, colRefs)),
            })),
        }),
        RelJoin join => Unchanged(op, join with
        {
            Left = Apply(join.Left, colRefs),
            Right = Apply(join.Right, colRefs),
            ResidualPredicate = join.ResidualPredicate is null
                ? null
                : Fold(join.ResidualPredicate, () => NotNull(join.Left, colRefs).Union(NotNull(join.Right, colRefs))),
        }),
        RelGroupBy group => Unchanged(op, group with { Child = Apply(group.Child, colRefs) }),
        RelSort sort => Unchanged(op, sort with { Child = Apply(sort.Child, colRefs) }),
        RelSequenceProject sequence => Unchanged(op, sequence with { Child = Apply(sequence.Child, colRefs) }),
        RelTop top => Unchanged(op, top with { Child = Apply(top.Child, colRefs) }),
        RelUnionAll union => Unchanged(op, union with { Left = Apply(union.Left, colRefs), Right = Apply(union.Right, colRefs) }),
        RelSpool spool => Unchanged(op, spool with { Child = Apply(spool.Child, colRefs) }),
        _ => op,
    };

    public static ScalarOp Fold(ScalarOp node, Func<ColRefSet> notNull)
    {
        if (!CallsIsNull(node))
        {
            return node;
        }

        var mapped = ComputedColumnMatching.MapOperands(node, child => Fold(child, notNull));
        return mapped is ScaIntrinsic { Arguments: [var first, var second] } call && IsIsNull(call)
            ? first switch
            {
                ScaColRef column when notNull().Contains(column.ColRef) => first,
                ScaConst constant => constant.IsNull ? second : first,
                _ => mapped,
            }
            : mapped;
    }

    private static RelOp Unchanged(RelOp original, RelOp folded) => folded.Equals(original) ? original : folded;

    private static ColRefSet NotNull(RelOp input, ColRefTable colRefs) => LogicalPropertyDeriver.Derive(input, colRefs).NotNullCols;

    private static bool IsIsNull(ScaIntrinsic call) => call.FunctionName.Equals(IsNullName, StringComparison.OrdinalIgnoreCase);

    private static bool CallsIsNull(ScalarOp node) =>
        (node is ScaIntrinsic call && IsIsNull(call)) || ComputedColumnMatching.Operands(node).Any(CallsIsNull);
}
