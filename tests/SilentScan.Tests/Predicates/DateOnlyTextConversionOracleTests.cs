using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossTextConversionRuleId)]
public sealed class DateOnlyTextConversionOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDocker;

    private string _databaseName = string.Empty;

    public async Task InitializeAsync() => _databaseName = await BlankDatabasePool.Shared.RentAsync(Options, "SQL_Latin1_General_CP1_CI_AS", null);

    public async Task DisposeAsync() => await BlankDatabasePool.Shared.ReturnAsync(_databaseName);

    [Theory]
    [InlineData(11, false)]
    [InlineData(23, true)]
    public async Task ADatetimeCutToItsDatePart_IsNotReported(int length, bool reported)
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString(_databaseName));
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            $"DECLARE @d DATETIME = '20200303 10:20:30'; SELECT CONVERT(VARCHAR({length}), @d);", connection);
        var text = (string)(await command.ExecuteScalarAsync())!;
        Assert.Equal(reported, text.Contains("10:20", StringComparison.Ordinal));

        var report = await EngineAuthoritativeScan.ScanAsync(
            $"CREATE PROCEDURE dbo.P AS BEGIN DECLARE @d DATETIME = GETDATE(); SELECT CONVERT(VARCHAR({length}), @d); END");

        var findings = report.FindingsByRuleId.Values.SelectMany(f => f).OfType<WriteLossFinding>()
            .Where(f => f.Kind == WriteLossKind.TextConversionPrecisionLoss);
        Assert.Equal(reported, findings.Any());
    }
}
