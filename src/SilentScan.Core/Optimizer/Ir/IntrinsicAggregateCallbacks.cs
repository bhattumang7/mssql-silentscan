namespace SilentScan.Core.Optimizer.Ir;

public abstract partial class OperatorRuleDerivation
{
    private const byte NumericDefaultedBit = 1;

    private const byte ResetFlags = 0xf8;

    private bool? Aggregate(IntrinsicCallbackKind kind) => kind switch
    {
        IntrinsicCallbackKind.CopyFirstArgument => CopyOperand(0, true),
        IntrinsicCallbackKind.CopyFirstArgumentNullable or IntrinsicCallbackKind.VectorAverage => CopyOperand(0, false),
        IntrinsicCallbackKind.PercentileDiscrete => PercentileDiscrete(),
        IntrinsicCallbackKind.FirstLastValue => FirstLastValue(),
        IntrinsicCallbackKind.ApproximatePercentileContinuous => ApproximatePercentile(),
        IntrinsicCallbackKind.ApproximatePercentileDiscrete => ApproximatePercentileDiscrete(),
        IntrinsicCallbackKind.LagLeadDefault => LagLeadDefault(),
        IntrinsicCallbackKind.MinMaxNumeric => MinMaxNumeric(),
        IntrinsicCallbackKind.SumAverageNumeric => SumAverageNumeric(),
        IntrinsicCallbackKind.ProductNumeric => ProductNumeric(),
        IntrinsicCallbackKind.MinMaxString => MinMaxString(),
        IntrinsicCallbackKind.StringAggregate => StringAggregate(),
        IntrinsicCallbackKind.ApproximateDistinctAccumulate => AccumulatorState(0xc00),
        IntrinsicCallbackKind.HeavyHitterMerge => AccumulatorState(8),
        IntrinsicCallbackKind.ApproximatePercentileMerge => AccumulatorState(0x1f40),
        IntrinsicCallbackKind.HeavyHitterAccumulate => TrimThenLength(8),
        IntrinsicCallbackKind.RandomSampleAccumulate => TrimThenLength(TypeInfo.UnlimitedLength),
        IntrinsicCallbackKind.ApproximateDistinctSketches => TrimThenLength(0xc00),
        IntrinsicCallbackKind.VectorCombine => LengthThenTrim(0x1f40),
        IntrinsicCallbackKind.UnlimitedResult => LengthThenTrim(TypeInfo.UnlimitedLength),
        IntrinsicCallbackKind.HistogramBuild => TrimOn(),
        IntrinsicCallbackKind.VectorNormalize => VectorResult(false),
        IntrinsicCallbackKind.VectorConvertAverage => VectorResult(true),
        IntrinsicCallbackKind.VectorProperty => VectorProperty(),
        IntrinsicCallbackKind.BitmapProbe => BitmapProbe(),
        IntrinsicCallbackKind.LedgerTreeAggregate => LedgerTreeAggregate(),
        IntrinsicCallbackKind.LedgerTreeFinalize => LedgerTreeFinalize(),
        IntrinsicCallbackKind.LedgerObjectHash => LedgerObjectHash(),
        _ => null,
    };

    private bool CopyOperand(int index, bool keepNullability)
    {
        var type = Operand(index);
        ResultType = keepNullability ? type : IntrinsicTypeShapes.ClearNotNull(type);
        return true;
    }

    private bool PercentileDiscrete()
    {
        ResultType = Operand(1);
        ResultCoercibility = _elements[1].CharacterFlag;
        return true;
    }

    private bool FirstLastValue()
    {
        CopyOperand(0, false);
        ResultCoercibility = _elements[0].CharacterFlag;
        return true;
    }

    private bool ApproximatePercentile()
    {
        var ordering = operands[1];
        if (!ordering.IsConstant)
        {
            return true;
        }

        var positiveInteger = ordering.Type.Xvt == TdsTypeCode.SqlInt && ordering.Folded.Value > 0;
        return Report(positiveInteger ? 5308 : 5309, 1);
    }

    private bool ApproximatePercentileDiscrete()
    {
        ApproximatePercentile();
        CopyOperand(1, false);
        ResultCoercibility = _elements[1].CharacterFlag;
        return true;
    }

    private bool LagLeadDefault()
    {
        var first = _elements[0] with { ConversionFlags = (byte)(_elements[0].ConversionFlags & ResetFlags) };
        var fallback = _elements[2] with { ConversionFlags = (byte)(_elements[2].ConversionFlags & ResetFlags) };
        var conversion = ImplicitConversionCheck.Check(fallback.Type, first.Type, _raise, false, CompileTimeEnvironment);
        if (!conversion.Allowed)
        {
            if (conversion.ErrorNumber != 0)
            {
                errors.Report(new EngineError(conversion.ErrorNumber, 16, 1));
            }

            return false;
        }

        if (!DominantTypeExists([first, fallback], _raise))
        {
            return false;
        }

        Change(2, Operand(0), ConvertedBit);
        CopyOperand(0, false);
        ResultCoercibility = _elements[0].CharacterFlag;
        return true;
    }

    private bool MinMaxNumeric()
    {
        var source = Operand(0);
        ResultType = WithPrecision(ResultType.Xvt, true, (byte)SafeConversion.Precision(source), (byte)SafeConversion.Scale(source));
        return true;
    }

    private bool SumAverageNumeric()
    {
        var sum = TypeInfoConstruction.Create(Operand(0).Xvt, true) with
        {
            Length = 0x11,
            Precision = MaxNumericPrecision,
            Scale = (byte)SafeConversion.Scale(Operand(0)),
        };
        ResultType = sum;
        if (AggregateKindCode != AverageAggregate)
        {
            return true;
        }

        var (precision, scale) = NumericResultShape.Divide((byte)SafeConversion.Precision(sum), (byte)SafeConversion.Scale(sum), 19, 0);
        var average = WithPrecision(sum.Xvt, !IntrinsicTypeShapes.IsNotNull(sum), precision, scale);
        ResultType = average;
        return true;
    }

    private bool ProductNumeric()
    {
        var scale = (byte)SafeConversion.Scale(Operand(0)) != 0 ? (byte)6 : (byte)0;
        ResultType = WithPrecision(Operand(0).Xvt, true, MaxNumericPrecision, scale);
        return true;
    }

    private bool MinMaxString()
    {
        var source = Operand(0);
        SetResultLength(IntrinsicTypeShapes.IsUnlimited(source) ? TypeInfo.UnlimitedLength : IntrinsicTypeShapes.MaxBytes(source));
        ResultType = TrimFlagRules.ForcesTrim(source)
            ? IntrinsicTypeShapes.ForceTrimOn(ResultType)
            : IntrinsicTypeShapes.ForceTrimOff(ResultType);
        ResultType = IntrinsicTypeShapes.KeepsNoTrim(source)
            ? TrimFlagRules.SetNoTrimOn(ResultType)
            : TrimFlagRules.SetNoTrimOff(ResultType);
        if (IntrinsicTypeShapes.IsNotNull(source) && ResultType.Xvt is TdsTypeCode.Binary or TdsTypeCode.SqlChar)
        {
            ResultType = TrimFlagRules.SetNoTrimOn(ResultType);
        }

        return true;
    }

    private bool StringAggregate()
    {
        var separator = operands[1];
        if (!separator.IsConstant && !(separator.ClassNo == ScalarClassNo.Identifier && separator.IsVariable))
        {
            errors.Report(new EngineError(8733, null, 1));
        }

        if (IntrinsicTypeShapes.IsUnlimited(separator.Type))
        {
            errors.Report(new EngineError(8734, null, 1));
        }

        SetResultLength(CastCheck.IsLargeObject(Operand(0)) ? TypeInfo.UnlimitedLength : 0x1f40);
        return TrimOn();
    }

    private bool AccumulatorState(int length)
    {
        ResultType = IntrinsicTypeShapes.WithMaxLength(TdsTypeCode.VarBinary, false, length);
        return TrimOn();
    }

    private bool TrimOn()
    {
        ResultType = TrimFlagRules.SetNoTrimOn(ResultType);
        return true;
    }

    private bool TrimThenLength(int length)
    {
        TrimOn();
        SetResultLength(length);
        return true;
    }

    private bool LengthThenTrim(int length)
    {
        SetResultLength(length);
        return TrimOn();
    }

    private bool VectorResult(bool trim)
    {
        ResultType = ResultType with { Dword4 = IntrinsicTypeShapes.VectorMarker };
        SetResultLength(IntrinsicTypeShapes.MaxBytes(Operand(0)));
        return !trim || TrimOn();
    }

    private bool VectorProperty() =>
        CastCheck.IsVector(Operand(0)) || Report(8116, 5);

    private bool BitmapProbe()
    {
        _elements[0] = new AlgTypeInfo(operands[0].Type, (byte)(_elements[0].ConversionFlags & ResetFlags), 0);
        Convert(0, TdsTypeCode.BigInt, true);
        return true;
    }

    private bool LedgerTreeAggregate()
    {
        var source = Operand(0);
        if ((IntrinsicTypeShapes.IsUnlimitedBinary(source) || IntrinsicTypeShapes.MaxBytes(source) != HashLength)
            && !Report(536, 0xb))
        {
            return false;
        }

        return LengthThenTrim(HashLength);
    }

    private bool LedgerTreeFinalize()
    {
        if (IntrinsicTypeShapes.IsUnlimitedBinary(Operand(0)) && !Report(536, 0xc))
        {
            return false;
        }

        return LengthThenTrim(HashLength);
    }

    private bool LedgerObjectHash()
    {
        if (!IntrinsicTypeShapes.IsUnlimited(Operand(0)) && !Report(536, 0xd))
        {
            return false;
        }

        ResultType = IntrinsicTypeShapes.WithMaxLength(TdsTypeCode.Binary, true, HashLength);
        return TrimOn();
    }

    private const byte ConvertedBit = 2;

    private const byte MaxNumericPrecision = 0x26;

    private const int AverageAggregate = 0xa;

    private const int HashLength = 0x20;

    private static TypeInfo WithPrecision(byte xvt, bool nullable, byte precision, byte scale)
    {
        ArgumentOutOfRangeException.ThrowIfZero(precision);
        return TypeInfoConstruction.CreateWithPrecision(xvt, nullable, precision, scale);
    }
}
