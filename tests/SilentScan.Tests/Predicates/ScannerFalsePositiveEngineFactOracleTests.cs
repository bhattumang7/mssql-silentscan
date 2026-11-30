using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Catalog;
using SilentScan.Core.Diagnostics;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class ScannerFalsePositiveEngineFactOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        SET ANSI_PADDING OFF;
        CREATE TABLE dbo.NonPadded (Wide NVARCHAR(20) NULL, Unbounded VARCHAR(MAX) NULL, UnboundedBytes VARBINARY(MAX) NULL, Bounded VARCHAR(20) NULL);
        GO
        SET ANSI_PADDING ON;
        CREATE TABLE dbo.Items (Id INT IDENTITY PRIMARY KEY, Grp INT NOT NULL, Payload INT NOT NULL, Flag BIT NOT NULL, Filler CHAR(200) NOT NULL DEFAULT 'x');
        GO
        CREATE INDEX IX_Grp ON dbo.Items (Grp);
        GO
        CREATE INDEX IX_Flag ON dbo.Items (Flag);
        GO
        CREATE TABLE dbo.Checked (
            Approximate REAL NULL CHECK (Approximate <= 0.1),
            Textual VARCHAR(20) NULL CHECK (Textual <= 10.5),
            Exact DECIMAL(5,2) NULL CHECK (Exact <= 0.1));
        GO
        """;

    protected override Task SeedAsync() => ExecuteAsync("""
        INSERT INTO dbo.Items (Grp, Payload, Flag)
        SELECT TOP (50000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) % 5000, 0,
               CASE WHEN ROW_NUMBER() OVER (ORDER BY (SELECT 1)) % 5000 = 0 THEN 1 ELSE 0 END
        FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;
        UPDATE STATISTICS dbo.Items WITH FULLSCAN;
        INSERT INTO dbo.Checked (Approximate, Textual, Exact) VALUES (0.1, '10.54', 0.1);
        """);

    [Theory]
    [Trait("Rule", FindingRuleIds.ColumnAnsiPaddingOffRuleId)]
    [InlineData("Wide", "N'ab  '", 8)]
    [InlineData("Unbounded", "'ab  '", 4)]
    [InlineData("UnboundedBytes", "0x4100", 2)]
    [InlineData("Bounded", "'ab  '", 2)]
    public async Task AnsiPaddingOffColumn_TrimsOnlyBoundedNonUnicodeValues(string column, string value, int storedLength)
    {
        await ExecuteAsync($"INSERT INTO dbo.NonPadded ({column}) VALUES ({value});");

        Assert.Equal(storedLength, await ScalarAsync<int>($"SELECT MAX(DATALENGTH({column})) FROM dbo.NonPadded;"));
    }

    [Theory]
    [Trait("Rule", FindingRuleIds.QueryAntiPatternChecksumComparisonRuleId)]
    [InlineData("SMALLINT", -32768, 65536)]
    [InlineData("TINYINT", 0, 256)]
    public async Task Checksum_GivesEverySmallIntegerValueAndNullADistinctResult(string type, int lowest, int count)
    {
        var distinct = await ScalarAsync<int>($"""
            WITH n AS (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) - 1 AS i FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b),
                 v AS (SELECT CAST(i + ({lowest}) AS {type}) AS s FROM n UNION ALL SELECT CAST(NULL AS {type}))
            SELECT COUNT(DISTINCT CHECKSUM(s)) FROM v;
            """);

        Assert.Equal(count + 1, distinct);
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.QueryAntiPatternChecksumComparisonRuleId)]
    public async Task Checksum_OfANullIntegerCollidesWithTheLargestInteger()
    {
        Assert.Equal(1, await ScalarAsync<int>(
            "DECLARE @a INT, @b INT = 2147483647; SELECT CASE WHEN CHECKSUM(@a) = CHECKSUM(@b) THEN 1 ELSE 0 END;"));
        Assert.Equal(1, await ScalarAsync<int>(
            "DECLARE @a SMALLINT = -1, @b INT = 65535; SELECT CASE WHEN CHECKSUM(@a) = CHECKSUM(@b) THEN 1 ELSE 0 END;"));
    }

    [Theory]
    [Trait("Rule", FindingRuleIds.Tier1CastOrConvertOnColumnRuleId)]
    [InlineData("CAST(Flag AS INT) = 1", true)]
    [InlineData("CAST(Grp AS BIT) = 1", false)]
    public async Task CastOfAnIndexedColumn_KeepsTheSeekOnlyFromBit(string predicate, bool seeks)
    {
        var plan = await PlanInSessionAsync(string.Empty, $"SELECT Id FROM dbo.Items WHERE {predicate};");

        Assert.Equal(seeks, PhysicalOperators(plan).Contains("Index Seek"));
    }

    [Theory]
    [Trait("Rule", FindingRuleIds.IndexCoverageKeyLookupProneIndexRuleId)]
    [InlineData("UPDATE dbo.Items SET Payload = 1 WHERE Grp = 5;", false)]
    [InlineData("UPDATE dbo.Items SET Payload += 1 WHERE Grp = 5;", true)]
    [InlineData("UPDATE dbo.Items SET Payload = Payload + 1 WHERE Grp = 5;", true)]
    [InlineData("SELECT Payload FROM dbo.Items WHERE Grp = 5;", true)]
    public async Task UpdateOfAnUncoveredColumn_NeedsALookupOnlyWhenItReadsTheColumn(string statement, bool looksUp)
    {
        var plan = await PlanInSessionAsync(string.Empty, statement);

        Assert.Contains("Index Seek", PhysicalOperators(plan));
        Assert.Equal(looksUp, plan.Descendants().Any(e => (string?)e.Attribute("Lookup") is "1" or "true"));
    }

    [Theory]
    [Trait("Rule", FindingRuleIds.MultiReferencedCteRuleId)]
    [InlineData("UPDATE c SET Payload = 2 FROM c;", 1)]
    [InlineData("DELETE c FROM c;", 1)]
    [InlineData("UPDATE c SET Payload = 2 FROM c INNER JOIN c AS d ON c.Id = d.Id;", 2)]
    public async Task ModificationOfACte_ReadsItOnceForTheTargetAndItsFromReference(string statement, int reads)
    {
        var plan = await PlanInSessionAsync(
            string.Empty, $"WITH c AS (SELECT TOP (10) Id, Payload FROM dbo.Items ORDER BY Id) {statement}");

        Assert.Equal(reads, PhysicalOperators(plan).Count(o => o == "Top"));
    }

    [Theory]
    [Trait("Rule", FindingRuleIds.CheckConstraintPredicateContradictionIntervalRuleId)]
    [InlineData("Approximate >= 0.1000000001", 1)]
    [InlineData("Textual >= 10.51", 1)]
    [InlineData("Exact >= 0.1000000001", 0)]
    public async Task CheckConstraintBound_RulesOutRowsOnlyForExactColumnTypes(string predicate, int rows)
    {
        Assert.Equal(rows, await ScalarAsync<int>($"SELECT COUNT(*) FROM dbo.Checked WHERE {predicate};"));
    }

    [Theory]
    [Trait("Rule", FindingRuleIds.CartesianJoinAlwaysFalseInnerJoinPredicateRuleId)]
    [InlineData("'a' = 'A'", 1)]
    [InlineData("'a' = 'a '", 1)]
    [InlineData("'a' = 'b'", 0)]
    public async Task StringLiteralJoinPredicate_IsDecidedByTheCollation(string predicate, int rows)
    {
        Assert.Equal(rows, await ScalarAsync<int>(
            $"SELECT COUNT(*) FROM (VALUES (1)) AS a (Id) INNER JOIN (VALUES (1)) AS b (Id) ON a.Id = b.Id AND {predicate};"));
    }

    [Theory]
    [Trait("Rule", FindingRuleIds.PartialCompositeForeignKeyJoinRuleId)]
    [InlineData("l.Revision IS NOT DISTINCT FROM o.Revision", 1)]
    [InlineData("1 = 1", 2)]
    public async Task NullSafeEquality_RestrictsTheJoinToTheMatchingKeyColumn(string secondPredicate, int rows)
    {
        Assert.Equal(rows, await ScalarAsync<int>($"""
            SELECT COUNT(*)
            FROM (VALUES (1, 1)) AS l (OrderId, Revision)
            INNER JOIN (VALUES (1, 1), (1, 2)) AS o (OrderId, Revision) ON l.OrderId = o.OrderId AND {secondPredicate};
            """));
    }

    [Theory]
    [Trait("Rule", FindingRuleIds.WriteLossConcatenationTruncationRuleId)]
    [InlineData(1, 100, 8000)]
    [InlineData(1, 99, 8001)]
    [InlineData(7950, 100, 8049)]
    public async Task Stuff_IsCutOnlyWhenTheLengthLeftAfterTheDeletionPassesTheCap(int start, int deleted, int uncut)
    {
        var script = SqlScriptParser.ParseText(
            "test.sql",
            $"DECLARE @l VARCHAR(8000), @r VARCHAR(100); DECLARE @target VARCHAR(MAX); SET @target = STUFF(@l, {start}, {deleted}, @r);");
        var catalog = CatalogBuilder.Build([script]);
        var findings = TypedPredicateExtractor.Extract(
            script, catalog, LineageResolver.Resolve(catalog, [script]),
            callGraph: ProcCallGraphBuilder.Build([script], catalog, new SkipLedger())).WriteLossFindings;

        Assert.Equal(uncut > 8000, findings.Any(f => f.Kind == WriteLossKind.ConcatenationTruncation));

        var rows = await RowsAsync($"""
            DECLARE @l VARCHAR(8000) = REPLICATE('a', 8000), @r VARCHAR(100) = REPLICATE('b', 100);
            DECLARE @wide VARCHAR(MAX) = @l;
            SELECT DATALENGTH(STUFF(@wide, {start}, {deleted}, @r)), DATALENGTH(STUFF(@l, {start}, {deleted}, @r));
            """);

        Assert.Equal(uncut, Convert.ToInt32(rows[0][0], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(Math.Min(uncut, 8000), Convert.ToInt32(rows[0][1], System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [Trait("Rule", FindingRuleIds.BoundedStringBuiltinTruncationReplaceResultTruncatedRuleId)]
    [InlineData(9000, 9000)]
    [InlineData(8000, 8000)]
    public async Task RegexpReplace_KeepsEveryByteOfAReplacementPastCap(int replacementLength, int resultLength)
    {
        await using var connection = new SqlConnection(SqlServerOptions.LocalDockerLatest.BuildConnectionString("tempdb"));
        await connection.OpenAsync();

        var length = await ScalarAsync<int>(
            connection, $"SELECT DATALENGTH(REGEXP_REPLACE('a', 'a', '{new string('z', replacementLength)}'));");

        Assert.Equal(resultLength, length);
    }

    private static List<string> PhysicalOperators(XDocument plan) =>
        plan.Descendants().Select(e => (string?)e.Attribute("PhysicalOp")).OfType<string>().ToList();
}
