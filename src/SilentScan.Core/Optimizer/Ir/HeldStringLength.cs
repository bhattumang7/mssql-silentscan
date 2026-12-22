namespace SilentScan.Core.Optimizer.Ir;

public static class HeldStringLength
{
    private const ushort LengthCap = 0x1f40;

    private const int DecimalLength = 41;

    private const int FloatLength = 23;

    private const int DefaultLength = 40;

    private const int BitLength = 1;

    private const byte UntypedCode = 0x1f;

    public static TypeInfo Fit(TypeInfo destination, TypeInfo source)
    {
        var unicode = IsUnicode(destination.Xvt);
        var length = LengthToHold(source, unicode);
        return SetLength(destination, length);
    }

    public static bool IsUnlimitedStringOrBinary(TypeInfo type) =>
        IsVariableLength(type.Xvt) && type.Length == TypeInfo.UnlimitedLength;

    private static int LengthToHold(TypeInfo source, bool unicode)
    {
        var xvt = source.Xvt;
        int count;
        switch (xvt)
        {
            case TdsTypeCode.TinyInt:
                count = 4;
                break;
            case TdsTypeCode.SmallInt:
                count = 6;
                break;
            case TdsTypeCode.SqlInt:
                count = 12;
                break;
            case TdsTypeCode.BigInt:
                count = 24;
                break;
            case TdsTypeCode.Real or TdsTypeCode.SqlFloat:
                count = FloatLength;
                break;
            case TdsTypeCode.SqlDecimal or TdsTypeCode.Numeric:
                count = DecimalLength;
                break;
            case TdsTypeCode.Bit:
                count = BitLength;
                break;
            default:
                return LengthOfOtherType(source, unicode);
        }

        return unicode ? count * 2 : count;
    }

    private static int LengthOfOtherType(TypeInfo source, bool unicode)
    {
        var xvt = source.Xvt;
        if (IsUnlimitedStringOrBinary(source))
        {
            return TypeInfo.UnlimitedLength;
        }

        if (xvt is TdsTypeCode.VarChar or TdsTypeCode.SqlChar)
        {
            var length = SafeConversion.MaxLength(source);
            return unicode ? length * 2 : length;
        }

        if (xvt is TdsTypeCode.VarBinary or TdsTypeCode.Binary or TdsTypeCode.NVarChar or TdsTypeCode.NChar)
        {
            return SafeConversion.MaxLength(source);
        }

        if (xvt is TdsTypeCode.Image or TdsTypeCode.Text or TdsTypeCode.NText || !HasTypeClass(xvt))
        {
            return LengthCap;
        }

        if (xvt is UntypedCode or 0)
        {
            return 0;
        }

        return unicode ? DefaultLength * 2 : DefaultLength;
    }

    public static TypeInfo SetLength(TypeInfo destination, int length)
    {
        if (length == TypeInfo.UnlimitedLength)
        {
            return destination with { Xvt = Unlimited(destination.Xvt), Length = TypeInfo.UnlimitedLength };
        }

        if (IsUnicode(destination.Xvt) && (length & 1) != 0)
        {
            length++;
        }

        length = Math.Min(length, LengthCap);
        if (length == 0 && IsVariableLength(destination.Xvt))
        {
            length = destination.Xvt is TdsTypeCode.NVarChar or TdsTypeCode.NChar ? 2 : 1;
        }

        return destination with { Length = (ushort)length };
    }

    private static byte Unlimited(byte xvt) => xvt switch
    {
        TdsTypeCode.Binary => TdsTypeCode.VarBinary,
        TdsTypeCode.SqlChar => TdsTypeCode.VarChar,
        TdsTypeCode.NChar => TdsTypeCode.NVarChar,
        _ => xvt,
    };

    private static bool HasTypeClass(byte xvt) => xvt switch
    {
        0 or 1 or UntypedCode or 0xfa => true,
        >= 0x22 and <= 0x24 or >= 0x28 and <= 0x2b => true,
        TdsTypeCode.TinyInt or TdsTypeCode.SmallInt or TdsTypeCode.SqlInt or TdsTypeCode.SmallDateTime or TdsTypeCode.Real
            or TdsTypeCode.Money or TdsTypeCode.DateTime or TdsTypeCode.SqlFloat or TdsTypeCode.SqlVariant or TdsTypeCode.NText
            or TdsTypeCode.Bit or TdsTypeCode.SqlDecimal or TdsTypeCode.Numeric or TdsTypeCode.SmallMoney or TdsTypeCode.BigInt
            or TdsTypeCode.VarBinary or TdsTypeCode.VarChar or TdsTypeCode.Binary or TdsTypeCode.SqlChar or TdsTypeCode.Timestamp
            or TdsTypeCode.NVarChar or TdsTypeCode.NChar => true,
        >= TdsTypeCode.UserDefined and <= TdsTypeCode.Json => true,
        _ => false,
    };

    private static bool IsUnicode(byte xvt) => xvt is TdsTypeCode.NText or TdsTypeCode.NVarChar or TdsTypeCode.NChar;

    private static bool IsVariableLength(byte xvt) =>
        xvt is TdsTypeCode.VarBinary or TdsTypeCode.VarChar or TdsTypeCode.Binary or TdsTypeCode.SqlChar or TdsTypeCode.NVarChar or TdsTypeCode.NChar;
}
