using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class PartialCompositeForeignKeyFanOutFixture : ScannedDatabaseFixture
{
    internal const string Ddl = """
        CREATE TABLE dbo.One (k INT NOT NULL PRIMARY KEY);
        GO
        INSERT INTO dbo.One (k) VALUES (1);
        GO
        CREATE TABLE dbo.RefI (a INT NOT NULL, b INT NOT NULL, CONSTRAINT PK_RefI PRIMARY KEY (a, b));
        GO
        CREATE TABLE dbo.ChI (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b INT NULL, x INT NOT NULL,
            CONSTRAINT FK_ChI_RefI FOREIGN KEY (a, b) REFERENCES dbo.RefI (a, b));
        GO
        INSERT INTO dbo.RefI (a, b) VALUES (1, -2), (1, 2), (1, 4), (1, 5), (2, 7);
        INSERT INTO dbo.ChI (id, a, b, x) VALUES (1, 1, 2, 0), (2, 1, 4, 0), (3, 1, NULL, 0), (4, 2, 7, 0);
        GO
        CREATE TABLE dbo.RefN (a INT NULL, b INT NULL, CONSTRAINT UQ_RefN UNIQUE (a, b));
        GO
        CREATE TABLE dbo.ChN (id INT NOT NULL PRIMARY KEY, a INT NULL, b INT NULL,
            CONSTRAINT FK_ChN_RefN FOREIGN KEY (a, b) REFERENCES dbo.RefN (a, b));
        GO
        INSERT INTO dbo.RefN (a, b) VALUES (NULL, 1), (NULL, 2), (NULL, NULL), (1, NULL), (1, 5);
        INSERT INTO dbo.ChN (id, a, b) VALUES (1, NULL, 1), (2, NULL, NULL), (3, 1, NULL), (4, 1, 5);
        GO
        CREATE TABLE dbo.RefS (a INT NOT NULL, b VARCHAR(10) COLLATE Latin1_General_CS_AS NOT NULL, CONSTRAINT PK_RefS PRIMARY KEY (a, b));
        GO
        CREATE TABLE dbo.ChS (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b VARCHAR(10) COLLATE Latin1_General_CS_AS NOT NULL, bi INT NOT NULL,
            bci VARCHAR(10) COLLATE Latin1_General_CI_AS NOT NULL, bn NVARCHAR(10) COLLATE Latin1_General_CS_AS NOT NULL,
            CONSTRAINT FK_ChS_RefS FOREIGN KEY (a, b) REFERENCES dbo.RefS (a, b));
        GO
        INSERT INTO dbo.RefS (a, b) VALUES (1, '1'), (1, '01'), (1, 'A'), (1, 'a'), (1, 'B');
        INSERT INTO dbo.ChS (id, a, b, bi, bci, bn) VALUES (1, 1, 'A', 1, 'A', N'A'), (2, 1, 'a', 1, 'a', N'a');
        GO
        CREATE TABLE dbo.RefV (a INT NOT NULL, b VARCHAR(10) COLLATE Latin1_General_CS_AS NOT NULL, CONSTRAINT PK_RefV PRIMARY KEY (a, b));
        GO
        CREATE TABLE dbo.ChV (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b VARCHAR(10) COLLATE Latin1_General_CS_AS NOT NULL, bi INT NOT NULL,
            CONSTRAINT FK_ChV_RefV FOREIGN KEY (a, b) REFERENCES dbo.RefV (a, b));
        GO
        INSERT INTO dbo.RefV (a, b) VALUES (1, '1'), (1, '01'), (1, '2');
        INSERT INTO dbo.ChV (id, a, b, bi) VALUES (1, 1, '1', 1), (2, 1, '2', 2);
        GO
        CREATE TABLE dbo.RefD (a INT NOT NULL, b DATETIME NOT NULL, CONSTRAINT PK_RefD PRIMARY KEY (a, b));
        GO
        CREATE TABLE dbo.ChD (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b DATETIME NOT NULL, d2 DATETIME2(0) NOT NULL, sd SMALLDATETIME NOT NULL, dt DATE NOT NULL,
            CONSTRAINT FK_ChD_RefD FOREIGN KEY (a, b) REFERENCES dbo.RefD (a, b));
        GO
        INSERT INTO dbo.RefD (a, b) VALUES (1, '2020-01-01T00:00:00'), (1, '2020-01-01T00:00:00.003'), (1, '2020-01-02T00:00:00');
        INSERT INTO dbo.ChD (id, a, b, d2, sd, dt) VALUES (1, 1, '2020-01-01T00:00:00', '2020-01-01T00:00:00', '2020-01-01T00:00:00', '2020-01-01');
        GO
        CREATE TABLE dbo.RefB (a INT NOT NULL, b BIGINT NOT NULL, CONSTRAINT PK_RefB PRIMARY KEY (a, b));
        GO
        CREATE TABLE dbo.ChB (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b BIGINT NOT NULL, fl FLOAT NOT NULL,
            CONSTRAINT FK_ChB_RefB FOREIGN KEY (a, b) REFERENCES dbo.RefB (a, b));
        GO
        INSERT INTO dbo.RefB (a, b) VALUES (1, 9007199254740992), (1, 9007199254740993);
        INSERT INTO dbo.ChB (id, a, b, fl) VALUES (1, 1, 9007199254740992, 9007199254740992);
        GO
        CREATE TABLE dbo.Node (a INT NOT NULL, b INT NOT NULL, pa INT NULL, pb INT NULL, CONSTRAINT PK_Node PRIMARY KEY (a, b),
            CONSTRAINT FK_Node_Node FOREIGN KEY (pa, pb) REFERENCES dbo.Node (a, b));
        GO
        INSERT INTO dbo.Node (a, b, pa, pb) VALUES (1, 1, 1, 1), (1, 2, 1, 2), (1, 3, 1, NULL);
        GO
        CREATE VIEW dbo.VRefI AS SELECT a, b FROM dbo.RefI;
        GO
        CREATE TABLE dbo.RefQ (a INT NOT NULL, b VARCHAR(10) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, CONSTRAINT PK_RefQ PRIMARY KEY (a, b));
        GO
        CREATE TABLE dbo.ChQ (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b VARCHAR(10) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
            bn NVARCHAR(10) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, CONSTRAINT FK_ChQ_RefQ FOREIGN KEY (a, b) REFERENCES dbo.RefQ (a, b));
        GO
        INSERT INTO dbo.RefQ (a, b) VALUES (1, 'ss'), (1, CHAR(223)), (1, 'a');
        INSERT INTO dbo.ChQ (id, a, b, bn) VALUES (1, 1, 'ss', N'ss'), (2, 1, 'a', N'a');
        GO
        CREATE TABLE dbo.RefQN (a INT NOT NULL, b NVARCHAR(10) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, CONSTRAINT PK_RefQN PRIMARY KEY (a, b));
        GO
        CREATE TABLE dbo.ChQN (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b NVARCHAR(10) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
            bv VARCHAR(10) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, CONSTRAINT FK_ChQN_RefQN FOREIGN KEY (a, b) REFERENCES dbo.RefQN (a, b));
        GO
        INSERT INTO dbo.RefQN (a, b) VALUES (1, N'ss'), (1, N'a');
        INSERT INTO dbo.ChQN (id, a, b, bv) VALUES (1, 1, N'ss', 'ss'), (2, 1, N'a', 'a');
        GO
        CREATE TABLE dbo.RefW (a INT NOT NULL, b VARCHAR(10) COLLATE Latin1_General_100_CI_AS NOT NULL, CONSTRAINT PK_RefW PRIMARY KEY (a, b));
        GO
        CREATE TABLE dbo.ChW (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b VARCHAR(10) COLLATE Latin1_General_100_CI_AS NOT NULL,
            bn NVARCHAR(10) COLLATE Latin1_General_100_CI_AS NOT NULL, bm VARCHAR(MAX) COLLATE Latin1_General_100_CI_AS NOT NULL,
            bp CHAR(10) COLLATE Latin1_General_100_CI_AS NOT NULL, CONSTRAINT FK_ChW_RefW FOREIGN KEY (a, b) REFERENCES dbo.RefW (a, b));
        GO
        INSERT INTO dbo.RefW (a, b) VALUES (1, 'ss'), (1, 'a'), (1, 'ab');
        INSERT INTO dbo.ChW (id, a, b, bn, bm, bp) VALUES (1, 1, 'ss', N'ss', 'ss', 'ss'), (2, 1, 'ab', N'ab ', 'ab ', 'ab');
        GO
        CREATE TABLE dbo.RefU (a INT NOT NULL, b VARCHAR(10) COLLATE Latin1_General_100_CI_AS_SC_UTF8 NOT NULL, CONSTRAINT PK_RefU PRIMARY KEY (a, b));
        GO
        CREATE TABLE dbo.ChU (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b VARCHAR(10) COLLATE Latin1_General_100_CI_AS_SC_UTF8 NOT NULL,
            bn NVARCHAR(10) COLLATE Latin1_General_100_CI_AS_SC_UTF8 NOT NULL, CONSTRAINT FK_ChU_RefU FOREIGN KEY (a, b) REFERENCES dbo.RefU (a, b));
        GO
        INSERT INTO dbo.RefU (a, b) VALUES (1, 'ss'), (1, 'a');
        INSERT INTO dbo.ChU (id, a, b, bn) VALUES (1, 1, 'ss', N'ss'), (2, 1, 'a', N'a');
        GO
        CREATE TABLE dbo.RefX (a INT NOT NULL, b VARCHAR(10) COLLATE Latin1_General_100_BIN2 NOT NULL, CONSTRAINT PK_RefX PRIMARY KEY (a, b));
        GO
        CREATE TABLE dbo.ChX (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b VARCHAR(10) COLLATE Latin1_General_100_BIN2 NOT NULL,
            bn NVARCHAR(10) COLLATE Latin1_General_100_BIN2 NOT NULL, CONSTRAINT FK_ChX_RefX FOREIGN KEY (a, b) REFERENCES dbo.RefX (a, b));
        GO
        INSERT INTO dbo.RefX (a, b) VALUES (1, 'ss'), (1, CHAR(223)), (1, 'a');
        INSERT INTO dbo.ChX (id, a, b, bn) VALUES (1, 1, 'ss', N'ss'), (2, 1, 'a', N'a');
        GO
        """;

    protected override string Script => Ddl + "\n" + string.Concat(PartialCompositeForeignKeyWrappedPairEngineAgreementTests.Cases.Select(c =>
        $"CREATE PROCEDURE dbo.{c.Procedure} AS BEGIN {c.ModuleStatement} END\nGO\n"));
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.PartialCompositeForeignKeyJoinRuleId)]
public sealed class PartialCompositeForeignKeyWrappedPairEngineAgreementTests(PartialCompositeForeignKeyFanOutFixture fixture) : IClassFixture<PartialCompositeForeignKeyFanOutFixture>
{
    internal sealed record JoinCase(
        string Name, string From, string? Where, string Key, bool FansOut, bool Reported, string? Missing = null,
        string Counted = "*", string Prefix = "", string? Statement = null)
    {
        public string Procedure => "Case_" + Name;

        private string WhereText => Where is null ? string.Empty : " WHERE " + Where;

        public string ModuleStatement => Prefix + (Statement ?? $"SELECT {Key} FROM {From}{WhereText};");

        public string MeasureStatement => $"{Prefix}SELECT MAX(m) FROM (SELECT COUNT({Counted}) AS m FROM {From}{WhereText} GROUP BY {Key}) AS x;";
    }

    private const string ChildI = "dbo.ChI c JOIN dbo.RefI p ON c.a = p.a AND ";

    private const string ChildN = "dbo.ChN c JOIN dbo.RefN p ON ";

    private const string ChildS = "dbo.ChS c JOIN dbo.RefS p ON c.a = p.a AND ";

    private const string ChildV = "dbo.ChV c JOIN dbo.RefV p ON c.a = p.a AND ";

    private const string ChildD ="dbo.ChD c JOIN dbo.RefD p ON c.a = p.a AND ";

    private const string ChildB = "dbo.ChB c JOIN dbo.RefB p ON c.a = p.a AND ";

    private const string ChildQ = "dbo.ChQ c JOIN dbo.RefQ p ON c.a = p.a AND ";

    private const string ChildQN = "dbo.ChQN c JOIN dbo.RefQN p ON c.a = p.a AND ";

    private const string ChildW = "dbo.ChW c JOIN dbo.RefW p ON c.a = p.a AND ";

    private const string ChildU = "dbo.ChU c JOIN dbo.RefU p ON c.a = p.a AND ";

    private const string ChildX = "dbo.ChX c JOIN dbo.RefX p ON c.a = p.a AND ";

    private const string NullSafeA = "(c.a = p.a OR (c.a IS NULL AND p.a IS NULL))";

    private const string NullSafeB = "(c.b = p.b OR (c.b IS NULL AND p.b IS NULL))";

    internal static readonly JoinCase[] Cases =
    [
        new("FkSubsetOnly", "dbo.ChI c JOIN dbo.RefI p ON c.a = p.a", null, "c.id", true, true, "b"),
        new("FullBare", ChildI + "c.b = p.b", null, "c.id", false, false),
        new("IsNullChild", ChildI + "ISNULL(c.b, -9) = p.b", null, "c.id", false, false),
        new("CastChild", ChildI + "CAST(c.b AS BIGINT) = p.b", null, "c.id", false, false),
        new("ArithmeticChild", ChildI + "c.b + 0 = p.b", null, "c.id", false, false),
        new("ReversedSides", ChildI + "p.b = ISNULL(c.b, -9)", null, "c.id", false, false),
        new("AbsChild", ChildI + "ABS(c.b) = p.b", null, "c.id", false, false),
        new("OtherChildColumn", ChildI + "c.x + 2 = p.b", null, "c.id", false, false),
        new("AbsReferenced", ChildI + "c.b = ABS(p.b)", null, "c.id", true, true, "b"),
        new("DivisionReferenced", ChildI + "c.b = p.b / 2", null, "c.id", true, true, "b"),
        new("ChildExpressionReadsReferencedTable", ChildI + "ISNULL(c.b, p.b) = p.b", null, "c.id", true, true, "b"),
        new("OrNestedInOn", ChildI + "(ISNULL(c.b, -9) = p.b OR p.b > 0)", null, "c.id", true, true, "b"),
        new("OrNestedInWhere", "dbo.ChI c JOIN dbo.RefI p ON c.a = p.a", "(ISNULL(c.b, -9) = p.b OR p.b > 0)", "c.id", true, true, "b"),
        new("LeftJoinOn", "dbo.ChI c LEFT JOIN dbo.RefI p ON c.a = p.a AND ISNULL(c.b, -9) = p.b", null, "c.id", false, false),
        new("LeftJoinWhere", "dbo.ChI c LEFT JOIN dbo.RefI p ON c.a = p.a", "ISNULL(c.b, -9) = p.b", "c.id", false, false),
        new("OtherOuterJoinOn", "dbo.ChI c LEFT JOIN dbo.RefI p ON c.a = p.a LEFT JOIN dbo.One o ON ISNULL(c.b, -9) = p.b", null, "c.id", true, true, "b"),
        new("OtherInnerJoinOn", "dbo.ChI c JOIN dbo.RefI p ON c.a = p.a JOIN dbo.One o ON ISNULL(c.b, -9) = p.b", null, "c.id", false, false),
        new("CommaJoinWhere", "dbo.ChI c, dbo.RefI p", "c.a = p.a AND ISNULL(c.b, -9) = p.b", "c.id", false, false),
        new("SelfReferencingKey", "dbo.Node c JOIN dbo.Node p ON c.pa = p.a AND ISNULL(p.pb, -9) = p.b", null, "c.a, c.b", true, true, "b"),
        new("TwoAliasesOfTheChildTable", "dbo.ChI c JOIN dbo.ChI c2 ON c2.a = c.a JOIN dbo.RefI p ON c.a = p.a AND ISNULL(c2.b, -9) = p.b", null, "c.id", true, true, "b"),
        new("NullSafeBothPairs", ChildN + NullSafeA + " AND " + NullSafeB, null, "c.id", false, false),
        new("NullSafeFirstPairBareSecond", ChildN + NullSafeA + " AND c.b = p.b", null, "c.id", false, false),
        new("NullSafeFirstPairOnly", ChildN + NullSafeA, null, "c.id", true, true, "b"),
        new("NullSafeReorderedAndSwapped", "dbo.ChN c JOIN dbo.RefN p ON c.a = p.a AND ((c.b IS NULL AND p.b IS NULL) OR p.b = c.b)", null, "c.id", false, false),
        new("NullSafeSecondPairSwappedOperands", "dbo.ChN c JOIN dbo.RefN p ON c.a = p.a AND (p.b = c.b OR (p.b IS NULL AND c.b IS NULL))", null, "c.id", false, false),
        new("NullSafeWithReferencedNullDisjunct", "dbo.ChN c JOIN dbo.RefN p ON c.a = p.a AND (c.b = p.b OR p.b IS NULL)", null, "c.id", true, true, "b"),
        new("NullSafeWithExtraDisjunct", "dbo.ChN c JOIN dbo.RefN p ON c.a = p.a AND (c.b = p.b OR (c.b IS NULL AND p.b IS NULL) OR c.id > 0)", null, "c.id", true, true, "b"),
        new("NullSafeOverWrongColumns", "dbo.ChN c JOIN dbo.RefN p ON c.a = p.a AND (c.b = p.b OR (c.b IS NULL AND c.b IS NULL))", null, "c.id", true, true, "b"),
        new("IntegerChildAgainstVarcharReferenced", ChildV + "c.bi = p.b", null, "c.id", true, true, "b"),
        new("WrappedIntegerChildAgainstVarcharReferenced", ChildV + "ISNULL(c.bi, -9) = p.b", null, "c.id", true, true, "b"),
        new("UpperChildSameCollation", ChildS + "UPPER(c.b) = p.b", null, "c.id", false, false),
        new("TrimChildSameCollation", ChildS + "RTRIM(c.b) = p.b", null, "c.id", false, false),
        new("UnicodeChildSameCollation", ChildS + "c.bn = p.b", null, "c.id", false, false),
        new("ExplicitCollateOnChild", ChildS + "c.bci COLLATE Latin1_General_CI_AS = p.b", null, "c.id", true, true, "b"),
        new("HigherPrecisionChildDate", ChildD + "c.d2 = p.b", null, "c.id", false, false),
        new("SmallDateTimeChild", ChildD + "c.sd = p.b", null, "c.id", false, false),
        new("DateChild", ChildD + "c.dt = p.b", null, "c.id", false, false),
        new("FloatChildAgainstBigintReferenced", ChildB + "c.fl = p.b", null, "c.id", true, true, "b"),
        new("CastToFloatChildAgainstBigintReferenced", ChildB + "CAST(c.b AS FLOAT) = p.b", null, "c.id", true, true, "b"),
        new("DecimalChildAgainstBigintReferenced", ChildB + "CAST(c.b AS DECIMAL(38, 0)) = p.b", null, "c.id", false, false),
        new("SqlCollationVarcharKeyAgainstUnicodeFunction", ChildQ + "RTRIM(c.bn) = p.b", null, "c.id", true, true, "b"),
        new("SqlCollationVarcharKeyAgainstUnicodeFunctionReversed", ChildQ + "p.b = RTRIM(c.bn)", null, "c.id", true, true, "b"),
        new("SqlCollationVarcharKeyAgainstCastToUnicode", ChildQ + "CAST(c.b AS NVARCHAR(10)) = p.b", null, "c.id", true, true, "b"),
        new("SqlCollationVarcharKeyAgainstCastToUnicodeReversed", ChildQ + "p.b = CAST(c.b AS NVARCHAR(10))", null, "c.id", true, true, "b"),
        new("SqlCollationVarcharKeyAgainstUnicodeIsNull", ChildQ + "ISNULL(c.bn, N'') = p.b", null, "c.id", true, true, "b"),
        new("SqlCollationVarcharKeyAgainstUnicodeLiteral", ChildQ + "N'ss' = p.b", null, "c.id", true, true, "b"),
        new("SqlCollationVarcharKeyAgainstVarcharFunction", ChildQ + "UPPER(c.b) = p.b", null, "c.id", false, false),
        new("SqlCollationUnicodeKeyAgainstVarcharFunction", ChildQN + "RTRIM(c.bv) = p.b", null, "c.id", false, false),
        new("WindowsCollationVarcharKeyAgainstUnicodeFunction", ChildW + "RTRIM(c.bn) = p.b", null, "c.id", false, false),
        new("WindowsCollationVarcharKeyAgainstUnicodeFunctionReversed", ChildW + "p.b = RTRIM(c.bn)", null, "c.id", false, false),
        new("WindowsCollationVarcharKeyAgainstMaxChild", ChildW + "RTRIM(c.bm) = p.b", null, "c.id", false, false),
        new("WindowsCollationVarcharKeyAgainstFixedLengthChild", ChildW + "RTRIM(c.bp) = p.b", null, "c.id", false, false),
        new("WindowsCollationVarcharKeyAgainstPaddedUnicodeChild", ChildW + "c.bn + N' ' = p.b", null, "c.id", false, false),
        new("WindowsUtf8CollationVarcharKeyAgainstUnicodeFunction", ChildU + "RTRIM(c.bn) = p.b", null, "c.id", false, false),
        new("BinaryCollationVarcharKeyAgainstUnicodeFunction", ChildX + "RTRIM(c.bn) = p.b", null, "c.id", false, false),
        new("SecondAliasOfTheReferencedTable", "dbo.ChI c JOIN dbo.RefI p ON c.a = p.a JOIN dbo.RefI p2 ON p2.a = c.a AND ISNULL(c.b, -9) = p2.b", null, "c.id", true, true, "b"),
        new("DerivedTableOverTheReferencedTable", "dbo.ChI c JOIN dbo.RefI p ON c.a = p.a JOIN (SELECT a, b FROM dbo.RefI) d ON d.a = c.a AND ISNULL(c.b, -9) = d.b", null, "c.id", true, true, "b"),
        new("ViewOverTheReferencedTable", "dbo.ChI c JOIN dbo.RefI p ON c.a = p.a JOIN dbo.VRefI d ON d.a = c.a AND ISNULL(c.b, -9) = d.b", null, "c.id", true, true, "b"),
        new("ApplyOverTheReferencedTable", "dbo.ChI c JOIN dbo.RefI p ON c.a = p.a CROSS APPLY (SELECT r.b FROM dbo.RefI r WHERE r.a = c.a) d", "ISNULL(c.b, -9) = d.b", "c.id", true, true, "b"),
        new("OuterQueryAliasOfTheReferencedTable", "dbo.RefI o CROSS APPLY (SELECT c.id AS cid FROM dbo.ChI c JOIN dbo.RefI p ON c.a = p.a AND ISNULL(c.b, -9) = o.b) x", null, "o.a, o.b, x.cid", true, true, "b"),
        new("NullSafeSecondPairOnly", ChildN + NullSafeB, null, "c.id", true, true, "a"),
        new("CollateOnTheForeignKeyChildColumn", ChildS + "c.b COLLATE Latin1_General_CI_AS = p.b", null, "c.id", true, true),
        new("VarcharKeyAgainstIntegerLiteral", "dbo.ChV c JOIN dbo.RefV p ON c.a = p.a AND p.b = 1", null, "c.id", true, true, "b"),
        new("BigintKeyAgainstFloatLiteral", "dbo.ChB c JOIN dbo.RefB p ON c.a = p.a AND p.b = 9007199254740992e0", null, "c.id", true, true, "b"),
        new("VarcharKeyAgainstDecimalLiteral", ChildV + "p.b = 1.0", null, "c.id", true, true, "b"),
        new("VarcharKeyAgainstDecimalVariable", ChildV + "p.b = @d", null, "c.id", true, true, "b", Prefix: "DECLARE @d DECIMAL(5, 0) = 1; "),
        new("VarcharKeyAgainstVarcharVariable", ChildV + "p.b = @s", null, "c.id", false, false, Prefix: "DECLARE @s VARCHAR(10) = '1'; "),
        new("BigintKeyAgainstFloatVariable", ChildB + "p.b = @f", null, "c.id", true, true, "b", Prefix: "DECLARE @f FLOAT = 9007199254740992; "),
        new("BigintKeyAgainstBigintLiteral", ChildB + "p.b = 9007199254740992", null, "c.id", false, false),
        new("IntKeyAgainstFloatVariable", ChildI + "p.b = @f", null, "c.id", false, false, Prefix: "DECLARE @f FLOAT = 2; "),
        new("DatetimeKeyAgainstDateVariable", ChildD + "p.b = @day", null, "c.id", false, false, Prefix: "DECLARE @day DATE = '2020-01-02'; "),
        new("OuterJoinOnAnUnrelatedTable", "dbo.ChI c JOIN dbo.RefI p ON c.a = p.a LEFT JOIN dbo.One o ON c.b = p.b", null, "c.id", true, true, "b"),
    ];

    [Fact]
    public async Task OnlyTheWindowsCollationTreatsTheTwoSpellingsAsOneKeyOnBothServers()
    {
        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            Assert.Equal(0, await FirstInsertErrorAsync(connection, "dbo.RefQ"));
            Assert.Equal(0, await FirstInsertErrorAsync(connection, "dbo.RefX"));
            Assert.Equal(2627, await FirstInsertErrorAsync(connection, "dbo.RefW"));
        }
    }

    [Theory]
    [InlineData("WHERE n > @c")]
    [InlineData("WHERE n > @c + n * 0")]
    [InlineData("WHERE n > ISNULL(@c, 0) + n * 0 ORDER BY n")]
    public async Task AVariableAssignedInASelectStaysOneValueInThatSelectsPredicateOnBothServers(string predicate)
    {
        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            await using var command = new SqlCommand(
                $"DECLARE @c INT = 0; SELECT @c = @c + 2 FROM (VALUES (1), (2), (3), (4), (5)) AS t (n) {predicate}; SELECT @c;", connection);
            Assert.Equal(10, Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [Theory]
    [InlineData("LOOP")]
    [InlineData("HASH")]
    [InlineData("MERGE")]
    public async Task AVariableAssignedInAJoinStaysOneValueInThatJoinsPredicateOnBothServers(string algorithm)
    {
        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            await using var command = new SqlCommand(
                "DECLARE @c INT = 0; SELECT @c = @c + 2 FROM (VALUES (1), (2), (3), (4), (5)) AS t (n) JOIN (VALUES (1), (2), (3), (4), (5)) AS u (n) "
                + $"ON u.n = t.n AND t.n > @c + u.n * 0 OPTION ({algorithm} JOIN, MAXDOP 1); SELECT @c;", connection);
            Assert.Equal(10, Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    private static async Task<int> FirstInsertErrorAsync(SqlConnection connection, string table)
    {
        await using var command = new SqlCommand(
            $"BEGIN TRANSACTION; BEGIN TRY INSERT INTO {table} (a, b) VALUES (9, 'ss'), (9, CHAR(223)); SELECT 0; END TRY BEGIN CATCH SELECT ERROR_NUMBER(); END CATCH; ROLLBACK TRANSACTION;",
            connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    public static TheoryData<string> CaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var joinCase in Cases)
        {
            data.Add(joinCase.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public Task ScannerReportsExactlyTheJoinsThatTheEngineFansOutOnBothServers(string name) =>
        AssertAgreementAsync(Cases.Single(c => c.Name == name), fixture.Servers);

    internal static async Task AssertAgreementAsync(JoinCase joinCase, IReadOnlyList<ScannedServer> servers)
    {
        var name = joinCase.Name;
        Assert.NotEmpty(servers);

        foreach (var server in servers)
        {
            await AssertEngineBehaviourAsync(joinCase, server);
        }

        foreach (var server in servers)
        {
            var findings = server.Report.FindingsByRuleId.Values.SelectMany(f => f).OfType<PartialCompositeForeignKeyJoinFinding>()
                .Where(f => ScannedDatabaseFixture.NamesProcedure(f.SourcePath, joinCase.Procedure))
                .ToList();
            Assert.True(joinCase.Reported == findings.Count > 0, $"{name}: the scanner reported {findings.Count} finding(s), expected reported={joinCase.Reported}.");
            if (joinCase.Missing is { } missing)
            {
                Assert.Contains(findings, f => string.Join(',', f.MissingColumnPairs.Select(p => p.ReferencedColumnName)).Equals(missing, StringComparison.OrdinalIgnoreCase));
            }

            var published = ScannedDatabaseFixture.PublishedLocations(server.Report, id => id == FindingRuleIds.PartialCompositeForeignKeyJoinRuleId);
            Assert.Equal(joinCase.Reported, published.Any(m => ScannedDatabaseFixture.NamesProcedure(m, joinCase.Procedure)));
        }
    }

    private static async Task AssertEngineBehaviourAsync(JoinCase joinCase, ScannedServer server)
    {
        await using var connection = server.Connect();
        await connection.OpenAsync();
        await using var command = new SqlCommand(joinCase.MeasureStatement, connection) { CommandTimeout = 60 };
        var label = $"{joinCase.Name} on {server.Label}";

        var maxMatches = Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(joinCase.FansOut == maxMatches > 1, $"{label}: the engine returned at most {maxMatches} row(s) per child row, expected fan-out={joinCase.FansOut}.");
    }
}

public sealed class PartialCompositeForeignKeyCaseSensitiveFixture : ScannedDatabaseFixture
{
    private const string Ddl = """
        CREATE TABLE dbo.RefC (a INT NOT NULL, b INT NULL, CONSTRAINT UQ_RefC UNIQUE (a, b));
        GO
        CREATE TABLE dbo.ChC (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b INT NULL, B INT NULL,
            CONSTRAINT FK_ChC_RefC FOREIGN KEY (a, b) REFERENCES dbo.RefC (a, b));
        GO
        INSERT INTO dbo.RefC (a, b) VALUES (1, 5), (1, NULL);
        INSERT INTO dbo.ChC (id, a, b, B) VALUES (1, 1, 5, NULL);
        GO
        """;

    protected override string? Collation => "Latin1_General_CS_AS";

    protected override string Script => Ddl + "\n" + string.Concat(PartialCompositeForeignKeyCaseSensitiveEngineAgreementTests.Cases.Select(c =>
        $"CREATE PROCEDURE dbo.{c.Procedure} AS BEGIN {c.ModuleStatement} END\nGO\n"));
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.PartialCompositeForeignKeyJoinRuleId)]
public sealed class PartialCompositeForeignKeyCaseSensitiveEngineAgreementTests(PartialCompositeForeignKeyCaseSensitiveFixture fixture) : IClassFixture<PartialCompositeForeignKeyCaseSensitiveFixture>
{
    private const string ChildC = "dbo.ChC c JOIN dbo.RefC p ON c.a = p.a AND ";

    internal static readonly PartialCompositeForeignKeyWrappedPairEngineAgreementTests.JoinCase[] Cases =
    [
        new("NullSafeWithDifferentlyCasedNullTestedColumn", ChildC + "(c.b = p.b OR (c.B IS NULL AND p.b IS NULL))", null, "c.id", true, true, "b"),
        new("NullSafeWithMatchingCasedColumns", ChildC + "(c.b = p.b OR (c.b IS NULL AND p.b IS NULL))", null, "c.id", false, false),
    ];

    public static TheoryData<string> CaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var joinCase in Cases)
        {
            data.Add(joinCase.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public Task ScannerReportsExactlyTheJoinsThatTheEngineFansOutInACaseSensitiveDatabaseOnBothServers(string name) =>
        PartialCompositeForeignKeyWrappedPairEngineAgreementTests.AssertAgreementAsync(Cases.Single(c => c.Name == name), fixture.Servers);
}
