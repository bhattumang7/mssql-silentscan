namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class ScalarDerivation
{
    private const int GreatestId = 0x26c;

    private const int LeastId = 0x26d;

    private const int ArgumentTypeInvalid = 8116;

    private const int ArgumentTypeInvalidState = 4;

    private bool DeriveGreatestLeast(BoundExpression node, bool raise)
    {
        if (LeaveUnknown(node))
        {
            return true;
        }

        var count = node.Children.Length;
        var inputs = new AlgTypeInfo[count];
        var constants = new RuleConstant?[count];
        for (var index = 0; index < count; index++)
        {
            var operand = node.Children[index]!.Operator;
            if (!ComparableTypes.IsComparable(operand.Type, false, word => CollationWords.TryGetName(word, out _)))
            {
                if (raise)
                {
                    Errors.Report(new EngineError(ArgumentTypeInvalid, 16, ArgumentTypeInvalidState));
                }

                return false;
            }

            inputs[index] = new AlgTypeInfo(operand.Type, 0, operand.Coercibility);
            constants[index] = (operand as BoundConstant)?.Value;
        }

        var raisedBefore = Errors.Raised.Count;
        if (!DominantType.Derive(inputs, constants, DominantOperator.GreatestLeast, false, raise, Errors, out var dominant))
        {
            return false;
        }

        var op = node.Operator;
        op.SetType(dominant.Type);
        op.Coercibility = dominant.CharacterFlag;
        op.TypeDerived = true;
        if (Errors.Raised.Count > raisedBefore)
        {
            return true;
        }

        for (var index = 0; index < count; index++)
        {
            if (!CastChild(node, index, new CastTarget(dominant.Type, 0, dominant.CharacterFlag, 0), raise))
            {
                return false;
            }
        }

        return true;
    }
}
