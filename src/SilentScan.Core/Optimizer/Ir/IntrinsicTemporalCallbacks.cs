namespace SilentScan.Core.Optimizer.Ir;

public abstract partial class OperatorRuleDerivation
{
    private const byte NullConstantTag = 0xff;

    private const byte MaxTimeScale = 7;

    private bool? Temporal(IntrinsicCallbackKind kind) => kind switch
    {
        IntrinsicCallbackKind.ParseWithTimeScaleTarget => ParseWithTimeScale(),
        IntrinsicCallbackKind.TimeScaleFromFirstArgument => TimeScaleFrom(ResultType.Xvt, true, Operand(0).Scale),
        IntrinsicCallbackKind.DateAddTimeScale => TimeScaleFrom(operands[2].Type.Xvt, true, operands[2].Type.Scale),
        IntrinsicCallbackKind.DateTruncateTimeScale => TimeScaleFrom(operands[1].Type.Xvt, true, operands[1].Type.Scale),
        IntrinsicCallbackKind.DateBucketTimeScale => DateBucketTimeScale(),
        IntrinsicCallbackKind.DateBucketOrigin => DateBucketOrigin(),
        IntrinsicCallbackKind.TimeScaleFromLastArgument => TimeScaleFromLastArgument(),
        IntrinsicCallbackKind.DatePartDateTime2 => DatePartDateTime2(),
        IntrinsicCallbackKind.DateDifferenceDateTime => DateDifferenceDateTime(),
        IntrinsicCallbackKind.DateDifferenceDateTime2 => DateDifferenceDateTime2(),
        _ => null,
    };

    private bool TimeScaleFrom(byte xvt, bool nullable, byte scale)
    {
        ResultType = TypeInfoConstruction.CreateWithTimeScale(xvt, nullable, scale);
        return true;
    }

    private bool ParseWithTimeScale()
    {
        LimitUnlimitedNational(0);
        LimitUnlimitedNational(1);
        return TimeScaleFrom(
            ResultType.Xvt,
            !IntrinsicTypeShapes.IsNotNull(ResultType),
            unchecked((byte)operands[3].Folded.Value));
    }

    private bool DateBucketTimeScale()
    {
        var date = operands[2].Type;
        var scale = date.Scale;
        if (operands.Count > 3)
        {
            var origin = operands[3].Type;
            if (IntrinsicTypeShapes.IsVarTime(origin.Xvt) && scale <= origin.Scale)
            {
                scale = origin.Scale;
            }
        }

        TimeScaleFrom(date.Xvt, true, scale);
        DateBucketOrigin();
        return true;
    }

    private bool DateBucketOrigin()
    {
        var origin = operands[3];
        if (origin.IsConstant && origin.Folded.Tag == NullConstantTag)
        {
            origin.Constant = origin.Folded with { Tag = ConstantVariantTag.Absent };
        }

        return true;
    }

    private bool TimeScaleFromLastArgument()
    {
        var last = operands[^1];
        if (last.IsConstant && last.Folded.Tag == 0 && last.Type.Xvt == TdsTypeCode.SqlInt)
        {
            return unchecked((uint)last.Folded.Value) <= MaxTimeScale
                ? TimeScaleFrom(ResultType.Xvt, !IntrinsicTypeShapes.IsNotNull(ResultType), (byte)last.Folded.Value)
                : Fail(1002, 2);
        }

        return Fail(10760, 1);
    }

    private bool DatePartDateTime2()
    {
        var target = IsNativeCompiledModule && !ExpressionIsFoldable ? TdsTypeCode.DateTime2 : TdsTypeCode.DateTimeOffset;
        Convert(1, target, _raise);
        return true;
    }

    private bool KeepsDateDifferenceOperands() =>
        IsNativeCompiledModule && !ExpressionIsFoldable && !QueryKeepsDateDifferenceConversion;

    private bool DateDifferenceDateTime()
    {
        if (KeepsDateDifferenceOperands())
        {
            return true;
        }

        Convert(1, TdsTypeCode.DateTime, _raise);
        Convert(2, TdsTypeCode.DateTime, _raise);
        return true;
    }

    private bool DateDifferenceDateTime2()
    {
        if (KeepsDateDifferenceOperands())
        {
            for (var index = 1; index <= 2; index++)
            {
                if (!IntrinsicTypeShapes.IsDateOrTime(Operand(index).Xvt))
                {
                    Convert(index, TdsTypeCode.DateTime2, _raise);
                }
            }

            return true;
        }

        var special = operands[0].Folded.Value is 9 or 0xc or 0xd;
        var keepFirst = special && Operand(1).Xvt == TdsTypeCode.DateTime && UsesCorrectConversionSemantics;
        if (!keepFirst)
        {
            Convert(1, TdsTypeCode.DateTimeOffset, _raise);
        }

        var keepSecond = special && Operand(2).Xvt == TdsTypeCode.DateTime && UsesCorrectConversionSemantics;
        if (!keepSecond)
        {
            Convert(2, TdsTypeCode.DateTimeOffset, _raise);
        }

        return true;
    }
}
