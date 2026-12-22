namespace SilentScan.Core.Optimizer.Ir;

public abstract partial class OperatorRuleDerivation
{
    public const int IncompatibleOperandTypes = 402;

    public const int InvalidOperandForOperator = 8117;

    public const int TooFewArguments = 313;

    public const int TooManyArguments = 8144;

    private const int ArityMismatchCode = 1;

    private const int NoOperandMatchedCode = 2;

    private const int SomeOperandMatchedCode = 3;

    private const byte XmlNodeCode = 0xf2;

    private const int TypeNameCapacity = 0x301;

    private static readonly int[] BaseAggregateKinds = [0x14, 0x13, 0x3c, 0x3d];

    protected virtual uint LineNumber => 0;

    protected virtual string OperatorName => OperatorDisplayNames.Of(expression.ClassNo, expression.Kind);

    protected virtual int AggregateKind => throw new NotSupportedException("aggregate kind");

    protected virtual string TypeNameOf(TypeInfo type) =>
        ScalarTypeNames.Instance.Format(type, TypeNameCapacity, false, false, false, true, false);

    protected virtual void ReportNoMatch(int bestCode, int bestScore, int bestRule)
    {
        if (expression.ClassNo == ScalarClassNo.Intrinsic)
        {
            ReportIntrinsicNoMatch(bestCode, bestScore, bestRule);
        }
        else if (expression.ClassNo == ScalarClassNo.Aggregate && operands.Count != 1 && !BaseAggregateKinds.Contains(AggregateKind))
        {
            ReportAggregateNoMatch(bestCode, bestScore, bestRule);
        }
        else
        {
            ReportOperatorNoMatch(bestCode, bestScore);
        }
    }

    private void ReportOperatorNoMatch(int bestCode, int bestScore)
    {
        var name = OperatorName;
        switch (bestCode)
        {
            case ArityMismatchCode:
                Raise(bestScore == 0 ? TooFewArguments : TooManyArguments, 2, name.Length * 2, name);
                break;
            case NoOperandMatchedCode:
                var rejected = RejectedOperand();
                if (rejected.Xvt == XmlNodeCode)
                {
                    errors.Report(new EngineError(ImplicitConversionCheck.InvalidXmlNodeUsage) { Line = LineNumber });
                    return;
                }

                Raise(InvalidOperandForOperator, 1, TypeNameOf(rejected), name);
                break;
            case SomeOperandMatchedCode:
                var first = operands[0].Type;
                var second = operands[1].Type;
                if (first.Xvt == XmlNodeCode || second.Xvt == XmlNodeCode)
                {
                    errors.Report(new EngineError(ImplicitConversionCheck.InvalidXmlNodeUsage) { Line = LineNumber });
                    return;
                }

                var secondName = TypeNameOf(second);
                Raise(IncompatibleOperandTypes, 1, TypeNameOf(first), secondName, name);
                break;
        }
    }

    private TypeInfo RejectedOperand()
    {
        var first = operands[0].Type;
        if (CastCheck.IsVector(first))
        {
            return first;
        }

        if (operands.Count == 2 && CastCheck.IsVector(operands[1].Type))
        {
            return operands[1].Type;
        }

        return first;
    }

    private void ReportIntrinsicNoMatch(int bestCode, int bestScore, int bestRule)
    {
        var name = OperatorName;
        if (bestCode == ArityMismatchCode)
        {
            Raise(bestScore == 0 ? TooFewArguments : TooManyArguments, 2, name.Length * 2, name);
            return;
        }

        if (bestCode is not (NoOperandMatchedCode or SomeOperandMatchedCode))
        {
            return;
        }

        var row = OperatorRule.At(bestRule);
        for (var index = 0; index < row.ParameterCount; index++)
        {
            if (!ParameterMatches(operands[index].Type, row.FirstParameter + index))
            {
                Raise(InvalidOperandDataType, 1, TypeNameOf(operands[index].Type), index + 1, name);
                return;
            }
        }
    }

    private void ReportAggregateNoMatch(int bestCode, int bestScore, int bestRule)
    {
        var name = OperatorName;
        if (bestCode == ArityMismatchCode)
        {
            Raise(bestScore == 0 ? TooFewArguments : TooManyArguments, 2, name.Length * 2, name);
            return;
        }

        if (bestCode is not (NoOperandMatchedCode or SomeOperandMatchedCode))
        {
            return;
        }

        var row = OperatorRule.At(bestRule);
        for (var index = 0; index < row.ParameterCount; index++)
        {
            if (ParameterMatches(operands[index].Type, row.FirstParameter + index))
            {
                continue;
            }

            if (operands[index].Type.Xvt == XmlNodeCode)
            {
                errors.Report(new EngineError(ImplicitConversionCheck.InvalidXmlNodeUsage) { Line = LineNumber });
                return;
            }

            Raise(InvalidOperandDataType, 1, TypeNameOf(operands[index].Type), index + 1, name);
        }
    }

    private void Raise(int number, int state, params object?[] arguments) =>
        errors.Report(new EngineError(number, 16, state, arguments) { Line = LineNumber });
}
