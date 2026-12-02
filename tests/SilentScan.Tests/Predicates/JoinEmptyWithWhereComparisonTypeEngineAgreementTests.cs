using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class JoinEmptyComparisonTypeFixture : ScannedDatabaseFixture
{
    protected override string Script => string.Concat(JoinEmptyWithWhereComparisonTypeEngineAgreementTests.Cases.Select(c =>
        $"CREATE TABLE dbo.{c.Name}_A (x {c.TypeA} NOT NULL);\nCREATE TABLE dbo.{c.Name}_B (y {c.TypeB} NOT NULL);\n"
        + $"INSERT INTO dbo.{c.Name}_A (x) VALUES {c.RowsA};\nINSERT INTO dbo.{c.Name}_B (y) VALUES {c.RowsB};\nGO\n"
        + (c.Through == JoinSource.View
            ? $"CREATE VIEW dbo.{c.Name}_VA AS SELECT x FROM dbo.{c.Name}_A;\nGO\nCREATE VIEW dbo.{c.Name}_VB AS SELECT y FROM dbo.{c.Name}_B;\nGO\n"
            : string.Empty)
        + $"CREATE PROCEDURE dbo.{c.Procedure} AS BEGIN {Body(c)} END\nGO\n"));

    private static string Body(JoinEmptyWithWhereComparisonTypeEngineAgreementTests.JoinCase c)
    {
        var (setup, left, right) = c.Through switch
        {
            JoinSource.View => (string.Empty, $"dbo.{c.Name}_VA", $"dbo.{c.Name}_VB"),
            JoinSource.TempTable => (
                $"CREATE TABLE #a (x {c.TypeA} NOT NULL); CREATE TABLE #b (y {c.TypeB} NOT NULL); "
                    + $"INSERT INTO #a (x) SELECT x FROM dbo.{c.Name}_A; INSERT INTO #b (y) SELECT y FROM dbo.{c.Name}_B; ",
                "#a",
                "#b"),
            JoinSource.CommonTableExpression => (
                $"WITH ca AS (SELECT x FROM dbo.{c.Name}_A), cb AS (SELECT y FROM dbo.{c.Name}_B) ", "ca", "cb"),
            _ => (string.Empty, $"dbo.{c.Name}_A", $"dbo.{c.Name}_B"),
        };
        var terminated = c.Through == JoinSource.CommonTableExpression ? ";" : string.Empty;
        var chained = c.Through == JoinSource.Chain ? $"INNER JOIN {left} c ON c.x = a.x " : string.Empty;
        return $"SET NOCOUNT ON{terminated}; {setup}SELECT COUNT(*) FROM {left} a {chained}INNER JOIN {right} b ON a.x = b.y WHERE {c.WhereA} AND {c.WhereB};";
    }
}

public enum JoinSource
{
    Table,
    View,
    TempTable,
    CommonTableExpression,
    Chain,
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.CartesianJoinJoinPredicateEmptyWithWhereClauseRuleId)]
public sealed class JoinEmptyWithWhereComparisonTypeEngineAgreementTests(JoinEmptyComparisonTypeFixture fixture) : IClassFixture<JoinEmptyComparisonTypeFixture>
{
    internal sealed record JoinCase(
        string Name, string TypeA, string TypeB, string RowsA, string RowsB, string WhereA, string WhereB, bool Empty, bool? Reported = null,
        JoinSource Through = JoinSource.Table)
    {
        public string Procedure => "Case_" + Name;

        public bool ExpectReported => Reported ?? Empty;
    }

    private const string Large = "(9007199254740993)";

    private const string LargeEven = "(9007199254740992)";

    private const string OneAndTwo = "(1), (2)";

    private const string Days = "('19000102'), ('19000103')";

    internal static readonly JoinCase[] Cases =
    [
        new("BigIntFloat", "BIGINT", "FLOAT", Large, LargeEven, "a.x = 9007199254740993", "b.y = 9007199254740992", false),
        new("FloatBigInt", "FLOAT", "BIGINT", LargeEven, Large, "a.x = 9007199254740992", "b.y = 9007199254740993", false),
        new("BigIntFloatRange", "BIGINT", "FLOAT", Large, LargeEven, "a.x > 9007199254740992", "b.y <= 9007199254740992", false),
        new("IntReal", "INT", "REAL", "(16777217)", "(16777216)", "a.x = 16777217", "b.y = 16777216", false),
        new("DecimalFloat", "DECIMAL(30,0)", "FLOAT", "(100000000000000000001)", "(100000000000000000000)", "a.x = 100000000000000000001", "b.y = 100000000000000000000", false),
        new("DecimalFractionFloat", "DECIMAL(20,18)", "FLOAT", "(0.100000000000000001)", "(0.1)", "a.x = 0.100000000000000001", "b.y = 0.1", false),
        new("DecimalFloatTouchingBounds", "DECIMAL(20,18)", "FLOAT", "(9.999999999999999999)", "(10)", "a.x < 10", "b.y >= 10", false),
        new("MoneyFloat", "MONEY", "FLOAT", "(922337203685477.5807)", "(922337203685477.6)", "a.x = 922337203685477.5807", "b.y = 922337203685477.6", false),
        new("FloatFloatCloseLiterals", "FLOAT", "FLOAT", "(0.1)", "(0.1)", "a.x = 0.1", "b.y = 0.10000000000000001", false),
        new("FloatPinnedTwiceByCloseLiterals", "FLOAT", "FLOAT", "(0.1)", "(0.1)", "a.x = 0.1 AND a.x = 0.10000000000000001", "b.y = 0.1", false),
        new("RealRealCloseLiterals", "REAL", "REAL", "(16777216)", "(16777216)", "a.x = 16777216", "b.y = 16777217", false),
        new("RealRealFractionLiterals", "REAL", "REAL", "(0.1)", "(0.1)", "a.x = 0.1", "b.y = 0.1000000001", false),
        new("RealFloatCloseLiterals", "REAL", "FLOAT", "(1)", "(1)", "a.x = 1", "b.y = 1.00000000000000000001", false),
        new("FloatVarcharIntegerLiterals", "VARCHAR(30)", "FLOAT", "('9007199254740993')", LargeEven, "a.x = 9007199254740993", "b.y = 9007199254740992", false),
        new("VarcharDecimalLiterals", "VARCHAR(20)", "VARCHAR(20)", "('1.54')", "('1.54')", "a.x = 1.5", "b.y = 1.54", false),
        new("NVarcharDecimalLiterals", "NVARCHAR(20)", "NVARCHAR(20)", "(N'1.54')", "(N'1.54')", "a.x = 1.5", "b.y = 1.54", false),
        new("VarcharMoneyLiteral", "VARCHAR(20)", "VARCHAR(20)", "('1.00001')", "('1.00001')", "a.x = $1", "b.y = 1.00001", false),
        new("DateTimeDecimalLiterals", "DATETIME", "DATETIME", "('19000102')", "('19000102')", "a.x = 1", "b.y = 1.00000001", false),
        new("SmallDateTimeDecimalLiterals", "SMALLDATETIME", "SMALLDATETIME", "('19000102')", "('19000102')", "a.x = 1", "b.y = 1.0001", false),
        new("DateTimeDecimalJoin", "DATETIME", "DECIMAL(20,10)", "('19000103')", "(1.9999999999)", "a.x = 2", "b.y <= 1.9999999999", false),
        new("DateTimeFloatJoin", "DATETIME", "FLOAT", "('19000103')", "(1.9999999999)", "a.x = 2", "b.y <= 1.9999999999", false),
        new("IntInt", "INT", "INT", OneAndTwo, OneAndTwo, "a.x = 1", "b.y = 2", true),
        new("IntDecimal", "INT", "DECIMAL(10,2)", OneAndTwo, "(1), (1.5)", "a.x = 1", "b.y = 1.5", true),
        new("BigIntBigInt", "BIGINT", "BIGINT", Large, LargeEven, "a.x = 9007199254740993", "b.y = 9007199254740992", true),
        new("LongDecimals", "DECIMAL(38,20)", "DECIMAL(38,0)", "(1.00000000000000000001)", "(1)", "a.x > 1", "b.y <= 1", true),
        new("MoneyDecimal", "MONEY", "DECIMAL(10,5)", "(1)", "(1.00001)", "a.x = 1", "b.y = 1.00001", true),
        new("BitBit", "BIT", "BIT", "(0), (1)", "(0), (1)", "a.x = 0", "b.y = 1", true),
        new("VarcharIntegerLiterals", "VARCHAR(20)", "VARCHAR(20)", "('1'), ('2')", "('1'), ('2')", "a.x = 1", "b.y = 2", true),
        new("VarcharIntIntegerLiterals", "VARCHAR(20)", "INT", "('1'), ('2')", OneAndTwo, "a.x = 1", "b.y = 2", true),
        new("DateTimeIntegerLiterals", "DATETIME", "DATETIME", Days, Days, "a.x = 1", "b.y = 2", true),
        new("SqlVariantIntegerLiterals", "SQL_VARIANT", "SQL_VARIANT", OneAndTwo, OneAndTwo, "a.x = 1", "b.y = 2", true),
        new("FloatFloatApart", "FLOAT", "FLOAT", "(0.1), (0.2)", "(0.1), (0.2)", "a.x = 0.1", "b.y = 0.2", true),
        new("RealRealApart", "REAL", "REAL", OneAndTwo, OneAndTwo, "a.x = 1", "b.y = 2", true),
        new("RealFloatApart", "REAL", "FLOAT", OneAndTwo, OneAndTwo, "a.x = 1", "b.y = 2", true),
        new("BigIntFloatApart", "BIGINT", "FLOAT", "(5), (10)", "(5), (10)", "a.x = 5", "b.y = 10", true),
        new("IntRealRangesApart", "INT", "REAL", "(101), (5)", "(101), (5)", "a.x > 100", "b.y < 10", true),
        new("FloatFloatTouchingBounds", "FLOAT", "FLOAT", "(9), (10)", "(9), (10)", "a.x < 10", "b.y >= 10", true),
        new("RealRealTouchingBounds", "REAL", "REAL", "(9), (10)", "(10), (11)", "a.x <= 10", "b.y > 10", true),
        new("FloatExcludedValue", "FLOAT", "FLOAT", "(5), (6)", "(5), (6)", "a.x = 5", "b.y <> 5", true),
        new("FloatVariant", "FLOAT", "SQL_VARIANT", "(1)", "(CAST(1 AS FLOAT))", "a.x <= 5", "b.y >= 10", false),
        new("RealVariant", "REAL", "SQL_VARIANT", "(1)", "(CAST(1 AS REAL))", "a.x <= 5", "b.y >= 10", false),
        new("VarcharVariant", "VARCHAR(20)", "SQL_VARIANT", "('200')", "(CAST('200' AS VARCHAR(20)))", "a.x > 100", "b.y < 10", false),
        new("IntVariant", "INT", "SQL_VARIANT", "(1), (200)", "(1), (200)", "a.x <= 5", "b.y >= 10", true),
        new("ViewDecimalLiteralsApart", "DECIMAL(10,2)", "DECIMAL(10,2)", "(1.5), (2.5)", "(1.5), (2.5)", "a.x = 1.5", "b.y = 2.5", true, Through: JoinSource.View),
        new("ViewBigIntFloat", "BIGINT", "FLOAT", Large, LargeEven, "a.x = 9007199254740993", "b.y = 9007199254740992", false, Through: JoinSource.View),
        new("TempDecimalLiteralsApart", "DECIMAL(10,2)", "DECIMAL(10,2)", "(1.5), (2.5)", "(1.5), (2.5)", "a.x = 1.5", "b.y = 2.5", true, Through: JoinSource.TempTable),
        new("TempBigIntFloat", "BIGINT", "FLOAT", Large, LargeEven, "a.x = 9007199254740993", "b.y = 9007199254740992", false, Through: JoinSource.TempTable),
        new("BigIntFloatTouchingBounds", "BIGINT", "FLOAT", "(9), (10)", "(9), (10)", "a.x < 10", "b.y >= 10", true),
        new("FloatLiteralsBarelyApart", "FLOAT", "FLOAT", "(1.0000000000001), (1.0000000000002)", "(1.0000000000001), (1.0000000000002)", "a.x = 1.0000000000001", "b.y = 1.0000000000002", true),
        new("VarcharDecimalLiteralsApart", "VARCHAR(20)", "VARCHAR(20)", "('1.5'), ('2.5')", "('1.5'), ('2.5')", "a.x = 1.5", "b.y = 2.5", true),
        new("VarcharDecimalRangesApart", "VARCHAR(20)", "VARCHAR(20)", "('1.2'), ('2.8')", "('1.2'), ('2.8')", "a.x > 2.5", "b.y < 1.5", true),
        new("VarcharRoundingAtTheHalf", "VARCHAR(20)", "VARCHAR(20)", "('1.45')", "('1.45')", "a.x = 1.5", "b.y = 1.45", false),
        new("VarcharRoundingBelowAStrictBound", "VARCHAR(20)", "VARCHAR(20)", "('1.46')", "('1.46')", "a.x > 1.4", "b.y < 1.47", false),
        new("DateTimeDecimalLiteralsApart", "DATETIME", "DATETIME", "('19000102 12:00'), ('19000103 12:00')", "('19000102 12:00'), ('19000103 12:00')", "a.x = 1.5", "b.y = 2.5", true),
        new("SmallDateTimeDecimalLiteralsFarApart", "SMALLDATETIME", "DATETIME", "('19000102 12:00'), ('19000103 12:00')", "('19000102 12:00'), ('19000103 12:00')", "a.x = 1.5", "b.y = 2.5", true),
        new("DateTimeIntJoinApart", "DATETIME", "INT", Days, OneAndTwo, "a.x = 1", "b.y = 2", true),
        new("DateTimeDecimalJoinApart", "DATETIME", "DECIMAL(20,10)", "('19000104')", "(1.9999999999)", "a.x = 3", "b.y <= 1.9999999999", true),
        new("DateTimeFloatJoinApart", "FLOAT", "DATETIME", "(1.5)", "('19000103 12:00')", "a.x <= 1.5", "b.y = 2.5", true),
        new("DateTimeIntTouchingBounds", "DATETIME", "INT", "('19000102 23:59:59.997')", "(1), (2)", "a.x < 2", "b.y >= 2", true, false),
        new("DateTimeSmallDateTimeRounding", "SMALLDATETIME", "DATETIME", "('19000102 00:00')", "('19000102 00:00')", "a.x = 1.0001", "b.y = 1", false),
        new("MoneyFloatApart", "MONEY", "FLOAT", "(1.5), (2.5)", "(1.5), (2.5)", "a.x = 1.5", "b.y = 2.5", true),
        new("DecimalFloatOneStepApart", "DECIMAL(20,18)", "FLOAT", "(0.100000000000000020)", "(0.1)", "a.x = 0.100000000000000020", "b.y = 0.1", true),
        new("IntRealTouchingBeyondPrecision", "INT", "REAL", "(16777216)", "(16777216)", "a.x < 16777217", "b.y >= 16777217", false),
        new("DecimalLiteralsBeyondTheScannerPrecision", "DECIMAL(38,31)", "DECIMAL(38,31)", "(1.0000000000000000000000000000005)", "(1.0000000000000000000000000000005)", "a.x > 1.0000000000000000000000000000001", "b.y < 1.0000000000000000000000000000009", false),
        new("CteDecimalLiteralsApart", "DECIMAL(10,2)", "DECIMAL(10,2)", "(1.5), (2.5)", "(1.5), (2.5)", "a.x = 1.5", "b.y = 2.5", true, Through: JoinSource.CommonTableExpression),
        new("CteBigIntFloat", "BIGINT", "FLOAT", Large, LargeEven, "a.x = 9007199254740993", "b.y = 9007199254740992", false, Through: JoinSource.CommonTableExpression),
        new("CteStringDecimalLiterals", "VARCHAR(20)", "VARCHAR(20)", "('1.54')", "('1.54')", "a.x = 1.5", "b.y = 1.54", false, Through: JoinSource.CommonTableExpression),
        new("BetweenRangesApart", "INT", "BIGINT", "(1), (3)", "(1), (3)", "a.x BETWEEN 1 AND 2", "b.y BETWEEN 3 AND 4", true),
        new("BetweenFloatApart", "FLOAT", "INT", "(1.5), (3)", "(1), (3)", "a.x BETWEEN 1.25 AND 2.5", "b.y = 3", true),
        new("BetweenTouching", "INT", "INT", "(1), (3)", "(1), (3)", "a.x BETWEEN 1 AND 3", "b.y BETWEEN 3 AND 4", false),
        new("IntTouchingStrictBounds", "INT", "INT", "(9), (10)", "(9), (10)", "a.x < 10", "b.y > 9", true),
        new("DecimalStrictBoundsWithinOneStep", "DECIMAL(10,2)", "DECIMAL(10,2)", "(1.01)", "(1.01)", "a.x > 1.00", "b.y < 1.02", false),
        new("DecimalStrictBoundsNoStepBetween", "DECIMAL(10,2)", "DECIMAL(10,2)", "(1.00), (1.01)", "(1.00), (1.01)", "a.x > 1.00", "b.y < 1.01", true),
        new("StringDecimalColumnRounding", "VARCHAR(20)", "DECIMAL(10,0)", "('1.4')", "(1)", "a.x = 1.4", "b.y = 1", false),
        new("StringFloatJoinApart", "VARCHAR(20)", "FLOAT", "('1.5'), ('2.5')", "(1.5), (2.5)", "a.x = 1.5", "b.y = 2.5", true),
        new("StringRealJoinRounding", "VARCHAR(20)", "REAL", "('16777217')", "(16777216)", "a.x = 16777217", "b.y = 16777216", false),
        new("RealIntTouchingStrictBounds", "REAL", "INT", "(9), (10)", "(9), (10)", "a.x < 10", "b.y >= 10", true),
        new("ChainedJoinApart", "INT", "INT", "(1), (2)", "(1), (2)", "a.x = 1", "b.y = 2", true, Through: JoinSource.Chain),
        new("ChainedJoinEqual", "INT", "INT", "(1), (2)", "(1), (2)", "a.x = 1", "b.y = 1", false, Through: JoinSource.Chain),
        new("ChainedJoinThroughStrings", "VARCHAR(20)", "VARCHAR(20)", "('1.54')", "('1.54')", "a.x = 1.5", "b.y = 1.54", false, Through: JoinSource.Chain),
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
    public async Task ScannerCallsTheJoinEmptyOnlyWhereTheEngineReturnsNoRowsOnBothServers(string name)
    {
        var joinCase = Cases.Single(c => c.Name == name);
        Assert.Equal(2, fixture.Servers.Count);

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            var sideA = await CountAsync(connection, $"SELECT COUNT(*) FROM dbo.{name}_A a WHERE {joinCase.WhereA};");
            var sideB = await CountAsync(connection, $"SELECT COUNT(*) FROM dbo.{name}_B b WHERE {joinCase.WhereB};");
            var joined = await CountAsync(connection, $"EXEC dbo.{joinCase.Procedure};");
            var label = $"{name} on {server.Label}: side counts {sideA} and {sideB}, joined {joined}";
            Assert.True(sideA > 0 && sideB > 0, label);
            Assert.True(joinCase.Empty == (joined == 0), $"{label}, expected empty={joinCase.Empty}.");
        }

        foreach (var server in fixture.Servers)
        {
            var findings = server.Report.FindingsByRuleId.Values.SelectMany(f => f).OfType<CartesianJoinFinding>()
                .Count(f => f.Kind == CartesianJoinKind.JoinPredicateEmptyWithWhereClause && ScannedDatabaseFixture.NamesProcedure(f.SourcePath, joinCase.Procedure));
            Assert.True(joinCase.ExpectReported == findings > 0, $"{name}: the scanner reported {findings} finding(s), expected reported={joinCase.ExpectReported}.");
            var published = ScannedDatabaseFixture.PublishedLocations(server.Report, id => id == FindingRuleIds.CartesianJoinJoinPredicateEmptyWithWhereClauseRuleId);
            Assert.Equal(joinCase.ExpectReported, published.Any(p => ScannedDatabaseFixture.NamesProcedure(p, joinCase.Procedure)));
        }
    }

    private static async Task<int> CountAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        return (int)(await command.ExecuteScalarAsync())!;
    }
}
