using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Ir;

public static class PredicateConjuncts
{
    private const int EqualCode = 2;

    private const int NullSafeEqualCode = 0x42;

    private const int ComparedSides = 2;

    public static void Collect(BoundExpression expression, ICollection<BoundExpression> output)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(output);

        if (expression.Operator is BoundLogical { Kind: BoundLogical.AndKind })
        {
            foreach (var child in expression.Children)
            {
                output.Add(child!);
            }

            return;
        }

        if (!IsTrue(expression))
        {
            output.Add(expression);
        }
    }

    public static void CollectConstraintConjuncts(ScalarOp expression, ICollection<ScalarOp> output)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(output);

        if (expression is ScaLogical { Operator: LogicalBoolOp.And } conjunction)
        {
            foreach (var child in conjunction.Children)
            {
                if (child is ScaLogical { Operator: LogicalBoolOp.And })
                {
                    CollectConstraintConjuncts(child, output);
                }
                else
                {
                    output.Add(child);
                }
            }

            return;
        }

        if (expression is not ScaConst { IsNull: false, Value: true })
        {
            output.Add(expression);
        }
    }

    public static bool IsTrue(BoundExpression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        return expression.Operator is BoundConstant { Value: { IsNull: false, Value: not 0 } } constant
            && constant.Type.Xvt == TdsTypeCode.Bit;
    }

    public static bool IsEquality(BoundExpression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        return expression.Operator is BoundComparison { Kind: EqualCode or NullSafeEqualCode };
    }

    public static void ExtractKeyColumns(
        IReadOnlyList<BoundExpression> predicates,
        ColRefSet keyColumns,
        Func<BoundExpression, ColRefId?> columnOf,
        Func<BoundExpression, ColRefSet> usedColumns,
        IList<ColRefId> output)
    {
        ArgumentNullException.ThrowIfNull(predicates);
        ArgumentNullException.ThrowIfNull(columnOf);
        ArgumentNullException.ThrowIfNull(usedColumns);
        ArgumentNullException.ThrowIfNull(output);

        foreach (var predicate in predicates)
        {
            if (!IsEquality(predicate))
            {
                continue;
            }

            for (var side = 0; side < ComparedSides; side++)
            {
                if (columnOf(predicate.Children[side]!) is not { } column || !keyColumns.Contains(column))
                {
                    continue;
                }

                if (!usedColumns(predicate.Children[1 - side]!).Overlaps(keyColumns) && !output.Contains(column))
                {
                    output.Add(column);
                }

                break;
            }
        }
    }
}
