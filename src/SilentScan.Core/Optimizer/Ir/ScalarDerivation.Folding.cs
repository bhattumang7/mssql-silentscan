using System.Globalization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class ScalarDerivation
{
    private readonly HashSet<BoundExpression> _pending = [];

    public BoundExpression Reduce(BoundExpression node)
    {
        ArgumentNullException.ThrowIfNull(node);
        for (var index = 0; index < node.Children.Length; index++)
        {
            if (node.Children[index] is { Operator: BoundConvert { Inserted: true } } converted)
            {
                node.Children[index] = Fold(converted);
            }
        }

        return node.Operator switch
        {
            BoundCase { Operator: DominantOperator.Choose } => node,
            BoundCase choice => Choose(node, choice),
            _ => Fold(node),
        };
    }

    public string? NotEvaluated { get; private set; }

    public void Consume(BoundExpression node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var skipped = node.Operator is BoundCase { Operator: DominantOperator.Choose } choose ? choose.ConditionCount : 0;
        foreach (var child in node.Children.Skip(skipped))
        {
            if (child is not null)
            {
                ConsumeValue(child);
            }
        }
    }

    public void ConsumeValue(BoundExpression node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (_pending.Contains(node))
        {
            NotEvaluated ??= node.Operator is BoundCollate
                ? "not evaluated: the step that makes a collated literal constant is not found"
                : $"not evaluated: compiling and running a constant {node.Operator.GetType().Name} of type code {node.Operator.Type.Xvt} is not read";
        }
    }

    private static BoundExpression Choose(BoundExpression node, BoundCase choice)
    {
        for (var index = 0; index < choice.ConditionCount; index++)
        {
            if (node.Children[index]!.Operator is not BoundConstant constant)
            {
                return node;
            }

            if (!constant.Value.IsNull && constant.Value.Value != 0)
            {
                return node.Children[choice.ConditionCount + index]!;
            }
        }

        return node.Children.Length > 2 * choice.ConditionCount ? node.Children[2 * choice.ConditionCount]! : node;
    }

    private BoundExpression Fold(BoundExpression node)
    {
        var op = node.Operator;
        if (op.Type.Xvt == 0 || op.Type.Length == TypeInfo.UnlimitedLength
            || (op.Type.Ordinal is { } ordinal && ConversionTables.IsLargeObject(ordinal)))
        {
            return node;
        }

        if (op is BoundComparison comparison && ComparesToNull(node, comparison))
        {
            return Folded(op, null);
        }

        if (op is BoundLogical logical && logical.Kind != BoundLogical.NotKind)
        {
            return FoldLogical(node, logical);
        }

        if (node.Children.Length > 0 && node.Children.All(child => child!.Operator is BoundConstant || _pending.Contains(child))
            && op is not (BoundAggregate or BoundUnderivedOperator or IdentifierOperator or BoundCase))
        {
            if (op is ArithmeticOperator or ConvertOperator or BoundComparison && ConstantEvaluator.Evaluate(node) is not null)
            {
                return op is ConvertOperator convert
                    ? ConvertNodeFold.Fold(convert, node, null, _session)
                    : ConstantFold.Fold(op, node, null, _session);
            }

            _pending.Add(node);
        }

        return node;
    }

    internal BoundExpression FoldScalar(BoundExpression node) => Fold(node);

    private static bool ComparesToNull(BoundExpression node, BoundComparison comparison) =>
        comparison.Kind is OperatorTypeCallbacks.EqualKind or OperatorTypeCallbacks.NotEqualKind or BoundComparison.LessKind
            or BoundComparison.LessOrEqualKind or BoundComparison.GreaterKind or BoundComparison.GreaterOrEqualKind
        && node.Children.Any(child => child!.Operator is BoundConstant { Value.IsNull: true });

    private BoundExpression FoldLogical(BoundExpression node, BoundLogical logical)
    {
        var absorbing = logical.Kind == BoundLogical.OrKind;
        var unknown = false;
        var open = false;
        foreach (var child in node.Children)
        {
            if (child!.Operator is not BoundConstant constant)
            {
                open = true;
            }
            else if (constant.Value.IsNull)
            {
                unknown = true;
            }
            else if (constant.Value.Value != 0 == absorbing)
            {
                return child;
            }
        }

        if (open)
        {
            return node;
        }

        return Folded(node.Operator, unknown ? null : !absorbing);
    }

    private BoundExpression Folded(BoundOperator source, bool? truth)
    {
        var number = truth is true ? 1 : 0;
        var value = truth is null
            ? new RuleConstant(true, true, 0, 0xff)
            : new RuleConstant(true, false, number, 0, number.ToString(CultureInfo.InvariantCulture), 0);
        var constant = new BoundConstant(Arena, source.Type, value, source.Coercibility)
        {
            TypeDerived = true,
            ProducedByFold = true,
        };
        return new BoundExpression(constant);
    }
}
