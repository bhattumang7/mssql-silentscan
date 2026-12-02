using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Rules;

public sealed class KeyEqualityPreservationTests
{
    private static readonly Collation CaseSensitive = new("Latin1_General_CS_AS");

    private static readonly Collation CaseInsensitive = new("Latin1_General_CI_AS");

    private static readonly Collation SqlCollation = new("SQL_Latin1_General_CP1_CI_AS");

    private static readonly Collation SqlCaseSensitiveCollation = new("sql_latin1_general_cp1_cs_as");

    private static readonly Collation Windows100 = new("Latin1_General_100_CI_AS");

    private static readonly Collation Binary2 = new("Latin1_General_100_BIN2");

    private static readonly Collation Utf8 = new("Latin1_General_100_CI_AS_SC_UTF8");

    private static SqlType Of(SqlTypeCategory category, Collation? collation = null) =>
        new(category, Length: collation is null ? null : 10, Collation: collation);

    public static TheoryData<SqlType?, SqlType?, bool> Cases() => new()
    {
        { Of(SqlTypeCategory.Int), Of(SqlTypeCategory.BigInt), true },
        { Of(SqlTypeCategory.BigInt), Of(SqlTypeCategory.TinyInt), true },
        { Of(SqlTypeCategory.Int), Of(SqlTypeCategory.Decimal), true },
        { Of(SqlTypeCategory.Decimal), Of(SqlTypeCategory.BigInt), true },
        { Of(SqlTypeCategory.Decimal), Of(SqlTypeCategory.Decimal), true },
        { Of(SqlTypeCategory.Int), Of(SqlTypeCategory.Float), false },
        { Of(SqlTypeCategory.BigInt), Of(SqlTypeCategory.Real), false },
        { Of(SqlTypeCategory.Decimal), Of(SqlTypeCategory.Float), false },
        { Of(SqlTypeCategory.Float), Of(SqlTypeCategory.BigInt), true },
        { Of(SqlTypeCategory.Float), Of(SqlTypeCategory.Decimal), true },
        { Of(SqlTypeCategory.Real), Of(SqlTypeCategory.Float), true },
        { Of(SqlTypeCategory.DateTime), Of(SqlTypeCategory.DateTime2), true },
        { Of(SqlTypeCategory.Date), Of(SqlTypeCategory.DateTimeOffset), true },
        { Of(SqlTypeCategory.DateTime), Of(SqlTypeCategory.Time), false },
        { Of(SqlTypeCategory.Time), Of(SqlTypeCategory.Time), true },
        { Of(SqlTypeCategory.UniqueIdentifier), Of(SqlTypeCategory.UniqueIdentifier), true },
        { Of(SqlTypeCategory.VarChar, CaseSensitive), Of(SqlTypeCategory.NVarChar, CaseSensitive), true },
        { Of(SqlTypeCategory.VarChar, CaseSensitive), Of(SqlTypeCategory.VarChar, CaseInsensitive), false },
        { Of(SqlTypeCategory.VarChar, CaseSensitive), Of(SqlTypeCategory.VarChar), false },
        { Of(SqlTypeCategory.VarChar), Of(SqlTypeCategory.VarChar), false },
        { Of(SqlTypeCategory.VarChar, SqlCollation), Of(SqlTypeCategory.NVarChar, SqlCollation), false },
        { Of(SqlTypeCategory.Char, SqlCollation), Of(SqlTypeCategory.NChar, SqlCollation), false },
        { Of(SqlTypeCategory.VarChar, SqlCaseSensitiveCollation), Of(SqlTypeCategory.NVarChar, SqlCaseSensitiveCollation), false },
        { Of(SqlTypeCategory.VarChar, SqlCollation), Of(SqlTypeCategory.VarChar, SqlCollation), true },
        { Of(SqlTypeCategory.NVarChar, SqlCollation), Of(SqlTypeCategory.VarChar, SqlCollation), true },
        { Of(SqlTypeCategory.NVarChar, SqlCollation), Of(SqlTypeCategory.NVarChar, SqlCollation), true },
        { Of(SqlTypeCategory.VarChar, Windows100), Of(SqlTypeCategory.NVarChar, Windows100), true },
        { Of(SqlTypeCategory.VarChar, Windows100), Of(SqlTypeCategory.NChar, Windows100), true },
        { Of(SqlTypeCategory.Char, Windows100), Of(SqlTypeCategory.VarChar, Windows100), true },
        { Of(SqlTypeCategory.VarChar, Binary2), Of(SqlTypeCategory.NVarChar, Binary2), true },
        { Of(SqlTypeCategory.VarChar, Utf8), Of(SqlTypeCategory.NVarChar, Utf8), true },
        { Of(SqlTypeCategory.NVarChar, Utf8), Of(SqlTypeCategory.VarChar, Utf8), true },
        { Of(SqlTypeCategory.VarChar, SqlCollation), Of(SqlTypeCategory.NVarChar, Windows100), false },
        { Of(SqlTypeCategory.VarChar, CaseSensitive), Of(SqlTypeCategory.Int), false },
        { Of(SqlTypeCategory.SqlVariant), Of(SqlTypeCategory.SqlVariant), false },
        { Of(SqlTypeCategory.Int), Of(SqlTypeCategory.SqlVariant), false },
        { Of(SqlTypeCategory.Xml), Of(SqlTypeCategory.Xml), false },
        { Of(SqlTypeCategory.SmallMoney), Of(SqlTypeCategory.Int), false },
        { Of(SqlTypeCategory.Bit), Of(SqlTypeCategory.Int), false },
        { Of(SqlTypeCategory.Bit), Of(SqlTypeCategory.Bit), true },
        { Of(SqlTypeCategory.Int), Of(SqlTypeCategory.VarChar, CaseSensitive), false },
        { Of(SqlTypeCategory.Text, CaseSensitive), Of(SqlTypeCategory.Text, CaseSensitive), false },
        { Of(SqlTypeCategory.VarBinary), Of(SqlTypeCategory.VarBinary), false },
        { Of(SqlTypeCategory.Money), Of(SqlTypeCategory.Money), false },
        { null, Of(SqlTypeCategory.Int), false },
        { Of(SqlTypeCategory.Int), null, false },
    };

    [Theory]
    [MemberData(nameof(Cases), DisableDiscoveryEnumeration = true)]
    public void Holds_OnlyWhenTheComparisonKeepsTheKeyColumnsOwnEquality(SqlType? keyColumn, SqlType? otherOperand, bool expected) =>
        Assert.Equal(expected, KeyEqualityPreservation.Holds(keyColumn, otherOperand));
}
