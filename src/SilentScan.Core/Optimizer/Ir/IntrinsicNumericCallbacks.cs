namespace SilentScan.Core.Optimizer.Ir;

public abstract partial class OperatorRuleDerivation
{
    private const int CeilingIntrinsic = 0xbd;

    private const int FloorIntrinsic = 0x13d;

    private const int PowerScaleIntrinsic = 0x96;

    private const int DegreesScaleIntrinsic = 0x11e;

    private const int RoundIntrinsic = 0xf1;

    private const int FloatIntrinsic = 0x191;

    private delegate (byte Precision, byte Scale) ShapeRule(byte firstPrecision, byte firstScale, byte secondPrecision, byte secondScale);

    private bool? Numeric(IntrinsicCallbackKind kind) => kind switch
    {
        IntrinsicCallbackKind.NumericAddSubtract => NumericBinary(NumericResultShape.Add),
        IntrinsicCallbackKind.NumericMultiply => NumericBinary(NumericResultShape.Multiply),
        IntrinsicCallbackKind.NumericDivide => NumericBinary(NumericResultShape.Divide),
        IntrinsicCallbackKind.NumericModulo => NumericBinary(NumericResultShape.Modulo),
        IntrinsicCallbackKind.NumericUnary => NumericUnary(),
        IntrinsicCallbackKind.NumericFunction => NumericFunction(),
        IntrinsicCallbackKind.NumericMaximumScaleZero => NumericMaximum(TdsTypeCode.Numeric),
        IntrinsicCallbackKind.NumericMaximumScaleZeroKeepType => NumericMaximum(ResultType.Xvt),
        IntrinsicCallbackKind.BigIntForLargeObjectLength => BigIntForLargeObject(),
        IntrinsicCallbackKind.ParseNumericTarget => ParseNumericTarget(),
        _ => null,
    };

    private bool NumericBinary(ShapeRule rule)
    {
        for (var index = 0; index < 2; index++)
        {
            if ((_elements[index].ConversionFlags & NumericDefaultedBit) != 0)
            {
                var other = Operand(1 - index);
                _elements[index] = OperatorTypeCallbacks.SetNumericPrecisionAndScale(
                    _elements[index], (byte)SafeConversion.Precision(other), (byte)SafeConversion.Scale(other));
            }
        }

        var first = Operand(0);
        var second = Operand(1);
        var (precision, scale) = rule(
            (byte)SafeConversion.Precision(first),
            (byte)SafeConversion.Scale(first),
            (byte)SafeConversion.Precision(second),
            (byte)SafeConversion.Scale(second));
        ResultType = WithPrecision(ResultType.Xvt, !IntrinsicTypeShapes.IsNotNull(ResultType), precision, scale);
        return true;
    }

    private bool NumericUnary()
    {
        var source = Operand(0);
        ResultType = WithPrecision(
            ResultType.Xvt,
            !IntrinsicTypeShapes.IsNotNull(ResultType),
            (byte)SafeConversion.Precision(source),
            (byte)SafeConversion.Scale(source));
        return true;
    }

    private bool NumericMaximum(byte xvt)
    {
        ResultType = WithPrecision(xvt, !IntrinsicTypeShapes.IsNotNull(ResultType), MaxNumericPrecision, 0);
        return true;
    }

    private bool NumericFunction()
    {
        var precision = (byte)SafeConversion.Precision(Operand(0));
        var scale = (byte)SafeConversion.Scale(Operand(0));
        switch (expression.IntrinsicId)
        {
            case PowerScaleIntrinsic or DegreesScaleIntrinsic:
                precision = MaxNumericPrecision;
                scale = scale < 18 ? (byte)18 : scale;
                break;
            case CeilingIntrinsic or FloorIntrinsic:
                scale = 0;
                break;
            case RoundIntrinsic:
                if (precision == MaxNumericPrecision)
                {
                    if (scale == precision)
                    {
                        scale = MaxNumericPrecision - 1;
                        if (!UsesCorrectConversionSemantics)
                        {
                            _elements[0] = OperatorTypeCallbacks.SetNumericPrecisionAndScale(_elements[0], precision, scale);
                            ResultType = IntrinsicTypeShapes.ClearNotNull(ResultType);
                        }
                    }
                }
                else if (precision == scale)
                {
                    precision++;
                }

                break;
            case FloatIntrinsic:
                Convert(0, TdsTypeCode.SqlFloat, true);
                precision = MaxNumericPrecision;
                break;
        }

        ResultType = WithPrecision(ResultType.Xvt, !IntrinsicTypeShapes.IsNotNull(ResultType), precision, scale);
        return true;
    }

    private bool BigIntForLargeObject()
    {
        if (IntrinsicTypeShapes.IsUnlimited(Operand(0)))
        {
            ResultType = TypeInfoConstruction.Create(TdsTypeCode.BigInt, !IntrinsicTypeShapes.IsNotNull(ResultType));
        }

        return true;
    }

    private bool ParseNumericTarget()
    {
        LimitUnlimitedNational(0);
        LimitUnlimitedNational(1);
        ResultType = WithPrecision(
            ResultType.Xvt,
            !IntrinsicTypeShapes.IsNotNull(ResultType),
            unchecked((byte)operands[3].Folded.Value),
            unchecked((byte)operands[4].Folded.Value));
        return true;
    }
}
