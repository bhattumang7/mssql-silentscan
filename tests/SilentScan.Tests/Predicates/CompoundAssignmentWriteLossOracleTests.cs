using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossNumericScaleNarrowingRuleId)]
public sealed class CompoundAssignmentWriteLossOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.Amounts (Amount DECIMAL(10,2) NOT NULL, Rate DECIMAL(10,4) NOT NULL, Step DECIMAL(10,2) NOT NULL);
        INSERT INTO dbo.Amounts VALUES (1.01, 1.2345, 1.00);
        """;

    [Theory]
    [InlineData("UPDATE dbo.Amounts SET Amount *= Rate;", true)]
    [InlineData("UPDATE dbo.Amounts SET Amount *= Step;", true)]
    [InlineData("UPDATE dbo.Amounts SET Amount /= 3;", true)]
    [InlineData("DECLARE @v DECIMAL(10,2) = 1.01; SET @v /= 3;", true)]
    [InlineData("UPDATE dbo.Amounts SET Amount += Step;", false)]
    [InlineData("DECLARE @v DECIMAL(10,2) = 1.01, @r DECIMAL(10,4) = 1.2345; SET @v *= @r;", true)]
    [InlineData("DECLARE @v DECIMAL(10,2) = 1.01, @s DECIMAL(10,2) = 1; SET @v += @s;", false)]
    public async Task CompoundAssignment_IsReportedWhenTheCombinedValueLosesScale(string statement, bool loses)
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString(DatabaseName));
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            "SELECT CASE WHEN CAST(CAST(1.01 AS DECIMAL(10,2)) * CAST(1.2345 AS DECIMAL(10,4)) AS DECIMAL(10,2)) <> CAST(1.01 AS DECIMAL(10,2)) * CAST(1.2345 AS DECIMAL(10,4)) THEN 1 ELSE 0 END;",
            connection);
        Assert.Equal(1, (int)(await command.ExecuteScalarAsync())!);

        var report = await EngineAuthoritativeScan.ScanOnAsync(Ddl + $"\nGO\nCREATE PROCEDURE dbo.P AS BEGIN {statement} END\nGO\n", Options, null);
        var findings = report.FindingsByRuleId.Values.SelectMany(group => group)
            .OfType<WriteLossFinding>()
            .Where(finding => finding.Kind == WriteLossKind.NumericScaleNarrowing);

        await using var run = new SqlCommand(statement, connection);
        await run.ExecuteNonQueryAsync();
        Assert.Equal(loses, findings.Any());
    }
}
