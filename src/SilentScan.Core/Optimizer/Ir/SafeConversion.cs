using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public interface ISafeConversionEnvironment
{
    bool UsesCorrectDateTimeConversion { get; }

    int CodePageOfCollation(int collationWord);
}

public static class SafeConversion
{
    private const ushort UnlimitedLength = 0xffff;

    private const int LargeObjectByteLength = 0x1fa4;

    private const int SingleDigits = 7;

    private const int DoubleDigits = 0xf;

    private const int TimeScaleLimit = 3;

    private const int OrdinalCount = 37;

    private const byte EncryptedFlag = 0x10;

    private static readonly byte[] DefaultPrecision = [0, 5, 10, 24, 53, 19, 1, 3, 19, 0, 18, 18, 0, 0, 0, 0, 0, 0, 23, 16, 10, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 10, 16, 27, 34, 0, 0];

    private static readonly byte[] DefaultScale = [0, 0, 0, 0, 0, 4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 3, 0, 4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 7, 7, 7, 0, 0];

    public static bool Check(TypeInfo from, TypeInfo to, ISafeConversionEnvironment environment)
    {
        if (IsEncrypted(from) || IsEncrypted(to))
        {
            return CheckEncrypted(from, to, environment);
        }

        if (from.Ordinal is not { } fromOrdinal || to.Ordinal is not { } toOrdinal || fromOrdinal >= OrdinalCount || toOrdinal >= OrdinalCount)
        {
            return false;
        }

        return ConversionTables.SafeConvertClass(fromOrdinal, toOrdinal) switch
        {
            1 => true,
            2 => CheckFixedPoint(from, to, toOrdinal),
            3 => MaxLength(to) >= MaxLength(from),
            4 => CheckString(from, to, fromOrdinal, toOrdinal),
            5 => TypeInfoEquality.IsEqual(from, to, false, false, true),
            6 => CheckTime(from, to, environment),
            _ => false,
        };
    }

    public static int MaxLength(TypeInfo type) =>
        type.Length == UnlimitedLength || (type.Ordinal is { } ordinal && ConversionTables.IsLargeObject(ordinal)) ? LargeObjectByteLength : type.Length;

    public static int MaxDataLength(TypeInfo type) => CastCheck.IsLargeObject(type) ? UnlimitedLength : type.Length;

    public static int Precision(TypeInfo type) =>
        type.Xvt is TdsTypeCode.UserDefined or TdsTypeCode.Xml ? DefaultPrecisionOf(type) : type.Precision;

    public static int Scale(TypeInfo type) =>
        type.Xvt is TdsTypeCode.UserDefined or TdsTypeCode.Xml ? DefaultScaleOf(type) : type.Scale;

    private static bool CheckEncrypted(TypeInfo from, TypeInfo to, ISafeConversionEnvironment environment) =>
        EncryptedCast.Check(from, to, false, environment.CodePageOfCollation, out _) == CastCheck.ImplicitAllowed && MaxLength(to) >= MaxLength(from);

    private static bool CheckFixedPoint(TypeInfo from, TypeInfo to, int toOrdinal)
    {
        var fromScale = Scale(from);
        var toScale = Scale(to);
        if (fromScale > toScale)
        {
            return false;
        }

        var spare = Precision(to) - toScale;
        var needed = Precision(from) - fromScale;
        if (toOrdinal is ConversionTables.Decimal or ConversionTables.Numeric)
        {
            return needed <= spare;
        }

        if (to.Xvt == TdsTypeCode.TinyInt)
        {
            return false;
        }

        if (to.Xvt is not (TdsTypeCode.Real or TdsTypeCode.SqlFloat))
        {
            return needed < spare;
        }

        var limit = to.Xvt == TdsTypeCode.Real ? SingleDigits : DoubleDigits;
        return Precision(from) <= limit && fromScale == 0;
    }

    private static bool CheckString(TypeInfo from, TypeInfo to, int fromOrdinal, int toOrdinal)
    {
        if (!TypeInfoEquality.IsEqualCollation(from, to))
        {
            return false;
        }

        if (!CollationClassification.IsWindowsSort(from) && IsNonUnicodeOrdinal(fromOrdinal) && IsUnicodeOrdinal(toOrdinal))
        {
            return false;
        }

        var toLength = (int)to.Length;
        if (toLength == UnlimitedLength || ConversionTables.IsLargeObject(toOrdinal))
        {
            return true;
        }

        if (CastCheck.IsLargeObject(to))
        {
            toLength = UnlimitedLength;
        }

        if (toLength < MaxDataLength(from))
        {
            return false;
        }

        if (!IsNonUnicodeOrdinal(fromOrdinal) || !IsUnicodeOrdinal(toOrdinal))
        {
            return true;
        }

        return MaxLength(to) >= MaxLength(from) * 2;
    }

    private static bool CheckTime(TypeInfo from, TypeInfo to, ISafeConversionEnvironment environment)
    {
        if (from.Xvt == TdsTypeCode.DateTime)
        {
            return to.Scale >= TimeScaleLimit && !environment.UsesCorrectDateTimeConversion;
        }

        if (to.Xvt == TdsTypeCode.SmallDateTime)
        {
            return from.Scale == 0;
        }

        if (to.Xvt == TdsTypeCode.DateTime)
        {
            return from.Scale < TimeScaleLimit && !environment.UsesCorrectDateTimeConversion;
        }

        return from.Scale <= to.Scale;
    }

    private static bool IsEncrypted(TypeInfo type) => (type.Flags & EncryptedFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined;

    private static bool IsNonUnicodeOrdinal(int ordinal) => ordinal is ConversionTables.Char or ConversionTables.VarChar or ConversionTables.Text;

    private static bool IsUnicodeOrdinal(int ordinal) => ordinal is ConversionTables.NChar or ConversionTables.NVarChar or ConversionTables.NText;

    internal static int DefaultPrecisionOf(TypeInfo type) => type.Ordinal is { } ordinal && ordinal < OrdinalCount ? DefaultPrecision[ordinal] : 0;

    internal static int DefaultScaleOf(TypeInfo type) => type.Ordinal is { } ordinal && ordinal < OrdinalCount ? DefaultScale[ordinal] : 0;
}
