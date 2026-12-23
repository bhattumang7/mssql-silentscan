using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static class LegacyRevertedComparison
{
    private readonly record struct Operation(string Operator, ScalarOp? Constant, bool ConstantIsLeft);

    public static ScalarOp Apply(ScalarOp predicate, EngineStatsState stats, ColRefTable colRefs)
    {
        switch (predicate)
        {
            case ScaLogical logical:
                return logical with { Children = EquatableList.From(logical.Children.Select(child => Apply(child, stats, colRefs)).ToList()) };

            case ScaComp { Left: ScaArithmetic computed, Right: ScaConst { IsNull: false } bound } comparison
                when Revert(computed, bound, stats, colRefs) is { } reverted:
                return comparison with
                {
                    Operator = reverted.Reversed ? ScalarOp.FlipComparison(comparison.Operator) : comparison.Operator,
                    Left = new ScaColRef(reverted.Column),
                    Right = reverted.Value,
                };

            case ScaComp { Left: ScaConst { IsNull: false } bound, Right: ScaArithmetic computed } comparison
                when Revert(computed, bound, stats, colRefs) is { } reverted:
                return comparison with
                {
                    Operator = reverted.Reversed ? ScalarOp.FlipComparison(comparison.Operator) : comparison.Operator,
                    Left = reverted.Value,
                    Right = new ScaColRef(reverted.Column),
                };

            case ScaBetween { Column: ScaArithmetic computed, Low: ScaConst { IsNull: false } low, High: ScaConst { IsNull: false } high } between
                when Revert(computed, low, stats, colRefs) is { } first && Revert(computed, high, stats, colRefs) is { } second:
                return between with
                {
                    Column = new ScaColRef(first.Column),
                    Low = first.Reversed ? second.Value : first.Value,
                    High = first.Reversed ? first.Value : second.Value,
                };

            default:
                return predicate;
        }
    }

    private static (ColRefId Column, ScaConst Value, bool Reversed)? Revert(
        ScaArithmetic expression,
        ScaConst bound,
        EngineStatsState stats,
        ColRefTable colRefs)
    {
        var operations = new List<Operation>();
        ScalarOp current = expression;
        while (current is ScaArithmetic arithmetic)
        {
            if (arithmetic.IsUnary)
            {
                operations.Add(new Operation("Negate", null, false));
                current = arithmetic.Right;
                continue;
            }

            if (arithmetic.Operator is not ("Add" or "Subtract" or "Multiply" or "Divide"))
            {
                return null;
            }

            var constantIsLeft = arithmetic.Left.UsedColRefs().IsEmpty;
            if (constantIsLeft == arithmetic.Right.UsedColRefs().IsEmpty || (constantIsLeft && arithmetic.Operator == "Divide"))
            {
                return null;
            }

            operations.Add(new Operation(arithmetic.Operator, constantIsLeft ? arithmetic.Left : arithmetic.Right, constantIsLeft));
            current = constantIsLeft ? arithmetic.Right : arithmetic.Left;
        }

        if (current is ScaConvert { IsImplicit: true, TargetType.Category: SqlTypeCategory.Decimal or SqlTypeCategory.Float, Child: ScaColRef widened })
        {
            current = widened;
        }

        if (current is not ScaColRef column
            || !stats.ColumnStats.ContainsKey(column.ColRef)
            || colRefs.All[column.ColRef.Value].Type is not { } type)
        {
            return null;
        }

        var reverted = type.Category switch
        {
            SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt
                or SqlTypeCategory.Float or SqlTypeCategory.Real => RevertFloats(operations, bound, colRefs),
            _ => null,
        };

        return reverted is { } result
            ? (column.ColRef, Constant(result.Value, type), result.Reversed)
            : null;
    }

    private static ScaConst Constant(double value, SqlType columnType)
    {
        if (!IntrinsicEvaluator.IsInteger(columnType))
        {
            return new ScaConst(value, columnType, false);
        }

        return value == Math.Truncate(value) && value >= long.MinValue && value < long.MaxValue
            ? new ScaConst((long)value, columnType, false)
            : new ScaConst(value, new SqlType(SqlTypeCategory.Float), false);
    }

    private static (double Value, bool Reversed)? RevertFloats(List<Operation> operations, ScaConst bound, ColRefTable colRefs)
    {
        if (IntrinsicEvaluator.ToNumber(bound.Value) is not { } start)
        {
            return null;
        }

        var value = (double)start;
        var reversed = false;
        foreach (var operation in operations)
        {
            var operand = 0.0;
            if (operation.Constant is { } constant)
            {
                if (Operand(constant, colRefs) is not { } raw || IntrinsicEvaluator.ToNumber(raw) is not { } converted)
                {
                    return null;
                }

                operand = (double)converted;
            }

            switch (operation.Operator)
            {
                case "Negate":
                    value = -value;
                    reversed = !reversed;
                    break;
                case "Add":
                    value -= operand;
                    break;
                case "Subtract" when operation.ConstantIsLeft:
                    value = -(value - operand);
                    reversed = !reversed;
                    break;
                case "Subtract":
                    value += operand;
                    break;
                case "Multiply" when operand != 0.0:
                    value /= operand;
                    reversed ^= operand < 0.0;
                    break;
                case "Divide" when operand != 0.0:
                    value *= operand;
                    reversed ^= operand < 0.0;
                    break;
                default:
                    return null;
            }

            if (!double.IsFinite(value))
            {
                return null;
            }
        }

        return (value, reversed);
    }

    private static object? Operand(ScalarOp constant, ColRefTable colRefs) =>
        ScalarTypeBinder.InferType(constant, colRefs)?.Category is SqlTypeCategory.Binary or SqlTypeCategory.VarBinary
            or SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar
            or SqlTypeCategory.UniqueIdentifier or SqlTypeCategory.Timestamp or SqlTypeCategory.Image
            or SqlTypeCategory.Text or SqlTypeCategory.NText or SqlTypeCategory.SqlVariant
            ? null
            : IntrinsicEvaluator.Constant(constant, colRefs);
}
