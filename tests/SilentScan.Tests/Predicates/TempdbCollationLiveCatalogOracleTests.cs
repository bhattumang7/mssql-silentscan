using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class TempdbCollationLiveCatalogOracleTests
{
    private const string DatabaseCollation = "Latin1_General_100_CI_AS";

    [Fact]
    public async Task TempTableColumn_TakesTheTempdbCollation_NotTheDatabaseCollation()
    {
        await using var connection = new SqlConnection(SqlServerOptions.LocalDocker.BuildConnectionString("tempdb"));
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            "CREATE TABLE #t (Code VARCHAR(20) NOT NULL); SELECT collation_name FROM tempdb.sys.columns WHERE object_id = OBJECT_ID('tempdb..#t');", connection);
        var engineCollation = (string)(await command.ExecuteScalarAsync())!;
        Assert.NotEqual(DatabaseCollation, engineCollation);

        var temporary = await VerdictsAsync(
            "CREATE PROCEDURE dbo.P @n NVARCHAR(20) AS BEGIN CREATE TABLE #t (Code VARCHAR(20) NOT NULL); CREATE INDEX IX ON #t (Code); SELECT Code FROM #t WHERE Code = @n; END\nGO\n");
        var permanent = await VerdictsAsync(
            $"CREATE TABLE dbo.T (Code VARCHAR(20) COLLATE {engineCollation} NOT NULL);\nCREATE INDEX IX ON dbo.T (Code);\nGO\nCREATE PROCEDURE dbo.P @n NVARCHAR(20) AS BEGIN SELECT Code FROM dbo.T WHERE Code = @n; END\nGO\n");

        Assert.NotEmpty(permanent);
        Assert.Equal(permanent, temporary);
    }

    private static async Task<List<string>> VerdictsAsync(string sql)
    {
        var report = await EngineAuthoritativeScan.ScanAsync(sql, DatabaseCollation);
        return [.. report.FindingsByRuleId.Values.SelectMany(group => group).OfType<TypedPredicateFinding>()
            .Select(finding => finding.Verdict.ToString())
            .Order(StringComparer.Ordinal)];
    }
}
