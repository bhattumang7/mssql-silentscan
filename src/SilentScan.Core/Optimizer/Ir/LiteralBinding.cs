using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Ir;

public enum LiteralBinding
{
    Constants,
    SimpleParameterized,
}

internal static class LiteralBindingScope
{
    [ThreadStatic]
    private static LiteralBinding current;

    public static LiteralBinding Current => current;

    public static IDisposable Enter(LiteralBinding binding)
    {
        var previous = current;
        current = binding;
        return new Restore(previous);
    }

    private sealed class Restore(LiteralBinding previous) : IDisposable
    {
        public void Dispose() => current = previous;
    }
}

internal static class LiteralParameterizer
{
    private const int WidestByteString = 8000;

    private const int WidestUnicodeString = 4000;

    public static SqlType? ParameterType(ScaConst literal, bool comparisonOperand) => literal.Type switch
    {
        { Category: SqlTypeCategory.Int } integer when comparisonOperand && literal.Value is long value =>
            value switch
            {
                >= byte.MinValue and <= byte.MaxValue => integer with { Category = SqlTypeCategory.TinyInt },
                >= short.MinValue and <= short.MaxValue => integer with { Category = SqlTypeCategory.SmallInt },
                _ => integer,
            },
        { Category: SqlTypeCategory.Char or SqlTypeCategory.VarChar, IsMax: false } text =>
            text with { Category = SqlTypeCategory.VarChar, Length = WidestByteString, LengthKnown = true },
        { Category: SqlTypeCategory.NChar or SqlTypeCategory.NVarChar, IsMax: false } text =>
            text with { Category = SqlTypeCategory.NVarChar, Length = WidestUnicodeString, LengthKnown = true },
        { Category: SqlTypeCategory.Binary or SqlTypeCategory.VarBinary, IsMax: false } bytes =>
            bytes with { Category = SqlTypeCategory.VarBinary, Length = WidestByteString, LengthKnown = true },
        var other => other,
    };

    public static ScalarOp Apply(ScalarOp predicate)
    {
        var counter = 0;
        return Rewrite(predicate, ref counter);
    }

    private static ScalarOp Rewrite(ScalarOp op, ref int counter)
    {
        switch (op)
        {
            case ScaLogical logical:
            {
                var children = new List<ScalarOp>(logical.Children.Count);
                foreach (var child in logical.Children)
                {
                    children.Add(Rewrite(child, ref counter));
                }

                return logical with { Children = EquatableList.From(children) };
            }

            case ScaComp comp when !comp.IsNullSafe:
                return comp with
                {
                    Left = ParameterizeOperand(comp.Left, comp.Right, ref counter),
                    Right = ParameterizeOperand(comp.Right, comp.Left, ref counter),
                };

            case ScaBetween between:
                return between with
                {
                    Low = ParameterizeOperand(between.Low, between.Column, ref counter),
                    High = ParameterizeOperand(between.High, between.Column, ref counter),
                };

            default:
                return op;
        }
    }

    private static ScalarOp ParameterizeOperand(ScalarOp operand, ScalarOp other, ref int counter)
    {
        if (!ContainsColumn(other))
        {
            return operand;
        }

        switch (operand)
        {
            case ScaConst { IsNull: false, Value: not bool } literal:
                counter++;
                return new ScaParam($"@__literal{counter}", ParameterType(literal, comparisonOperand: true));

            case ScaConvert { Child: ScaConst { IsNull: false, Value: not bool } inner } convert:
                counter++;
                return convert with { Child = new ScaParam($"@__literal{counter}", ParameterType(inner, comparisonOperand: false)) };

            default:
                return operand;
        }
    }

    private static bool ContainsColumn(ScalarOp op) => !op.UsedColRefs().IsEmpty;
}
