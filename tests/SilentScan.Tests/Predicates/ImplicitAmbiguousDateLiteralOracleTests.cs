using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.AmbiguousDateLiteralConversionRuleId)]
public sealed class ImplicitAmbiguousDateLiteralOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, Placed DATETIME NOT NULL, Due DATE NOT NULL, Code VARCHAR(20) NOT NULL);
        GO
        INSERT INTO dbo.Orders VALUES (1, '20260320', '20260320', 'x');
        GO
        CREATE PROCEDURE dbo.Echo @At DATETIME AS SELECT CONVERT(CHAR(8), @At, 112);
        GO
        """;

    [Theory]
    [InlineData("SELECT COUNT(*) FROM dbo.Orders WHERE Placed >= '2026-04-03';", true)]
    [InlineData("SELECT COUNT(*) FROM dbo.Orders WHERE '03/04/2026' <= Due;", true)]
    [InlineData("SELECT COUNT(*) FROM dbo.Orders WHERE Due BETWEEN '01/01/2026' AND '03/04/2026';", true)]
    [InlineData("SELECT COUNT(*) FROM dbo.Orders WHERE Due IN ('03/04/2026', '20260320') AND Due < '03/04/2026';", true)]
    [InlineData("DECLARE @d DATE = '03/04/2026'; SELECT CONVERT(CHAR(8), @d, 112);", true)]
    [InlineData("DECLARE @d DATETIME; SET @d = '2026-04-03'; SELECT CONVERT(CHAR(8), @d, 112);", true)]
    [InlineData("DECLARE @d DATE = '20260320'; SELECT CASE WHEN @d < '03/04/2026' THEN 1 ELSE 0 END;", true)]
    [InlineData("UPDATE dbo.Orders SET Due = '03/04/2026'; SELECT CONVERT(CHAR(8), Due, 112) FROM dbo.Orders;", true)]
    [InlineData("INSERT INTO dbo.Orders (OrderId, Placed, Due, Code) VALUES (2, '2026-04-03', '20260101', 'y'); SELECT CONVERT(CHAR(8), Placed, 112) FROM dbo.Orders WHERE OrderId = 2;", true)]
    [InlineData("EXEC dbo.Echo @At = '03/04/2026';", true)]
    [InlineData("SELECT CONVERT(CHAR(8), TRY_CAST('03/04/2026' AS DATE), 112);", true)]
    [InlineData("SELECT CONVERT(CHAR(8), DATEADD(DAY, 1, '2026-04-03'), 112);", true)]
    [InlineData("SELECT DATEDIFF(DAY, '03/04/2026', Due) FROM dbo.Orders;", true)]
    [InlineData("SELECT COUNT(*) FROM dbo.Orders WHERE Due >= '2026-04-03';", false)]
    [InlineData("SELECT COUNT(*) FROM dbo.Orders WHERE Placed >= '20260403';", false)]
    [InlineData("SELECT COUNT(*) FROM dbo.Orders WHERE Placed >= '2026-04-03T00:00:00';", false)]
    [InlineData("SELECT COUNT(*) FROM dbo.Orders WHERE Code = '03/04/2026';", false)]
    [InlineData("SELECT CONVERT(CHAR(8), TRY_CONVERT(DATE, '03/04/2026', 103), 112);", false)]
    public async Task LiteralThatBecomesADate_IsReportedExactlyWhenDateFormatChangesTheResult(string statement, bool dependsOnDateFormat)
    {
        var monthFirst = await RunAsync("mdy", statement);
        var dayFirst = await RunAsync("dmy", statement);

        var report = await EngineAuthoritativeScan.ScanOnAsync(Ddl + $"\nCREATE PROCEDURE dbo.P AS BEGIN {statement} END\nGO\n", Options, null);
        var findings = report.FindingsByRuleId.Values.SelectMany(group => group).OfType<AmbiguousDateLiteralConversionFinding>();

        Assert.Equal(dependsOnDateFormat, monthFirst != dayFirst);
        Assert.Equal(dependsOnDateFormat, findings.Any());
    }

    private async Task<string> RunAsync(string dateFormat, string statement)
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString(DatabaseName));
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var command = new SqlCommand($"SET DATEFORMAT {dateFormat}; {statement}", connection, transaction);
        var result = Convert.ToString(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
        await transaction.RollbackAsync();
        return result;
    }
}
