namespace SilentScan.Core.Optimizer.Ir;

public static class TrimFlagRules
{
    private const byte NoTrim = 2;

    private const byte ForceTrim = 4;

    private const byte NoTrimBlockedByEncryption = 0x10;

    private const byte SourceTrimmed = 1;

    public static TypeInfo SetNoTrimOn(TypeInfo type) =>
        IsStringOrWideStringOrBinary(type.Xvt) ? type with { Flags = (byte)(type.Flags | NoTrim) } : type;

    public static TypeInfo SetNoTrimOff(TypeInfo type)
    {
        if (!IsNarrowStringOrBinary(type.Xvt))
        {
            return type;
        }

        var blocked = (type.Flags & NoTrimBlockedByEncryption) != 0 && type.Xvt != TdsTypeCode.UserDefined;
        return blocked ? type : type with { Flags = (byte)(type.Flags & ~NoTrim) };
    }

    public static bool ForcesTrim(TypeInfo type) => (type.Flags & ForceTrim) != 0 && IsNarrowStringOrBinary(type.Xvt);

    public static TypeInfo SetAnsiTrimming(TypeInfo target, TypeInfo source, bool ansiPaddingOn)
    {
        if (ForcesTrim(source))
        {
            return SetNoTrimOff(target);
        }

        if (ansiPaddingOn)
        {
            return target;
        }

        if (source.Xvt == TdsTypeCode.SqlChar)
        {
            return (source.Flags & SourceTrimmed) != 0 ? SetNoTrimOff(target) : target;
        }

        if (source.Xvt != TdsTypeCode.Binary)
        {
            return target;
        }

        return target.Xvt is TdsTypeCode.SqlChar or TdsTypeCode.VarChar ? target : SetNoTrimOff(target);
    }

    private static bool IsStringOrWideStringOrBinary(byte xvt) =>
        xvt is TdsTypeCode.Binary or TdsTypeCode.SqlChar or TdsTypeCode.NChar or TdsTypeCode.VarBinary or TdsTypeCode.VarChar or TdsTypeCode.NVarChar;

    private static bool IsNarrowStringOrBinary(byte xvt) =>
        xvt is TdsTypeCode.VarBinary or TdsTypeCode.VarChar or TdsTypeCode.Binary or TdsTypeCode.SqlChar;
}
