using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Common;

namespace SilentScan.Core.TypeInference;

internal static class SupplementaryCharacters
{
    public const long LargestBasicPlaneCode = 65535;

    public const long LargestCodePoint = 1114111;

    private const int SurrogatePairLength = 2;

    public static SqlType? NcharResult(string functionName, IList<ScalarExpression> parameters, Collation? databaseCollation) =>
        string.Equals(functionName, "NCHAR", StringComparison.OrdinalIgnoreCase)
        && parameters is [var code]
        && IntegerLiterals.ValueOf(code) is > LargestBasicPlaneCode and <= LargestCodePoint
        && databaseCollation is not null
        && HoldsSupplementaryCharacters(databaseCollation)
            ? new SqlType(SqlTypeCategory.NVarChar, Length: SurrogatePairLength)
            : null;

    public static bool HoldsSupplementaryCharacters(Collation collation) =>
        !collation.IsBinary
        && (collation.IsSupplementaryCharacterAware || collation.Name.Contains("_140_", StringComparison.OrdinalIgnoreCase));
}
