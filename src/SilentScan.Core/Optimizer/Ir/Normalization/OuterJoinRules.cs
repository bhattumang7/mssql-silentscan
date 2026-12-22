using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir.Normalization;

public static class OuterJoinRules
{
    private const double ConstantRowLimit = 1.0;

    public static BoundExpression? RemoveUnusedInput(Normalizer normalizer, BoundExpression expression, ContextProperties context)
    {
        ArgumentNullException.ThrowIfNull(normalizer);
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(context);
        var left = ((JoinOperator)expression.Operator).JoinType == BoundJoinType.LeftOuter;
        var preserved = expression.Children[left ? 0 : 1]!;
        var checkedInput = expression.Children[left ? 1 : 0]!;
        var checkedColumns = normalizer.OutputColumns(checkedInput);
        if (checkedColumns.Overlaps(context.Required))
        {
            return null;
        }

        if (context.DuplicateInsensitive)
        {
            return preserved;
        }

        var predicate = expression.Children[2] ?? throw new NotSupportedException("a join without a predicate");
        var conjuncts = new List<BoundExpression>();
        PredicateConjuncts.Collect(predicate, conjuncts);
        var keys = new List<ColRefId>();
        PredicateConjuncts.ExtractKeyColumns(
            conjuncts,
            checkedColumns,
            side => side.Operator is IdentifierOperator identifier && identifier.Value.Kind != ValueReferenceKind.Variable
                ? normalizer.Columns.Of(identifier.Value)
                : null,
            normalizer.UsedColumns,
            keys);
        return IsDistinct(normalizer, checkedInput, keys) ? preserved : null;
    }

    private static bool IsDistinct(Normalizer normalizer, BoundExpression input, List<ColRefId> columns)
    {
        var rows = normalizer.MaximumRows(input);
        if (rows == ConstantRowLimit)
        {
            return true;
        }

        if (columns.Count == 0)
        {
            return false;
        }

        if (input.Operator is not GetOperator { Table: { } table })
        {
            throw new NotSupportedException($"keys of {input.Operator.GetType().Name}");
        }

        return new GroupColumnNormalization
        {
            Directory = normalizer.Columns,
            MaximumRows = rows,
            ConstantRowLimit = ConstantRowLimit,
            OutputColumns = normalizer.OutputColumns(input),
            Keys = normalizer.KeysOf(table),
        }.IsDistinct(columns);
    }

    public static BoundExpression? Simplify(Normalizer normalizer, BoundExpression expression, ContextProperties context)
    {
        ArgumentNullException.ThrowIfNull(normalizer);
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(context);
        var rejected = context.NullRejected;
        if (rejected.IsEmpty)
        {
            return null;
        }

        var join = (JoinOperator)expression.Operator;
        var keepsLeft = join.JoinType is BoundJoinType.LeftOuter or BoundJoinType.FullOuter;
        var keepsRight = join.JoinType is BoundJoinType.RightOuter or BoundJoinType.FullOuter;
        if (rejected.Overlaps(normalizer.OutputColumns(expression.Children[0]!)))
        {
            keepsRight = false;
        }

        if (rejected.Overlaps(normalizer.OutputColumns(expression.Children[1]!)))
        {
            keepsLeft = false;
        }

        var type = (keepsLeft, keepsRight) switch
        {
            (true, true) => BoundJoinType.FullOuter,
            (true, false) => BoundJoinType.LeftOuter,
            (false, true) => BoundJoinType.RightOuter,
            _ => BoundJoinType.Inner,
        };
        return type == join.JoinType
            ? null
            : new BoundExpression(new JoinOperator(join.Arena, type, join.LineNumber), expression.Children);
    }
}
