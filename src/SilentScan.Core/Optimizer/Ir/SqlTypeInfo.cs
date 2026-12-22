using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Ir;

public static class SqlTypeInfo
{
    private const ushort MaxLength = 0xffff;

    public static TypeInfo? From(SqlType type, string? collationName)
    {
        var collation = 0;
        if (type.IsStringFamily && (collationName is null || !CollationWords.TryGet(collationName, out collation)))
        {
            collation = 0;
        }

        ushort Characters(int factor) => type.IsMax || type.Length is null ? MaxLength : (ushort)(type.Length.Value * factor);
        byte Precision(int fallback) => (byte)(type.Precision ?? fallback);
        byte Scale() => (byte)(type.Scale ?? 0);
        TypeInfo Fixed(byte xvt, ushort length, byte precision = 0, byte scale = 0) => new(xvt, 0, length, precision, scale, 0);
        TypeInfo Text(byte xvt, ushort length) => new(xvt, 0, length, 0, 0, collation);
        return type.Category switch
        {
            SqlTypeCategory.TinyInt => Fixed(TdsTypeCode.TinyInt, 1),
            SqlTypeCategory.SmallInt => Fixed(TdsTypeCode.SmallInt, 2),
            SqlTypeCategory.Int => Fixed(TdsTypeCode.SqlInt, 4),
            SqlTypeCategory.BigInt => Fixed(TdsTypeCode.BigInt, 8),
            SqlTypeCategory.Bit => Fixed(TdsTypeCode.Bit, 1),
            SqlTypeCategory.Decimal => Fixed(TdsTypeCode.SqlDecimal, 9, Precision(SqlType.DefaultDecimalPrecision), Scale()),
            SqlTypeCategory.Money => Fixed(TdsTypeCode.Money, 8),
            SqlTypeCategory.SmallMoney => Fixed(TdsTypeCode.SmallMoney, 4),
            SqlTypeCategory.Real => Fixed(TdsTypeCode.Real, 4),
            SqlTypeCategory.Float => Fixed(TdsTypeCode.SqlFloat, 8),
            SqlTypeCategory.UniqueIdentifier => Fixed(TdsTypeCode.UniqueIdentifier, 16),
            SqlTypeCategory.Date => Fixed(TdsTypeCode.Date, 3),
            SqlTypeCategory.DateTime => Fixed(TdsTypeCode.DateTime, 8),
            SqlTypeCategory.SmallDateTime => Fixed(TdsTypeCode.SmallDateTime, 4),
            SqlTypeCategory.Time => Fixed(TdsTypeCode.Time, 5, 0, Scale()),
            SqlTypeCategory.DateTime2 => Fixed(TdsTypeCode.DateTime2, 8, 0, Scale()),
            SqlTypeCategory.DateTimeOffset => Fixed(TdsTypeCode.DateTimeOffset, 10, 0, Scale()),
            SqlTypeCategory.Char => Text(TdsTypeCode.SqlChar, Characters(1)),
            SqlTypeCategory.VarChar => Text(TdsTypeCode.VarChar, Characters(1)),
            SqlTypeCategory.NChar => Text(TdsTypeCode.NChar, Characters(2)),
            SqlTypeCategory.NVarChar => Text(TdsTypeCode.NVarChar, Characters(2)),
            SqlTypeCategory.Binary => Fixed(TdsTypeCode.Binary, Characters(1)),
            SqlTypeCategory.VarBinary => Fixed(TdsTypeCode.VarBinary, Characters(1)),
            _ => null,
        };
    }
}
