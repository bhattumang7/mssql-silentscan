using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Rules;

public readonly record struct EncryptedOperands(TypeInfo Column, TypeInfo Other, int Kind);

public static class EncryptedColumnVerdict
{
    private const string DefaultCollation = "Latin1_General_BIN2";

    public static EncryptedOperands? Describe(ColumnEncryptionType encryption, SqlType? columnType, SqlType? otherType, string? operatorText)
    {
        if (encryption == ColumnEncryptionType.None
            || ComparisonKindOf(operatorText) is not { } kind
            || columnType is null || otherType is null
            || Convert(columnType) is not { } column || Convert(otherType) is not { } other)
        {
            return null;
        }

        return new EncryptedOperands(AsEncryptedColumn(column, encryption), other, kind);
    }

    private static TypeInfo? Convert(SqlType type) => SqlTypeInfo.From(type, type.Collation?.Name ?? DefaultCollation);

    private static int? ComparisonKindOf(string? operatorText) => operatorText?.ToUpperInvariant() switch
    {
        "=" => EncryptionDeduction.Equal,
        "<>" or "!=" => EncryptionDeduction.NotEqual,
        "<" => EncryptionDeduction.Less,
        "<=" => EncryptionDeduction.LessOrEqual,
        ">" => EncryptionDeduction.Greater,
        ">=" => EncryptionDeduction.GreaterOrEqual,
        "LIKE" => EncryptionDeduction.Like,
        _ => null,
    };

    private static TypeInfo AsEncryptedColumn(TypeInfo plain, ColumnEncryptionType encryption) =>
        new(TdsTypeCode.VarBinary, 0x12, 0, 0, 0, plain.CollationWord)
        {
            UnencryptedXvt = plain.Xvt,
            EncryptionWord1C = plain.Length,
            EncryptionByte1E = plain.Precision,
            EncryptionByte1F = plain.Scale,
            EncryptionByte1A = (byte)(encryption == ColumnEncryptionType.Deterministic ? 0x10 : 0x20),
            EncryptionWord18 = 1,
            Qword8 = 7,
            Word2 = 3,
        };
}
