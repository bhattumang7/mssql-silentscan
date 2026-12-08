using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class SupplementaryCharacterCodeLengthOracleTests : IAsyncLifetime
{
    private const string Collation = "Latin1_General_100_CI_AS_SC";

    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDocker;

    private string _databaseName = string.Empty;

    public async Task InitializeAsync() => _databaseName = await BlankDatabasePool.Shared.RentAsync(Options, Collation, null);

    public async Task DisposeAsync() => await BlankDatabasePool.Shared.ReturnAsync(_databaseName);

    [Theory]
    [InlineData(128512, true)]
    [InlineData(65, false)]
    public async Task ASupplementaryCodeNeedsTwoCharacters_ReportedOnlyWhereOneIsNotEnough(int code, bool reported)
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString(_databaseName));
        await connection.OpenAsync();
        await using var command = new SqlCommand($"DECLARE @v NVARCHAR(1); SET @v = NCHAR({code}); SELECT DATALENGTH(@v);", connection);
        Assert.Equal(reported ? 0 : 2, Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));

        var report = await EngineAuthoritativeScan.ScanAsync(
            $"CREATE PROCEDURE dbo.P AS BEGIN DECLARE @v NVARCHAR(1); SET @v = NCHAR({code}); SELECT @v; END", Collation);

        var findings = report.FindingsByRuleId.Values.SelectMany(f => f).OfType<WriteLossFinding>();
        Assert.Equal(reported, findings.Any());
    }
}
