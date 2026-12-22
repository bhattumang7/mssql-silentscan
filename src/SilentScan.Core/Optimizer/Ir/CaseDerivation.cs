namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class ScalarDerivation
{
    public bool DeriveCase(BoundExpression node, bool raise)
    {
        ArgumentNullException.ThrowIfNull(node);
        var choice = (BoundCase)node.Operator;
        var first = choice.ConditionCount;
        var count = node.Children.Length - first;
        for (var index = 0; index < count; index++)
        {
            if (node.Children[first + index] is { Operator.Type.Xvt: 0 })
            {
                choice.SetType(TypeInfoConstruction.Init(0));
                choice.TypeDerived = true;
                return true;
            }
        }

        var inputs = new AlgTypeInfo[count];
        var constants = new RuleConstant?[count];
        var allConstants = true;
        for (var index = 0; index < count; index++)
        {
            var result = node.Children[first + index]!.Operator;
            inputs[index] = new AlgTypeInfo(result.Type, 0, result.Coercibility);
            constants[index] = (result as BoundConstant)?.Value;
            allConstants &= result.ClassNo == ScalarClassNo.Constant;
        }

        var raisedBefore = Errors.Raised.Count;
        if (!DominantType.Derive(inputs, constants, choice.Operator, allConstants, raise, Errors, out var dominant))
        {
            return false;
        }

        choice.SetType(dominant.Type);
        choice.Coercibility = dominant.CharacterFlag;
        if (Errors.Raised.Count > raisedBefore)
        {
            choice.TypeDerived = true;
            return true;
        }

        for (var index = 0; index < count; index++)
        {
            var target = new CastTarget(dominant.Type, 0, dominant.CharacterFlag, 0);
            if (!CastChild(node, first + index, target, raise))
            {
                return false;
            }

            var converted = node.Children[first + index]!.Operator.Type;
            if ((choice.Type.Flags & NotNullFlag) != 0 && (converted.Flags & NotNullFlag) == 0)
            {
                choice.SetType(choice.Type with { Flags = (byte)(choice.Type.Flags & ~NotNullFlag) });
            }
        }

        choice.TypeDerived = true;
        return true;
    }
}
