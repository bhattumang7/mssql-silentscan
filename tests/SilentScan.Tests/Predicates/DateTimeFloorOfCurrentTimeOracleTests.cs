using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskDateTimeFloorByIntegerCastRuleId)]
public sealed class DateTimeFloorOfCurrentTimeOracleTests
{
    [Theory]
    [InlineData("GETDATE()")]
    [InlineData("CURRENT_TIMESTAMP")]
    [InlineData("GETUTCDATE()")]
    public async Task FlooringTheCurrentTimeThroughInt_RoundsAnAfternoonToTomorrow_AndIsReported(string now)
    {
        await using var connection = new SqlConnection(SqlServerOptions.LocalDocker.BuildConnectionString());
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            $"SELECT CASE WHEN CAST(CAST({now} AS INT) AS DATETIME) = DATEADD(DAY, CASE WHEN DATEPART(HOUR, {now}) >= 12 THEN 1 ELSE 0 END, CAST(CAST({now} AS DATE) AS DATETIME)) THEN 1 ELSE 0 END;",
            connection);

        Assert.Equal(1, (int)(await command.ExecuteScalarAsync())!);

        var report = await EngineAuthoritativeScan.ScanAsync($"CREATE PROCEDURE dbo.P AS BEGIN SELECT CAST(CAST({now} AS INT) AS DATETIME); END");
        Assert.Single(
            report.FindingsByRuleId.Values.SelectMany(group => group).OfType<ControlFlowRiskFinding>(),
            finding => finding.Kind == ControlFlowRiskFindingKind.DateTimeFloorByIntegerCast);
    }
}
