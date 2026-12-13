using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossLengthTruncationRuleId)]
public sealed class Utf8LeftByteCutOracleTests : OracleTestFixture
{
    private const string Table = "CREATE TABLE dbo.T (V VARCHAR(40) COLLATE Latin1_General_100_CI_AS_SC_UTF8 NOT NULL, A VARCHAR(40) COLLATE Latin1_General_100_CI_AS NOT NULL);";

    protected override string Ddl => "CREATE TABLE dbo.Anchor (Id INT);";

    protected override async Task SeedAsync()
    {
        SqlConnection.ClearAllPools();
        await using var connection = new SqlConnection(Options.BuildConnectionString());
        await connection.OpenAsync();
        await ExecuteAsync(connection, $"ALTER DATABASE [{DatabaseName}] COLLATE Latin1_General_100_CI_AS_SC_UTF8;");
    }

    [Theory]
    [InlineData("LEFT(V, 10)", 10, true)]
    [InlineData("SUBSTRING(V, 1, 10)", 10, true)]
    [InlineData("RIGHT(V, 10)", 10, true)]
    [InlineData("LEFT(V, 10)", 40, false)]
    [InlineData("LEFT(A, 10)", 10, true)]
    [InlineData("LEFT(A, 10)", 40, false)]
    public async Task CharacterCountSlice_IsReportedWhenItsBytesCanExceedAUtf8Variable(string expression, int variableBytes, bool cut)
    {
        await ExecuteAsync(Table + " INSERT dbo.T VALUES (REPLICATE(NCHAR(233), 20), REPLICATE(NCHAR(233), 20));");
        var lost = await ScalarAsync<int>(
            $"DECLARE @v VARCHAR({variableBytes}); SELECT @v = {expression} FROM dbo.T; SELECT CASE WHEN LEN(@v) < 10 THEN 1 ELSE 0 END;");

        var report = await EngineAuthoritativeScan.ScanAsync(
            Table + $"\nGO\nCREATE PROCEDURE dbo.P AS BEGIN DECLARE @v VARCHAR({variableBytes}); SELECT @v = {expression} FROM dbo.T; SELECT @v; END\nGO\n", "Latin1_General_100_CI_AS_SC_UTF8");

        Assert.Equal(cut ? 1 : 0, lost);
        Assert.Equal(cut, report.FindingsByRuleId.Values.SelectMany(group => group)
            .OfType<WriteLossFinding>()
            .Any(finding => finding.Kind == WriteLossKind.LengthTruncation));
    }
}
