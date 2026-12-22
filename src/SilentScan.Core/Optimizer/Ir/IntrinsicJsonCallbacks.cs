namespace SilentScan.Core.Optimizer.Ir;

public abstract partial class OperatorRuleDerivation
{
    private const int Utf8Collation = 0x40888;

    private const byte UnlimitedDecimalDefault = 0xff;

    private bool? Json(IntrinsicCallbackKind kind) => kind switch
    {
        IntrinsicCallbackKind.IsJson => IsJson(),
        IntrinsicCallbackKind.JsonQuery => JsonQuery(),
        IntrinsicCallbackKind.JsonModify => JsonModify(),
        IntrinsicCallbackKind.JsonPathExists => JsonPathExists(),
        IntrinsicCallbackKind.JsonContains => JsonContains(),
        IntrinsicCallbackKind.JsonValue => JsonValue(),
        IntrinsicCallbackKind.JsonConstructorAggregate => JsonConstructor(),
        IntrinsicCallbackKind.FeedbackDataJson => FeedbackData(),
        _ => null,
    };

    private void TargetLimitedUtf8(int index)
    {
        var type = Operand(index);
        if (!IntrinsicTypeShapes.IsUnlimitedNarrow(type)
            && type.Xvt is not (TdsTypeCode.UserDefined or TdsTypeCode.Xml)
            && type.CollationWord == Utf8Collation)
        {
            return;
        }

        var limited = IntrinsicTypeShapes.WithLength(type, LargeLength);
        _elements[index] = _elements[index] with
        {
            Type = IntrinsicTypeShapes.WithCollation(limited, Utf8Collation),
            ConversionFlags = (byte)(_elements[index].ConversionFlags | LimitedOnlyBit | ConvertedBit),
        };
    }

    private bool IsJson()
    {
        MakeUnlimited(0);
        return true;
    }

    private bool JsonQuery()
    {
        if (operands[0].Type.Xvt == TdsTypeCode.Json)
        {
            TargetLimitedUtf8(1);
            return true;
        }

        LimitUnlimitedNational(1);
        if (IntrinsicTypeShapes.IsUnlimited(Operand(0)))
        {
            SetResultLength(TypeInfo.UnlimitedLength);
        }

        ResultType = IntrinsicTypeShapes.WithCollation(ResultType, IntrinsicTypeShapes.CollationOf(Operand(0)));
        ResultType = IntrinsicTypeShapes.MarkJson(ResultType);
        return true;
    }

    private bool JsonModify()
    {
        MakeUnlimited(2);
        if (operands[0].Type.Xvt == TdsTypeCode.Json)
        {
            TargetLimitedUtf8(1);
            var value = Operand(2);
            if (IntrinsicTypeShapes.IsNarrowString(value.Xvt)
                && (value.Xvt is TdsTypeCode.UserDefined or TdsTypeCode.Xml || value.CollationWord != Utf8Collation))
            {
                var unlimited = IntrinsicTypeShapes.WithLength(value, TypeInfo.UnlimitedLength);
                Change(2, IntrinsicTypeShapes.WithCollation(unlimited, Utf8Collation), ConvertedBit);
            }

            return true;
        }

        LimitUnlimitedNational(1);
        MakeUnlimited(0);
        SetResultLength(TypeInfo.UnlimitedLength);
        ResultType = IntrinsicTypeShapes.WithCollation(ResultType, IntrinsicTypeShapes.CollationOf(Operand(0)));
        ResultType = IntrinsicTypeShapes.MarkJson(ResultType);
        return true;
    }

    private bool JsonPathExists()
    {
        var document = operands[0].Type;
        if (document.Xvt == TdsTypeCode.Json)
        {
            TargetLimitedUtf8(1);
            return true;
        }

        LimitUnlimitedNational(1);
        if (IntrinsicTypeShapes.IsUnlimitedNarrow(document))
        {
            Convert(0, TdsTypeCode.NVarChar, true);
        }

        return true;
    }

    private bool JsonContains()
    {
        var searched = operands[1];
        var mode = operands[3];
        if (mode.IsConstant)
        {
            var type = searched.Type;
            var oversized = false;
            if (JsonContainsPatternToNationalEnabled && !IntrinsicTypeShapes.IsNationalString(type.Xvt))
            {
                if (IntrinsicTypeShapes.IsNarrowString(type.Xvt) && searched.IsConstant)
                {
                    oversized = CastCheck.IsLargeObject(type) || unchecked((uint)searched.Folded.ByteLength) > 0xfa0;
                }
            }
            else
            {
                oversized = CastCheck.IsLargeObject(type);
            }

            if (IntrinsicTypeShapes.IsStringColumnType(type.Xvt) && mode.Folded.Value == 1 && oversized)
            {
                errors.Report(new EngineError(13686, null, 1));
            }
        }

        TargetLimitedUtf8(2);
        return true;
    }

    private bool JsonValue()
    {
        var document = operands[0].Type;
        var returning = operands[2].Folded.Value;
        var code = unchecked((byte)((uint)returning >> 24));
        if (JsonValueReturningEnabled && code != 0)
        {
            return JsonValueReturning(document, returning, code);
        }

        ResultType = IntrinsicTypeShapes.WithCollation(ResultType, IntrinsicTypeShapes.CollationOf(Operand(0)));
        if (document.Xvt == TdsTypeCode.Json)
        {
            ResultType = IntrinsicTypeShapes.WithCollation(ResultType, DefaultCollationWord);
            TargetLimitedUtf8(1);
            return true;
        }

        LimitUnlimitedNational(1);
        if (IntrinsicTypeShapes.IsUnlimitedNarrow(document))
        {
            Convert(0, TdsTypeCode.NVarChar, true);
        }

        return true;
    }

    private bool JsonValueReturning(TypeInfo document, int returning, byte code)
    {
        var scale = returning & 0xff;
        int length = unchecked((short)((uint)returning >> 8));
        var numeric = code is TdsTypeCode.SqlDecimal or TdsTypeCode.Numeric;
        var character = code is TdsTypeCode.VarChar or TdsTypeCode.NVarChar or TdsTypeCode.SqlChar or TdsTypeCode.NChar;
        var plain = code is TdsTypeCode.SqlInt or TdsTypeCode.TinyInt or TdsTypeCode.SmallInt or TdsTypeCode.BigInt
            or TdsTypeCode.Real or TdsTypeCode.Bit or TdsTypeCode.Date;
        var scaled = code == TdsTypeCode.SqlFloat || IntrinsicTypeShapes.IsVarTime(code);
        var defaultScale = scale == UnlimitedDecimalDefault;
        var accepted = (plain && length == 0 && defaultScale)
            || (character && length != 0 && defaultScale)
            || (scaled && (IntrinsicTypeShapes.IsVarTime(code) ? length == 0 : defaultScale))
            || numeric;
        if (document.Xvt != TdsTypeCode.Json || !accepted)
        {
            return Fail(102, 1);
        }

        var nullable = !IntrinsicTypeShapes.IsNotNull(ResultType);
        if (plain)
        {
            ResultType = TypeInfoConstruction.Create(code, nullable);
        }
        else if (character)
        {
            if (IntrinsicTypeShapes.IsNationalString(code) && length != -1)
            {
                length *= 2;
            }

            if (length > LargeLength)
            {
                errors.Report(new EngineError(131, null, 3));
            }

            ResultType = IntrinsicTypeShapes.WithMaxLengthAndCollation(
                code, nullable, unchecked((ushort)length), DefaultCollationWord);
        }
        else if (code == TdsTypeCode.SqlFloat)
        {
            if (length is >= 1 and <= 0x18)
            {
                ResultType = TypeInfoConstruction.Create(TdsTypeCode.Real, nullable);
            }
            else if (length == 0 || unchecked((uint)(length - 0x19)) <= 0x1c)
            {
                ResultType = TypeInfoConstruction.Create(TdsTypeCode.SqlFloat, nullable);
            }
            else if (!Report(102, 1))
            {
                return false;
            }
        }
        else if (scaled)
        {
            ResultType = TypeInfoConstruction.CreateWithTimeScale(code, nullable, (byte)(defaultScale ? MaxTimeScale : scale));
        }
        else
        {
            var precision = unchecked((byte)length);
            var numericScale = unchecked((byte)scale);
            if (length == 0)
            {
                precision = 18;
                numericScale = defaultScale ? (byte)0 : numericScale;
            }
            else if (defaultScale)
            {
                precision = precision < MaxNumericPrecision ? precision : MaxNumericPrecision;
                numericScale = 0;
            }

            ResultType = WithPrecision(code, nullable, precision, numericScale);
        }

        TargetLimitedUtf8(1);
        return true;
    }

    private bool JsonConstructor()
    {
        LengthThenTrim(TypeInfo.UnlimitedLength);
        ResultType = IntrinsicTypeShapes.MarkJson(ResultType);
        return true;
    }

    private bool FeedbackData()
    {
        SetResultLength(TypeInfo.UnlimitedLength);
        ResultType = IntrinsicTypeShapes.MarkJson(ResultType);
        return true;
    }
}
