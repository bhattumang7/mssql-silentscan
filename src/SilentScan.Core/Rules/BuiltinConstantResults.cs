using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Rules;

internal static class BuiltinConstantResults
{
    private const long LargestSingleByteCode = 255;

    private const long LargestAsciiCode = 127;

    private const long LargestBasicPlaneCode = 65535;

    private const long LargestCodePoint = 1114111;

    private const int SurrogatePairLength = 2;

    public static bool CharacterCodeReturnsNull(bool unicode, long code, Collation? databaseCollation) =>
        unicode
            ? code is < 0 or > LargestCodePoint
                || code > LargestBasicPlaneCode && databaseCollation is not null && !HoldsSupplementaryCharacters(databaseCollation)
            : code is < 0 or > LargestSingleByteCode
                || code > LargestAsciiCode && databaseCollation is { IsUtf8: true };

    public static bool ShiftClearsEveryBit(SqlType shifted, long count) =>
        BitWidth(shifted) is { } width && Math.Abs(count) >= width;

    public static SqlType? SupplementaryCharacterResult(string functionName, IList<ScalarExpression> parameters, Collation? databaseCollation) =>
        string.Equals(functionName, "NCHAR", StringComparison.OrdinalIgnoreCase)
        && parameters is [var code]
        && DateAddArithmetic.IntegerLiteralValue(code) is > LargestBasicPlaneCode and <= LargestCodePoint
        && databaseCollation is not null
        && HoldsSupplementaryCharacters(databaseCollation)
            ? new SqlType(SqlTypeCategory.NVarChar, Length: SurrogatePairLength)
            : null;

    private static bool HoldsSupplementaryCharacters(Collation collation) =>
        !collation.IsBinary
        && (collation.IsSupplementaryCharacterAware || collation.Name.Contains("_140_", StringComparison.OrdinalIgnoreCase));

    private static int? BitWidth(SqlType type) => type switch
    {
        { Category: SqlTypeCategory.TinyInt } => 8,
        { Category: SqlTypeCategory.SmallInt } => 16,
        { Category: SqlTypeCategory.Int } => 32,
        { Category: SqlTypeCategory.BigInt } => 64,
        { IsBinaryFamily: true, IsMax: false, Length: { } length } => length * 8,
        _ => null,
    };
}
