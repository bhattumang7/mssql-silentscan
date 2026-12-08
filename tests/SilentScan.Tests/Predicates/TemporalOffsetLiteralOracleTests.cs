using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossTemporalOffsetDroppedRuleId)]
public sealed class TemporalOffsetLiteralOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.Seen (Id INT NOT NULL, At DATETIME2(0) NOT NULL, Zoned DATETIMEOFFSET(0) NOT NULL);
        """;

    [Theory]
    [InlineData("At", "2024-01-01T10:00:00+05:00", true)]
    [InlineData("At", "2024-01-01 10:00:00 -03:30", true)]
    [InlineData("At", "2024-01-01T10:00:00+00:00", false)]
    [InlineData("At", "2024-01-01T10:00:00", false)]
    [InlineData("Zoned", "2024-01-01T10:00:00+05:00", false)]
    public async Task OffsetInALiteral_IsReportedWhenTheTargetKeepsTheLocalDigitsOnly(string column, string literal, bool dropped)
    {
        var other = column == "At" ? "Zoned" : "At";
        var statement = $"INSERT INTO dbo.Seen (Id, {column}, {other}) VALUES (1, '{literal}', '2024-01-01T00:00:00');";

        await using var connection = new SqlConnection(Options.BuildConnectionString(DatabaseName));
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            $"DELETE dbo.Seen; {statement} SELECT CASE WHEN DATEDIFF(MINUTE, CAST({column} AS DATETIMEOFFSET(0)), CAST('{literal}' AS DATETIMEOFFSET(0))) <> 0 THEN 1 ELSE 0 END FROM dbo.Seen;",
            connection);
        var shifted = (int)(await command.ExecuteScalarAsync())! == 1;

        var report = await EngineAuthoritativeScan.ScanOnAsync(Ddl + $"\nGO\nCREATE PROCEDURE dbo.P AS BEGIN {statement} END\nGO\n", Options, null);
        var findings = report.FindingsByRuleId.Values.SelectMany(group => group)
            .OfType<WriteLossFinding>()
            .Where(finding => finding.Kind == WriteLossKind.TemporalOffsetDropped);

        Assert.Equal(dropped, shifted);
        Assert.Equal(dropped, findings.Any());
    }
}
