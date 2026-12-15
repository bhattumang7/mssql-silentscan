using Microsoft.Data.SqlClient;
using SilentScan.Tests.Support;
using SilentScan.Verify.Deployment;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.IndexHintHintedIndexNotSeekableRuleId)]
public sealed class IndexHintOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.Orders (Id INT NOT NULL, Region INT NOT NULL, Status INT NOT NULL);
        GO
        CREATE UNIQUE CLUSTERED INDEX CIX_Orders ON dbo.Orders(Id);
        GO
        CREATE NONCLUSTERED INDEX IX_Orders_Region ON dbo.Orders(Region);
        GO
        """;

    protected override async Task SeedAsync()
    {

        var seedRows = """
            INSERT INTO dbo.Orders (Id, Region, Status)
            SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 50, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 50
            FROM sys.all_objects a CROSS JOIN sys.all_objects b;
            UPDATE STATISTICS dbo.Orders WITH FULLSCAN;
            """;
        await new ScriptDeployer(Options).DeployAsync(seedRows, DatabaseName);
    }

    [Fact]
    public async Task HintNamingNonexistentIndex_RaisesMsg308()
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString(DatabaseName));
        await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT * FROM dbo.Orders WITH (INDEX(IX_DoesNotExist)) WHERE Id = 5;", connection);

        var exception = await Assert.ThrowsAsync<SqlException>(() => command.ExecuteNonQueryAsync());
        Assert.Equal(308, exception.Number);
        Assert.Contains("does not exist", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NoHint_PredicateOnClusteredKey_SeeksCleanly()
    {
        var planXml = await new PlanXmlCapture(Options).CaptureAsync(DatabaseName, "SELECT * FROM dbo.Orders WHERE Id = 5;");

        Assert.Contains("PhysicalOp=\"Clustered Index Seek\"", planXml);
    }

    [Theory]
    [InlineData("SELECT COUNT(*) FROM dbo.Orders")]
    [InlineData("SELECT Region FROM dbo.Orders ORDER BY Region")]
    public async Task HintForcingACoveringIndexWithNoPredicate_ProducesTheSamePlanAsNoHint(string statement)
    {
        var capture = new PlanXmlCapture(Options);

        var unhinted = await capture.CaptureAsync(DatabaseName, statement + ";");
        var hinted = await capture.CaptureAsync(DatabaseName, statement.Replace("dbo.Orders", "dbo.Orders WITH (INDEX(IX_Orders_Region))") + ";");

        Assert.Contains("IX_Orders_Region", unhinted);
        Assert.Contains("IX_Orders_Region", hinted);
        Assert.DoesNotContain("Key Lookup", hinted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HintForcingACoveringIndexAgainstAPredicateOnAnotherAccessPath_StillDegradesToScan()
    {
        var planXml = await new PlanXmlCapture(Options).CaptureAsync(
            DatabaseName, "SELECT Id FROM dbo.Orders WITH (INDEX(IX_Orders_Region)) WHERE Id = 5;");

        Assert.Contains("PhysicalOp=\"Index Scan\"", planXml);
    }

    [Fact]
    public async Task HintForcesIndexWhoseLeadingColumnIsUnbound_DegradesToScan()
    {

        var planXml = await new PlanXmlCapture(Options).CaptureAsync(
            DatabaseName, "SELECT * FROM dbo.Orders WITH (INDEX(IX_Orders_Region)) WHERE Id = 5;");

        Assert.Contains("PhysicalOp=\"Index Scan\"", planXml);
        Assert.DoesNotContain("PhysicalOp=\"Index Seek\"", planXml);
    }

    [Fact]
    public async Task HintedScanOrderedByTheLeadingColumn_NeedsNoSort_OrderingByAnotherColumnDoes()
    {
        var ordered = await new PlanXmlCapture(Options).CaptureAsync(
            DatabaseName, "SELECT Id, Region FROM dbo.Orders WITH (INDEX(IX_Orders_Region)) WHERE Id > 5 ORDER BY Region;");
        var unordered = await new PlanXmlCapture(Options).CaptureAsync(
            DatabaseName, "SELECT Id, Region FROM dbo.Orders WITH (INDEX(IX_Orders_Region)) WHERE Id > 5 ORDER BY Id;");

        Assert.Contains("PhysicalOp=\"Index Scan\"", ordered);
        Assert.DoesNotContain("PhysicalOp=\"Sort\"", ordered);
        Assert.Contains("PhysicalOp=\"Index Scan\"", unordered);
        Assert.Contains("PhysicalOp=\"Sort\"", unordered);
    }

    [Fact]
    public async Task HintForcesIndexWhoseLeadingColumnIsBound_StaysASeek()
    {
        var planXml = await new PlanXmlCapture(Options).CaptureAsync(
            DatabaseName, "SELECT * FROM dbo.Orders WITH (INDEX(IX_Orders_Region)) WHERE Region = 5;");

        Assert.Contains("PhysicalOp=\"Index Seek\"", planXml);
    }

    [Theory]
    [InlineData("WITH c AS (SELECT Id, Region FROM dbo.Orders WITH (INDEX(IX_Orders_Region))) SELECT * FROM c WHERE Region = 5;", true)]
    [InlineData("SELECT * FROM (SELECT 5) s(x) CROSS APPLY (SELECT Id, Region FROM dbo.Orders WITH (INDEX(IX_Orders_Region))) t WHERE t.Region = s.x;", true)]
    [InlineData("WITH c AS (SELECT Id, Region, Status FROM dbo.Orders WITH (INDEX(IX_Orders_Region))) SELECT * FROM c WHERE Status = 5;", false)]
    public async Task HintUnderCteOrApplyFilteredFromOutside_ScannerAgreesWithTheEnginesSeekOrScan(string sql, bool seeks)
    {
        var plan = await new PlanXmlCapture(Options).CaptureAsync(DatabaseName, sql);
        Assert.Equal(seeks, plan.Contains("PhysicalOp=\"Index Seek\"", StringComparison.Ordinal));

        var catalog = await new SilentScan.Verify.Catalog.LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();
        var findings = SilentScan.Core.Predicates.IndexHintScanner.Scan(SilentScan.Core.Parsing.SqlScriptParser.ParseText("t.sql", sql), catalog);
        Assert.Equal(!seeks, findings.Count > 0);
    }

    [Fact]
    public async Task HintWithHavingOrOuterQueryPushdown_SeeksOnSqlServer_AndDoesNotFire()
    {
        var capture = new PlanXmlCapture(Options);
        var havingSql = "SELECT Region, COUNT(*) FROM dbo.Orders WITH (INDEX(IX_Orders_Region)) GROUP BY Region HAVING Region = 5;";
        var pushdownSql = "SELECT d.Id FROM (SELECT Id, Region FROM dbo.Orders WITH (INDEX(IX_Orders_Region))) d WHERE d.Region = 5;";

        var havingPlan = await capture.CaptureAsync(DatabaseName, havingSql);
        var pushdownPlan = await capture.CaptureAsync(DatabaseName, pushdownSql);
        Assert.Contains("PhysicalOp=\"Index Seek\"", havingPlan);
        Assert.Contains("PhysicalOp=\"Index Seek\"", pushdownPlan);

        var catalog = await new SilentScan.Verify.Catalog.LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();
        Assert.Empty(SilentScan.Core.Predicates.IndexHintScanner.Scan(SilentScan.Core.Parsing.SqlScriptParser.ParseText("having.sql", havingSql), catalog));
        Assert.Empty(SilentScan.Core.Predicates.IndexHintScanner.Scan(SilentScan.Core.Parsing.SqlScriptParser.ParseText("pushdown.sql", pushdownSql), catalog));
    }
}
