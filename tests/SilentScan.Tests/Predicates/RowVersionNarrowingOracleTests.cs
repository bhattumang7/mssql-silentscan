using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossLengthTruncationRuleId)]
public sealed class RowVersionNarrowingOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.Rows (Id INT NOT NULL, Version ROWVERSION);
        CREATE TABLE dbo.Marks (Narrow INT NULL, Short SMALLINT NULL, Wide BIGINT NULL, Raw BINARY(8) NULL);
        INSERT INTO dbo.Rows (Id) VALUES (1);
        """;

    [Theory]
    [InlineData("Narrow", true)]
    [InlineData("Short", true)]
    [InlineData("Wide", false)]
    [InlineData("Raw", false)]
    public async Task RowVersionWrittenToASmallerNumber_IsReportedWhenItsHighBytesAreCut(string column, bool cut)
    {
        var statement = $"INSERT INTO dbo.Marks ({column}) SELECT Version FROM dbo.Rows;";

        await using var connection = new SqlConnection(Options.BuildConnectionString(DatabaseName));
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            $"SELECT CASE WHEN CAST(CAST(CAST(CAST(0x0000000100000005 AS BINARY(8)) AS {TypeOf(column)}) AS BINARY(8)) AS BIGINT) = 4294967301 THEN 0 ELSE 1 END;",
            connection);
        var lost = column != "Raw" && (int)(await command.ExecuteScalarAsync())! == 1;

        var report = await EngineAuthoritativeScan.ScanOnAsync(Ddl + $"\nGO\nCREATE PROCEDURE dbo.P AS BEGIN {statement} END\nGO\n", Options, null);
        var findings = report.FindingsByRuleId.Values.SelectMany(group => group)
            .OfType<WriteLossFinding>()
            .Where(finding => finding.Kind == WriteLossKind.LengthTruncation);

        Assert.Equal(cut, lost);
        Assert.Equal(cut, findings.Any());
    }

    private static string TypeOf(string column) => column switch
    {
        "Narrow" => "INT",
        "Short" => "SMALLINT",
        "Wide" => "BIGINT",
        _ => "BINARY(8)",
    };
}
