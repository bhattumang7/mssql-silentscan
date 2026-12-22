namespace SilentScan.Core.Optimizer.Ir;

public static class TypeCodeNames
{
    private const string Unrecognized = "unknown";

    private const byte SingleElements = 0;

    private const byte HalfElements = 1;

    public static string Of(byte code) => code switch
    {
        0x00 => "void type",
        0x01 => "table",
        0x1f => "NULL",
        TdsTypeCode.Image => "image",
        TdsTypeCode.Text => "text",
        TdsTypeCode.UniqueIdentifier => "uniqueidentifier",
        TdsTypeCode.Date => "date",
        TdsTypeCode.Time => "time",
        TdsTypeCode.DateTime2 => "datetime2",
        TdsTypeCode.DateTimeOffset => "datetimeoffset",
        TdsTypeCode.TinyInt => "tinyint",
        TdsTypeCode.SmallInt => "smallint",
        TdsTypeCode.SqlInt => "int",
        TdsTypeCode.SmallDateTime => "smalldatetime",
        TdsTypeCode.Real => "real",
        TdsTypeCode.Money => "money",
        TdsTypeCode.DateTime => "datetime",
        TdsTypeCode.SqlFloat => "float",
        TdsTypeCode.SqlVariant => "sql_variant",
        TdsTypeCode.NText => "ntext",
        TdsTypeCode.Bit => "bit",
        TdsTypeCode.SqlDecimal => "decimal",
        TdsTypeCode.Numeric => "numeric",
        TdsTypeCode.SmallMoney => "smallmoney",
        TdsTypeCode.BigInt => "bigint",
        TdsTypeCode.VarBinary => "varbinary",
        TdsTypeCode.VarChar => "varchar",
        TdsTypeCode.Binary => "binary",
        TdsTypeCode.SqlChar => "char",
        TdsTypeCode.Timestamp => "timestamp",
        TdsTypeCode.NVarChar => "nvarchar",
        TdsTypeCode.NChar => "nchar",
        TdsTypeCode.UserDefined => "udt",
        TdsTypeCode.Xml => "xml",
        0xf2 => "xml",
        TdsTypeCode.Table => "table type",
        TdsTypeCode.Json => "json",
        0xfa => "cursor",
        _ => Unrecognized,
    };

    public static string VectorElement(byte elementKind) => elementKind switch
    {
        SingleElements => "float32",
        HalfElements => "float16",
        _ => throw new ArgumentOutOfRangeException(nameof(elementKind)),
    };
}
