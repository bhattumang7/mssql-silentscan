using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public static class TypeClassPredicates
{
    private const byte ForceTrimFlag = 4;

    private const byte EncryptedFlag = 0x10;

    private const uint LastSystemClrTypeId = 0x100;

    private const uint FirstSpatialTypeId = 0x81;

    private const uint SecondSpatialTypeId = 0x82;

    public static TypeInfo SetForceTrimOn(TypeInfo type)
    {
        var ordinal = OrdinalOf(type.Xvt);
        if (ordinal is not (ConversionTables.Binary or ConversionTables.Char or ConversionTables.VarBinary or ConversionTables.VarChar))
        {
            return type;
        }

        if ((type.Flags & EncryptedFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined)
        {
            return type;
        }

        return type with { Flags = (byte)(type.Flags | ForceTrimFlag) };
    }

    public static bool IsSystemClrType(TypeInfo type) => type.Xvt == TdsTypeCode.UserDefined && type.Dword4 <= LastSystemClrTypeId;

    public static bool IsSpatialType(TypeInfo type) =>
        (IsSystemClrType(type) && type.Dword4 == FirstSpatialTypeId) || (IsSystemClrType(type) && type.Dword4 == SecondSpatialTypeId);

    public static bool IsUnlimitedNarrowString(TypeInfo type) =>
        ConversionTables.IsString(OrdinalOf(type.Xvt)) && type.Length == TypeInfo.UnlimitedLength;

    public static bool IsNonUnicodeStringOrEncryptedNonUnicodeString(TypeInfo type)
    {
        if (IsNonUnicodeOrdinal(OrdinalOf(type.Xvt)))
        {
            return true;
        }

        if ((type.Flags & EncryptedFlag) == 0 || type.Xvt == TdsTypeCode.UserDefined)
        {
            return false;
        }

        return IsNonUnicodeOrdinal(OrdinalOf(type.UnencryptedXvt));
    }

    internal static int OrdinalOf(byte xvt) =>
        new TypeInfo(xvt, 0, 0, 0, 0, 0).Ordinal ?? throw new ArgumentOutOfRangeException(nameof(xvt));

    private static bool IsNonUnicodeOrdinal(int ordinal) => ordinal is ConversionTables.Char or ConversionTables.VarChar or ConversionTables.Text;
}
