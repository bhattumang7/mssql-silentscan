using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.TypeInference;

public static class LiteralTypeResolver
{
    private const int MaxIntLiteralLength = 11;

    public static SqlType? Resolve(Literal literal) => literal switch
    {
        StringLiteral { IsNational: true } s => StringType(SqlTypeCategory.NVarChar, s, MaxNonLobNationalLength),

        StringLiteral s => StringType(SqlTypeCategory.VarChar, s, MaxNonLobLength),

        IntegerLiteral => new SqlType(SqlTypeCategory.Int),

        NumericLiteral n => ResolveNumeric(n),

        RealLiteral => new SqlType(SqlTypeCategory.Float, Precision: 53),

        MoneyLiteral => new SqlType(SqlTypeCategory.Money),

        BinaryLiteral b => BinaryType(b),

        _ => null,
    };

    private const int MaxNonLobLength = 8000;

    private const int MaxNonLobNationalLength = 4000;

    private static SqlType BinaryType(BinaryLiteral literal)
    {
        var byteLength = Math.Max(1, (literal.Value.Length - 1) / 2);
        return byteLength > MaxNonLobLength
            ? new SqlType(SqlTypeCategory.VarBinary, IsMax: true)
            : new SqlType(SqlTypeCategory.VarBinary, Length: byteLength);
    }

    private static SqlType StringType(SqlTypeCategory category, StringLiteral literal, int longestSized) =>
        literal.Value.Length > longestSized
            ? new SqlType(category, Collation: ExplicitCollation(literal), IsMax: true)
            : new SqlType(category, Length: EmptyStringAwareLength(literal.Value), Collation: ExplicitCollation(literal));

    private static int EmptyStringAwareLength(string value) => value.Length == 0 ? 1 : value.Length;

    private static Collation? ExplicitCollation(Literal literal) =>
        literal.Collation is { Value: { } name } ? new Collation(name, CollationSource.ExplicitCollateClause) : null;

    private static SqlType ResolveNumeric(NumericLiteral literal)
    {
        var value = literal.Value;
        var dotIndex = value.IndexOf('.', StringComparison.Ordinal);
        if (dotIndex < 0)
        {
            return value.Length <= MaxIntLiteralLength && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _)
                ? new SqlType(SqlTypeCategory.Int)
                : new SqlType(SqlTypeCategory.Decimal, Precision: Math.Max(1, value.TrimStart('0').Length), Scale: 0);
        }

        var integerDigits = value[..dotIndex].TrimStart('0').Length;
        var fractionalDigits = value.Length - dotIndex - 1;
        return new SqlType(SqlTypeCategory.Decimal, Precision: Math.Max(1, integerDigits + fractionalDigits), Scale: fractionalDigits);
    }
}
