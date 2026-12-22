using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Ir;

public static class SqlTypeInfo
{
    private const ushort MaxLength = 0xffff;

    private const byte NotNullFlag = 1;

    private const uint VectorMarker = 0xff;

    private const byte ByteOrderedFlag = 8;

    private const uint HierarchyIdTypeId = 0x80;

    private const uint GeometryTypeId = 0x81;

    private const uint GeographyTypeId = 0x82;

    private const ushort HierarchyIdLength = 892;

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

    public static TypeInfo? ToOperandType(SqlType type, string? collationName, bool nullable)
    {
        ArgumentNullException.ThrowIfNull(type);
        var collationWord = collationName is not null && CollationWords.TryGet(collationName, out var word) ? word : 0;
        var found = type.Category switch
        {
            SqlTypeCategory.Text => TypeInfoConstruction.Init(TdsTypeCode.Text) with { CollationWord = collationWord },
            SqlTypeCategory.NText => TypeInfoConstruction.Init(TdsTypeCode.NText) with { CollationWord = collationWord },
            SqlTypeCategory.Image => TypeInfoConstruction.Init(TdsTypeCode.Image),
            SqlTypeCategory.Timestamp => TypeInfoConstruction.Init(TdsTypeCode.Timestamp),
            SqlTypeCategory.SqlVariant => TypeInfoConstruction.Init(TdsTypeCode.SqlVariant),
            SqlTypeCategory.Xml => TypeInfoConstruction.Init(TdsTypeCode.Xml),
            SqlTypeCategory.Json => TypeInfoConstruction.Init(TdsTypeCode.Json),
            SqlTypeCategory.HierarchyId => SystemClr(HierarchyIdTypeId, HierarchyIdLength) with { Flags = ByteOrderedFlag },
            SqlTypeCategory.Geometry => SystemClr(GeometryTypeId, MaxLength),
            SqlTypeCategory.Geography => SystemClr(GeographyTypeId, MaxLength),
            _ => From(type, collationName) is { } facets ? Complete(facets) : (TypeInfo?)null,
        };
        return found is { } typed && !nullable ? typed with { Flags = (byte)(typed.Flags | NotNullFlag) } : found;
    }

    private static TypeInfo SystemClr(uint typeId, ushort length) =>
        TypeInfoConstruction.Init(TdsTypeCode.UserDefined) with { Dword4 = typeId, Length = length };

    private static TypeInfo Complete(TypeInfo facets)
    {
        var complete = facets.Xvt is TdsTypeCode.Time or TdsTypeCode.DateTime2 or TdsTypeCode.DateTimeOffset
            ? TypeInfoConstruction.CreateWithTimeScale(facets.Xvt, true, facets.Scale)
            : TypeInfoConstruction.Init(facets.Xvt);
        return facets.Xvt switch
        {
            TdsTypeCode.SqlDecimal => TypeInfoConstruction.CreateWithPrecision(facets.Xvt, true, facets.Precision, facets.Scale),
            TdsTypeCode.SqlChar or TdsTypeCode.VarChar or TdsTypeCode.NChar or TdsTypeCode.NVarChar or TdsTypeCode.Binary or TdsTypeCode.VarBinary =>
                complete with { Length = facets.Length, CollationWord = facets.CollationWord },
            _ => complete,
        };
    }

    public static SqlType? ToSqlType(TypeInfo type, Func<int, Collation?> collationOf)
    {
        ArgumentNullException.ThrowIfNull(collationOf);
        var max = type.Length == MaxLength;
        SqlType Sized(SqlTypeCategory category, int factor) => new(category, max ? null : type.Length / factor, IsMax: max);
        SqlType Text(SqlTypeCategory category, int factor) => Sized(category, factor) with { Collation = collationOf(type.CollationWord) };
        return type.Xvt switch
        {
            TdsTypeCode.TinyInt => new SqlType(SqlTypeCategory.TinyInt),
            TdsTypeCode.SmallInt => new SqlType(SqlTypeCategory.SmallInt),
            TdsTypeCode.SqlInt => new SqlType(SqlTypeCategory.Int),
            TdsTypeCode.BigInt => new SqlType(SqlTypeCategory.BigInt),
            TdsTypeCode.Bit => new SqlType(SqlTypeCategory.Bit),
            TdsTypeCode.SqlDecimal or TdsTypeCode.Numeric => new SqlType(SqlTypeCategory.Decimal, Precision: type.Precision, Scale: type.Scale),
            TdsTypeCode.Money => new SqlType(SqlTypeCategory.Money),
            TdsTypeCode.SmallMoney => new SqlType(SqlTypeCategory.SmallMoney),
            TdsTypeCode.Real => new SqlType(SqlTypeCategory.Real),
            TdsTypeCode.SqlFloat => new SqlType(SqlTypeCategory.Float),
            TdsTypeCode.UniqueIdentifier => new SqlType(SqlTypeCategory.UniqueIdentifier),
            TdsTypeCode.Date => new SqlType(SqlTypeCategory.Date),
            TdsTypeCode.DateTime => new SqlType(SqlTypeCategory.DateTime),
            TdsTypeCode.SmallDateTime => new SqlType(SqlTypeCategory.SmallDateTime),
            TdsTypeCode.Time => new SqlType(SqlTypeCategory.Time, Scale: type.Scale),
            TdsTypeCode.DateTime2 => new SqlType(SqlTypeCategory.DateTime2, Scale: type.Scale),
            TdsTypeCode.DateTimeOffset => new SqlType(SqlTypeCategory.DateTimeOffset, Scale: type.Scale),
            TdsTypeCode.SqlChar => Text(SqlTypeCategory.Char, 1),
            TdsTypeCode.VarChar => Text(SqlTypeCategory.VarChar, 1),
            TdsTypeCode.NChar => Text(SqlTypeCategory.NChar, 2),
            TdsTypeCode.NVarChar => Text(SqlTypeCategory.NVarChar, 2),
            TdsTypeCode.Text => new SqlType(SqlTypeCategory.Text, Collation: collationOf(type.CollationWord)),
            TdsTypeCode.NText => new SqlType(SqlTypeCategory.NText, Collation: collationOf(type.CollationWord)),
            TdsTypeCode.Binary => Sized(SqlTypeCategory.Binary, 1),
            TdsTypeCode.VarBinary => type.Dword4 == VectorMarker ? new SqlType(SqlTypeCategory.Vector) : Sized(SqlTypeCategory.VarBinary, 1),
            TdsTypeCode.Timestamp => new SqlType(SqlTypeCategory.Timestamp),
            TdsTypeCode.Image => new SqlType(SqlTypeCategory.Image),
            TdsTypeCode.SqlVariant => new SqlType(SqlTypeCategory.SqlVariant),
            TdsTypeCode.Xml => new SqlType(SqlTypeCategory.Xml),
            TdsTypeCode.Json => new SqlType(SqlTypeCategory.Json),
            TdsTypeCode.UserDefined => type.Dword4 switch
            {
                HierarchyIdTypeId => new SqlType(SqlTypeCategory.HierarchyId),
                GeometryTypeId => new SqlType(SqlTypeCategory.Geometry),
                GeographyTypeId => new SqlType(SqlTypeCategory.Geography),
                _ => null,
            },
            _ => null,
        };
    }
}
