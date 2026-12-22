using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public static class SizedTypeConstruction
{
    private const byte NotNullFlag = 1;

    private const ushort VariantLength = 0x1f50;

    public static TypeInfo Create(byte xvt, bool nullable, int length, int collationWord)
    {
        var ordinal = TypeClassPredicates.OrdinalOf(xvt);
        var held = length;
        if (held == 0 && ordinal is >= ConversionTables.Binary and <= ConversionTables.NVarChar)
        {
            held = ConversionTables.IsWideString(ordinal) ? 2 : 1;
        }

        var probe = new TypeInfo(xvt, 0, 0, 0, 0, 0);
        var userDefined = xvt == TdsTypeCode.UserDefined;
        var precision = userDefined ? (byte)0 : (byte)SafeConversion.DefaultPrecisionOf(probe);
        var scale = userDefined ? (byte)0 : (byte)SafeConversion.DefaultScaleOf(probe);
        var type = new TypeInfo(xvt, nullable ? (byte)0 : NotNullFlag, unchecked((ushort)held), precision, scale, 0) { Dword4 = xvt, Qword8 = ulong.MaxValue };
        if (xvt == TdsTypeCode.SqlVariant)
        {
            type = type with { Length = VariantLength };
        }

        var collated = ordinal is ConversionTables.Char or ConversionTables.NChar or ConversionTables.VarChar or ConversionTables.NVarChar
            || xvt is TdsTypeCode.Text or TdsTypeCode.NText;
        return collated ? type with { CollationWord = collationWord } : type;
    }
}
