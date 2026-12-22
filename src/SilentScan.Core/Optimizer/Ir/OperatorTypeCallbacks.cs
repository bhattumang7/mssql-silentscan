using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct OperatorCallbackResult(bool Succeeded, int ErrorNumber);

public static class OperatorTypeCallbacks
{
    public const int LargeObjectComparisonRefused = 306;

    public const int XmlComparisonRefused = 305;

    public const int JsonComparisonRefused = 13636;

    public const int NotEqualKind = 5;

    public const int EqualKind = 2;

    public const int NullTestKind = 0x25;

    public const int NullTestNegatedKind = 0x42;

    public const int XmlExemptIntrinsic = 0x11c;

    private const int IntrinsicClass = 0x58;

    private const int MaxPrecision = 0x26;

    private const byte NotNullBit = 1;

    private const byte ConversionDefaultedFlag = 1;

    private const byte CastFlag = 2;

    private const int WidenedByteLimit = 0x1f40;

    public static OperatorCallbackResult LargeObjectComparison(int operatorKind, bool ansiNullsOn, bool raise, ref TypeInfo resultType)
    {
        if ((operatorKind == EqualKind || operatorKind == NotEqualKind) && ansiNullsOn)
        {
            return new OperatorCallbackResult(false, raise ? LargeObjectComparisonRefused : 0);
        }

        resultType = TypeInfoConstruction.Create(resultType.Xvt, (resultType.Flags & NotNullBit) == 0);
        return new OperatorCallbackResult(true, 0);
    }

    public static OperatorCallbackResult XmlComparison(int operatorClass, int intrinsicId, int operatorKind, bool raise)
    {
        if (operatorClass == IntrinsicClass && intrinsicId == XmlExemptIntrinsic)
        {
            return new OperatorCallbackResult(true, 0);
        }

        if (operatorKind == NullTestNegatedKind || operatorKind == NullTestKind)
        {
            return new OperatorCallbackResult(true, 0);
        }

        return raise ? new OperatorCallbackResult(true, XmlComparisonRefused) : new OperatorCallbackResult(false, 0);
    }

    public static OperatorCallbackResult JsonComparison(int operatorKind, bool raise)
    {
        if (operatorKind == NullTestNegatedKind || operatorKind == NullTestKind)
        {
            return new OperatorCallbackResult(true, 0);
        }

        return raise ? new OperatorCallbackResult(true, JsonComparisonRefused) : new OperatorCallbackResult(false, 0);
    }

    public static OperatorCallbackResult NumericComparison(AlgTypeInfo[] operands, TypeInfo firstChildType, TypeInfo secondChildType)
    {
        for (var index = 0; index < 2; index++)
        {
            if ((operands[index].ConversionFlags & ConversionDefaultedFlag) != 0)
            {
                var other = operands[1 - index].Type;
                operands[index] = SetNumericPrecisionAndScale(operands[index], (byte)SafeConversion.Precision(other), (byte)SafeConversion.Scale(other));
            }
        }

        var first = operands[0].Type;
        var second = operands[1].Type;
        var scale = (byte)SafeConversion.Scale((byte)SafeConversion.Scale(first) <= (byte)SafeConversion.Scale(second) ? second : first);
        var secondDigits = (byte)SafeConversion.Precision(second) - (byte)SafeConversion.Scale(second);
        var firstDigits = (byte)SafeConversion.Precision(first) - (byte)SafeConversion.Scale(first);
        var wider = firstDigits > secondDigits ? first : second;
        var digits = (byte)((byte)SafeConversion.Precision(wider) - (byte)SafeConversion.Scale(wider));
        var total = (byte)(digits + scale);
        var precision = total > MaxPrecision ? MaxPrecision : total;
        if (precision - digits < scale)
        {
            scale = (byte)(precision - digits);
        }

        if (!IsNumeric(firstChildType))
        {
            operands[0] = SetNumericPrecisionAndScale(operands[0], (byte)precision, scale);
        }

        if (!IsNumeric(secondChildType))
        {
            operands[1] = SetNumericPrecisionAndScale(operands[1], (byte)precision, scale);
        }

        return new OperatorCallbackResult(true, 0);
    }

    public static AlgTypeInfo SetNumericPrecisionAndScale(AlgTypeInfo element, byte precision, byte scale)
    {
        ArgumentOutOfRangeException.ThrowIfZero(precision);
        var nullable = (element.Type.Flags & NotNullBit) == 0;
        var type = TypeInfoConstruction.CreateWithPrecision(element.Type.Xvt, nullable, precision, scale);
        return element with { Type = type, ConversionFlags = (byte)(element.ConversionFlags | CastFlag) };
    }

    public static bool SmallIntegerComparisonWidens(RuleOperand first, RuleOperand second)
    {
        var firstIsSmall = (byte)((first.Type.Xvt - TdsTypeCode.TinyInt) & 0xfb) == 0;
        var small = firstIsSmall ? first : second;
        var other = firstIsSmall ? second : first;
        if (small.ClassNo != ScalarClassNo.Constant && !small.IsVariable)
        {
            return false;
        }

        return other.Type.Ordinal is { } ordinal && (ConversionTables.IsString(ordinal) || ConversionTables.IsWideString(ordinal) || ConversionTables.IsBinary(ordinal));
    }

    public static OperatorCallbackResult UnicodeStringComparison(AlgTypeInfo[] operands, TypeInfo firstChildType, TypeInfo secondChildType)
    {
        operands[1] = WidenToUnlimited(operands[0], operands[1], secondChildType);
        operands[0] = WidenToUnlimited(operands[1], operands[0], firstChildType);
        return new OperatorCallbackResult(true, 0);
    }

    public static AlgTypeInfo WidenToUnlimited(AlgTypeInfo large, AlgTypeInfo converted, TypeInfo other)
    {
        if (!CastCheck.IsLargeObject(large.Type))
        {
            return converted;
        }

        if (CastCheck.IsLargeObject(converted.Type) || (converted.ConversionFlags & CastFlag) == 0)
        {
            return converted;
        }

        if (other.Ordinal is not { } otherOrdinal || !ConversionTables.IsString(otherOrdinal))
        {
            return converted;
        }

        if (converted.Type.Ordinal is not { } ordinal || !ConversionTables.IsWideString(ordinal))
        {
            return converted;
        }

        if ((long)SafeConversion.MaxLength(other) * 2 <= WidenedByteLimit)
        {
            return converted;
        }

        return converted with { Type = HeldStringLength.SetLength(converted.Type, TypeInfo.UnlimitedLength) };
    }

    private static bool IsNumeric(TypeInfo type) => type.Ordinal is ConversionTables.Decimal or ConversionTables.Numeric;
}
