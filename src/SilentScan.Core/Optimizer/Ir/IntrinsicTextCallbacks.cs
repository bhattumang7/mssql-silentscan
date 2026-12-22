namespace SilentScan.Core.Optimizer.Ir;

public abstract partial class OperatorRuleDerivation
{
    private const int LargeLength = 0x1f40;

    private const byte LimitedBit = 6;

    private const byte LimitedOnlyBit = 4;

    private const int Utf8CodePageNumber = 65001;

    private bool? Text(IntrinsicCallbackKind kind) => kind switch
    {
        IntrinsicCallbackKind.ParseStrings => ParseStrings(0, 2),
        IntrinsicCallbackKind.ReplicaState => ParseStrings(0, 3),
        IntrinsicCallbackKind.FormatStrings => FormatStrings(),
        IntrinsicCallbackKind.TrimOneArgumentLength => ResultFromFirst(),
        IntrinsicCallbackKind.TrimLength => TrimLength(),
        IntrinsicCallbackKind.OuterTrimLength => OuterTrimLength(),
        IntrinsicCallbackKind.TextValid => TextValid(),
        IntrinsicCallbackKind.Utf8Length => Utf8Length(),
        IntrinsicCallbackKind.Utf8Substring => Utf8Substring(),
        IntrinsicCallbackKind.Utf8ToNationalString => Utf8ToNational(),
        IntrinsicCallbackKind.NationalStringToUtf8 => NationalToUtf8(),
        IntrinsicCallbackKind.TertiaryWeights => TertiaryWeights(),
        IntrinsicCallbackKind.Concatenation => Concatenation(),
        IntrinsicCallbackKind.UpperLower => UpperLower(),
        IntrinsicCallbackKind.Space => Space(),
        IntrinsicCallbackKind.NumberToString => NumberToString(),
        IntrinsicCallbackKind.Replicate => Replicate(),
        IntrinsicCallbackKind.Stuff => Stuff(),
        IntrinsicCallbackKind.LeftRight => LeftRight(),
        IntrinsicCallbackKind.Substring => Substring(),
        IntrinsicCallbackKind.Like => Like(),
        IntrinsicCallbackKind.PatternPosition => PatternPosition(),
        IntrinsicCallbackKind.Replace => Replace(),
        IntrinsicCallbackKind.Translate => Translate(),
        IntrinsicCallbackKind.Escape => Escape(),
        IntrinsicCallbackKind.Unistr => Unistr(),
        IntrinsicCallbackKind.NationalCharacter => NationalCharacter(),
        IntrinsicCallbackKind.ServerVersion => ServerVersion(),
        IntrinsicCallbackKind.PartialUpdate => PartialUpdate(),
        IntrinsicCallbackKind.FuzzyStringMatching => FuzzyStringMatching(),
        IntrinsicCallbackKind.PartFromGraphIdentifier => PartFromGraphIdentifier(),
        IntrinsicCallbackKind.Base64Encode => Base64Encode(),
        IntrinsicCallbackKind.Base64Decode => Base64Decode(),
        _ => null,
    };

    private void LimitUnlimitedNational(int index)
    {
        if (IntrinsicTypeShapes.IsUnlimited(Operand(index)))
        {
            Change(index, IntrinsicTypeShapes.WithLength(Operand(index), LargeLength), LimitedBit);
        }
    }

    private void MakeUnlimited(int index)
    {
        if (IntrinsicTypeShapes.IsLimited(Operand(index)))
        {
            var variable = IntrinsicTypeShapes.SetVariable(Operand(index));
            Change(index, IntrinsicTypeShapes.WithLength(variable, TypeInfo.UnlimitedLength), ConvertedBit);
        }
    }

    private static int UnlimitedOrMaxBytes(TypeInfo type) =>
        IntrinsicTypeShapes.IsUnlimited(type) ? TypeInfo.UnlimitedLength : IntrinsicTypeShapes.MaxBytes(type);

    private static TypeInfo BigIntFor(TypeInfo source) => TypeInfoConstruction.Create(TdsTypeCode.BigInt, !IntrinsicTypeShapes.IsNotNull(source));

    private void WidenOperandToBigInt(int index) =>
        Change(index, BigIntFor(Operand(index)), ConvertedBit);

    private bool Converted(int index) => (_elements[index].ConversionFlags & ConvertedBit) != 0;

    private bool ParseStrings(int first, int count)
    {
        for (var index = first; index < first + count; index++)
        {
            LimitUnlimitedNational(index);
        }

        return true;
    }

    private bool FormatStrings()
    {
        ParseStrings(1, 2);
        SetResultLength(LargeLength);
        return true;
    }

    private bool ResultFromFirst()
    {
        SetResultLength(UnlimitedOrMaxBytes(Operand(0)));
        return true;
    }

    private bool TrimLength()
    {
        var count = operands.Count;
        SetResultLength(UnlimitedOrMaxBytes(Operand(count - 1)));
        return !IntrinsicTypeShapes.IsUnlimited(Operand(count - 2)) || Report(536, 7);
    }

    private bool OuterTrimLength()
    {
        SetResultLength(UnlimitedOrMaxBytes(Operand(0)));
        return !IntrinsicTypeShapes.IsUnlimited(Operand(1)) || Report(536, 0xf);
    }

    private bool TextValid()
    {
        if (IntrinsicTypeShapes.MaxBytes(Operand(1)) != 0x10)
        {
            Change(1, IntrinsicTypeShapes.WithLength(Operand(1), 0x10), ConvertedBit);
        }

        return true;
    }

    private bool Utf8Length()
    {
        if (IntrinsicTypeShapes.IsUnlimited(Operand(0)))
        {
            errors.Report(new EngineError(8736, null, 3));
        }

        return true;
    }

    private bool Utf8Substring()
    {
        if (IntrinsicTypeShapes.IsUnlimited(Operand(0)))
        {
            errors.Report(new EngineError(8736, null, 2));
        }

        SetResultLength(IntrinsicTypeShapes.MaxBytes(Operand(0)));
        return true;
    }

    private bool Utf8ToNational()
    {
        var source = Operand(0);
        int length = TypeInfo.UnlimitedLength;
        if (!IntrinsicTypeShapes.IsUnlimitedBinary(source))
        {
            var doubled = (long)IntrinsicTypeShapes.MaxBytes(source) * 2;
            length = doubled > LargeLength ? LargeLength : (int)doubled;
        }

        SetResultLength(length);
        return true;
    }

    private bool NationalToUtf8()
    {
        var source = Operand(0);
        if (IntrinsicTypeShapes.IsUnlimited(source))
        {
            errors.Report(new EngineError(8736, null, 4));
        }

        var scaled = (int)(IntrinsicTypeShapes.MaxBytes(source) * 1.5);
        SetResultLength(scaled > LargeLength ? LargeLength : scaled);
        return true;
    }

    private bool TertiaryWeights()
    {
        var source = Operand(0);
        int length = TypeInfo.UnlimitedLength;
        if (!IntrinsicTypeShapes.IsUnlimited(source))
        {
            var doubled = IntrinsicTypeShapes.MaxBytes(source) * 2;
            length = doubled >= LargeLength ? LargeLength : doubled;
        }

        SetResultLength(length);
        return true;
    }

    private bool Concatenation()
    {
        var first = Operand(0);
        var second = Operand(1);
        int length = TypeInfo.UnlimitedLength;
        if (!CastCheck.IsLargeObject(first) && !CastCheck.IsLargeObject(second))
        {
            var sum = IntrinsicTypeShapes.MaxBytes(second) + IntrinsicTypeShapes.MaxBytes(first);
            length = sum > LargeLength ? LargeLength : sum;
        }

        if (OperatorRuleDerivation.IsVariable(first) || OperatorRuleDerivation.IsVariable(second) || length == TypeInfo.UnlimitedLength)
        {
            ResultType = IntrinsicTypeShapes.SetVariable(ResultType);
        }

        var noTrim = IntrinsicTypeShapes.KeepsNoTrim(ResultType);
        var nullable = !IntrinsicTypeShapes.IsNotNull(first) || !IntrinsicTypeShapes.IsNotNull(second);
        ResultType = IntrinsicTypeShapes.ConcatenationResult(ResultType, nullable, length);
        if (noTrim)
        {
            ResultType = TrimFlagRules.SetNoTrimOn(ResultType);
        }

        if (!TrimFlagRules.ForcesTrim(first) || !TrimFlagRules.ForcesTrim(second))
        {
            ResultType = IntrinsicTypeShapes.ForceTrimOff(ResultType);
        }

        return true;
    }

    private bool UpperLower()
    {
        var source = Operand(0);
        SetResultLength(IntrinsicTypeShapes.IsUnlimitedNarrow(source)
            ? TypeInfo.UnlimitedLength
            : IntrinsicTypeShapes.MaxBytes(source) * MaxBytesPerCharacter(source.CollationWord));
        return true;
    }

    private static int ClampedCount(int value) => value <= LargeLength ? Math.Max(value, 0) : LargeLength;

    private bool Space()
    {
        var count = operands[0];
        SetResultLength(count.IsConstant && !Converted(0) ? ClampedCount(count.Folded.Value) : LargeLength);
        return TrimOn();
    }

    private bool NumberToString()
    {
        var length = operands[1];
        var held = LargeLength;
        if (length.IsConstant)
        {
            if (length.Folded.Tag == NullConstantTag)
            {
                held = 10;
            }
            else if (!Converted(1))
            {
                held = ClampedCount(length.Folded.Value);
            }
        }

        SetResultLength(held);
        return true;
    }

    private bool Replicate()
    {
        var source = Operand(0);
        if (IntrinsicTypeShapes.IsUnlimited(source))
        {
            SetResultLength(TypeInfo.UnlimitedLength);
            WidenOperandToBigInt(1);
            return true;
        }

        var times = operands[1];
        var length = LargeLength;
        if (times.IsConstant && !Converted(1))
        {
            var width = IntrinsicTypeShapes.MaxBytes(source);
            var count = times.Folded.Value;
            if (width == 0 || count <= 0)
            {
                length = 2;
            }
            else if (count <= LargeLength / width)
            {
                length = unchecked((ushort)(width * (ushort)count));
            }
        }

        SetResultLength(length);
        return true;
    }

    private bool Stuff()
    {
        if (IntrinsicTypeShapes.IsUnlimited(Operand(0)) || IntrinsicTypeShapes.IsUnlimited(Operand(3)))
        {
            SetResultLength(TypeInfo.UnlimitedLength);
            WidenOperandToBigInt(1);
            WidenOperandToBigInt(2);
            if (!IntrinsicTypeShapes.IsUnlimited(Operand(0)))
            {
                Change(0, IntrinsicTypeShapes.WithLength(Operand(0), TypeInfo.UnlimitedLength), ConvertedBit);
            }

            return true;
        }

        SetResultLength(StuffLength());
        return true;
    }

    private int StuffLength()
    {
        var start = operands[1];
        var deleted = operands[2];
        if (!start.IsConstant || Converted(1) || !deleted.IsConstant || Converted(2))
        {
            return LargeLength;
        }

        var source = Operand(0);
        var unicode = IntrinsicTypeShapes.IsUnicodeFamily(source.Xvt);
        var unit = unicode ? 2 : 1;
        var offset = unchecked(unit * start.Folded.Value);
        var removed = unchecked(unit * deleted.Folded.Value);
        var inserted = IntrinsicTypeShapes.MaxBytes(Operand(3));
        var width = IntrinsicTypeShapes.MaxBytes(source);
        if (offset > width)
        {
            return LargeLength;
        }

        var expanded = false;
        if (unicode)
        {
            if (IntrinsicTypeShapes.IsVariationSelectorAware(source.CollationWord))
            {
                offset = unchecked(offset << 2);
                expanded = true;
            }
            else if (IntrinsicTypeShapes.IsSurrogateAware(source.CollationWord))
            {
                offset = unchecked(offset + offset);
                expanded = true;
            }
        }
        else if (IntrinsicTypeShapes.IsNarrowString(source.Xvt))
        {
            offset = unchecked(offset * MaxBytesPerCharacter(source.CollationWord));
            expanded = true;
        }

        if (expanded && offset > width)
        {
            removed = 0;
        }
        else
        {
            var available = unchecked(width - offset + unit);
            if (removed >= available)
            {
                removed = available;
            }
        }

        var total = unchecked(inserted - removed + width);
        return total > LargeLength ? LargeLength : Math.Max(total, 0);
    }

    private int CharactersToBytes(int count, int width, TypeInfo type, int collationWord, int narrowCollationWord)
    {
        if (IntrinsicTypeShapes.IsUnicodeFamily(type.Xvt) && count < width)
        {
            var factor = 2;
            if (IntrinsicTypeShapes.IsVariationSelectorAware(collationWord))
            {
                factor = 8;
            }
            else if (IntrinsicTypeShapes.IsSurrogateAware(collationWord))
            {
                factor = 4;
            }

            return (ulong)((long)count * factor) >= (ulong)width ? width : unchecked((ushort)(count * factor));
        }

        if (count >= width)
        {
            return width;
        }

        if (!IntrinsicTypeShapes.IsNarrowString(type.Xvt))
        {
            return unchecked((ushort)count);
        }

        var perCharacter = MaxBytesPerCharacter(narrowCollationWord);
        return unchecked(perCharacter * count) < width ? unchecked((ushort)((ushort)perCharacter * (ushort)count)) : width;
    }

    private bool LeftRight()
    {
        var source = Operand(0);
        if (IntrinsicTypeShapes.IsUnlimited(source))
        {
            SetResultLength(TypeInfo.UnlimitedLength);
            WidenOperandToBigInt(1);
            return true;
        }

        var width = IntrinsicTypeShapes.MaxBytes(source);
        var length = width;
        var count = operands[1];
        if (count.IsConstant && !Converted(1))
        {
            if (count.Folded.Value < 0)
            {
                return Fail(536, 6);
            }

            length = CharactersToBytes(count.Folded.Value, width, source, source.CollationWord, source.CollationWord);
        }

        SetResultLength(length);
        return true;
    }

    private bool Substring()
    {
        var source = Operand(0);
        if (IntrinsicTypeShapes.IsUnlimited(source))
        {
            SetResultLength(TypeInfo.UnlimitedLength);
            WidenOperandToBigInt(1);
            WidenOperandToBigInt(2);
            return true;
        }

        var width = source.Xvt is TdsTypeCode.Image or TdsTypeCode.Text or TdsTypeCode.NText ? LargeLength : IntrinsicTypeShapes.MaxBytes(source);
        SetResultLength(width);
        var length = width;
        var count = operands[2];
        if (count.IsConstant && !Converted(2))
        {
            if (count.Folded.Value < 0)
            {
                return Fail(536, 8);
            }

            length = CharactersToBytes(
                count.Folded.Value, width, ResultType, ResultType.CollationWord, source.CollationWord);
        }

        SetResultLength(length);
        ResultType = IntrinsicTypeShapes.ForceTrimOff(ResultType);
        return true;
    }

    private bool Like()
    {
        var escape = operands[2];
        var hasEscape = !(escape.IsConstant && escape.Folded.Tag == NullConstantTag);
        if (Operand(0).Xvt == TdsTypeCode.Image)
        {
            return !hasEscape || Fail(403, 3);
        }

        LimitUnlimitedNational(1);
        if (!hasEscape || IntrinsicTypeShapes.IsLimitedCharacterString(escape.Type))
        {
            return true;
        }

        var target = Operand(2);
        int length;
        if (escape.Type.Xvt is TdsTypeCode.VarBinary or TdsTypeCode.Binary || IntrinsicTypeShapes.IsCharacterType(escape.Type.Xvt))
        {
            int perCharacter;
            if (!IntrinsicTypeShapes.IsUnicodeFamily(target.Xvt))
            {
                perCharacter = MaxBytesPerCharacter(target.CollationWord);
            }
            else if (IntrinsicTypeShapes.IsVariationSelectorAware(target.CollationWord))
            {
                perCharacter = 8;
            }
            else
            {
                perCharacter = IntrinsicTypeShapes.IsSurrogateAware(target.CollationWord) ? 4 : 2;
            }

            length = Math.Min(IntrinsicTypeShapes.MaxBytes(escape.Type), perCharacter * 2);
        }
        else
        {
            length = IntrinsicTypeShapes.IsUnicodeFamily(target.Xvt) ? 2 : 1;
        }

        Change(2, IntrinsicTypeShapes.WithLength(target, length), ConvertedBit);
        return true;
    }

    private bool PatternPosition()
    {
        LimitUnlimitedNational(0);
        if (!IntrinsicTypeShapes.IsUnlimited(Operand(1)))
        {
            return true;
        }

        ResultType = BigIntFor(ResultType);
        if (operands.Count > 2)
        {
            WidenOperandToBigInt(2);
        }

        return true;
    }

    private bool Replace()
    {
        LimitUnlimitedNational(1);
        if (IntrinsicTypeShapes.IsUnlimited(Operand(0)))
        {
            SetResultLength(TypeInfo.UnlimitedLength);
            MakeUnlimited(2);
            return true;
        }

        LimitUnlimitedNational(2);
        SetResultLength(LargeLength);
        return true;
    }

    private bool Translate()
    {
        if (IntrinsicTypeShapes.IsUnlimited(Operand(1)))
        {
            Change(1, IntrinsicTypeShapes.WithLength(Operand(1), LargeLength), ConvertedBit);
            Change(2, Operand(2), LimitedOnlyBit);
        }

        if (IntrinsicTypeShapes.IsUnlimited(Operand(2)))
        {
            Change(2, IntrinsicTypeShapes.WithLength(Operand(2), LargeLength), LimitedBit);
        }

        SetResultLength(IntrinsicTypeShapes.IsUnlimited(Operand(0)) ? TypeInfo.UnlimitedLength : LargeLength);
        return true;
    }

    private bool Escape()
    {
        LimitUnlimitedNational(1);
        MakeUnlimited(0);
        SetResultLength(TypeInfo.UnlimitedLength);
        ResultType = IntrinsicTypeShapes.WithCollation(ResultType, IntrinsicTypeShapes.CollationOf(Operand(0)));
        return true;
    }

    private bool Unistr()
    {
        var source = Operand(0);
        SetResultLength(UnlimitedOrMaxBytes(source));
        var checks = UnistrCodePageCheckEnabled;
        if (checks
            && IntrinsicTypeShapes.IsNarrowString(source.Xvt)
            && ((ISafeConversionEnvironment)ConversionEnvironment(0)).CodePageOfCollation(source.CollationWord) != Utf8CodePageNumber
            && !Report(9844, 4))
        {
            return false;
        }

        LimitUnlimitedNational(1);
        var escape = operands[1];
        if (!checks || !escape.IsConstant || Converted(1) || escape.Folded.Tag is NullConstantTag or ConstantVariantTag.Absent)
        {
            return true;
        }

        if (escape.Folded.ByteLength == 2 && unchecked((ushort)(escape.Folded.Text![0] - 0x20)) <= 0x5e)
        {
            return true;
        }

        return Report(9845, 4);
    }

    private bool NationalCharacter()
    {
        var current = ResultType;
        var surrogate = IntrinsicTypeShapes.IsSurrogateAware(current.CollationWord);
        ResultType = IntrinsicTypeShapes.WithMaxLengthAndCollation(
            surrogate ? TdsTypeCode.NVarChar : TdsTypeCode.NChar,
            !IntrinsicTypeShapes.IsNotNull(current),
            surrogate ? 4 : 2,
            IntrinsicTypeShapes.CollationOf(current));
        return true;
    }

    private bool ServerVersion()
    {
        var collation = IntrinsicTypeShapes.CollationOf(ResultType);
        var built = IntrinsicTypeShapes.WithMaxLengthAndCollation(TdsTypeCode.NVarChar, true, 600, -1);
        ResultType = IntrinsicTypeShapes.WithCollation(built, collation);
        return true;
    }

    private bool PartialUpdate()
    {
        ResultType = Operand(0);
        if (!IntrinsicTypeShapes.IsUnlimited(Operand(1))
            && !SafeConversion.Check(operands[1].Type, Operand(1), ConversionEnvironment(1)))
        {
            var variable = IntrinsicTypeShapes.SetVariable(Operand(1));
            Change(1, IntrinsicTypeShapes.WithLength(variable, TypeInfo.UnlimitedLength), ConvertedBit);
        }

        var written = Operand(1);
        if (TypeInfoConstruction.IsCharacterOrEncryptedCharacter(written) && !TypeInfoEquality.IsEqualCollation(written, ResultType))
        {
            Change(1, IntrinsicTypeShapes.WithCollation(written, IntrinsicTypeShapes.CollationOf(ResultType)), ConvertedBit);
        }

        return true;
    }

    private bool FuzzyStringMatching()
    {
        if (!IntrinsicTypeShapes.IsLimitedCharacterString(Operand(0)) && !Report(8116, 0xa))
        {
            return false;
        }

        return IntrinsicTypeShapes.IsLimitedCharacterString(Operand(1)) || Report(8116, 0xb);
    }

    private bool PartFromGraphIdentifier() =>
        !IntrinsicTypeShapes.IsUnlimited(Operand(0)) || Report(536, 9);

    private bool Base64Encode()
    {
        var source = Operand(0);
        int length;
        if (IntrinsicTypeShapes.IsUnlimited(source))
        {
            length = TypeInfo.UnlimitedLength;
        }
        else if (IntrinsicTypeShapes.MaxBytes(source) <= 0x1770)
        {
            length = LargeLength;
        }
        else
        {
            length = TypeInfo.UnlimitedLength;
            Change(0, IntrinsicTypeShapes.WithLength(source, length), ConvertedBit);
        }

        SetResultLength(length);
        var flag = operands[1];
        if (flag.IsConstant && flag.Folded.Tag is NullConstantTag or ConstantVariantTag.Absent)
        {
            flag.Constant = flag.Folded with { Tag = 0 };
            flag.Constant = flag.Folded with { Value = flag.Folded.Value & ~0xff };
        }

        return true;
    }

    private bool Base64Decode()
    {
        SetResultLength(IntrinsicTypeShapes.IsUnlimited(Operand(0)) ? TypeInfo.UnlimitedLength : LargeLength);
        return true;
    }
}
