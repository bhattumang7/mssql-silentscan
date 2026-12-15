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
                return new ScaParam($"@__literal{counter}", literal.Type);

            case ScaConvert { Child: ScaConst { IsNull: false, Value: not bool } inner } convert:
                counter++;
                return convert with { Child = new ScaParam($"@__literal{counter}", inner.Type) };

            default:
                return operand;
        }
    }

    private static bool ContainsColumn(ScalarOp op) => !op.UsedColRefs().IsEmpty;
}
