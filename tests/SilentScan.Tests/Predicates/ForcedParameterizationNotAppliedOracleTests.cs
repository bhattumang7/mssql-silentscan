using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ConcatenatedValueInConstantSqlRuleId)]
public sealed class ForcedParameterizationNotAppliedOracleTests
{
    private const string Setup = """
        ALTER DATABASE CURRENT SET PARAMETERIZATION FORCED;
        GO
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, Name VARCHAR(40) NOT NULL);
        GO
        """;

    [Theory]
    [InlineData("SET ANSI_PADDING OFF;", 1, true)]
    [InlineData("SET ANSI_PADDING ON;", 1, false)]
    [InlineData("SET ANSI_PADDING ON;", 2097, true)]
    [InlineData("SET ANSI_PADDING ON;", 2096, false)]
    public async Task ValueTheForcedDatabaseLeavesInTheText_IsReportedAsConcatenated(string setting, int literals, bool plansPerValue)
    {
        var list = string.Join(",", Enumerable.Range(1, literals));
        var script = Setup + "\nCREATE PROCEDURE dbo.P @s VARCHAR(20) AS\nBEGIN\n" + setting
            + "\nDECLARE @sql NVARCHAR(MAX) = N'SELECT a.Id FROM dbo.T AS a JOIN dbo.T AS b ON b.Id = a.Id WHERE a.Id IN (" + list
            + ") AND a.Name = ''' + @s + N'''';\nEXEC (@sql);\nEND;\nGO\n";

        var report = await EngineAuthoritativeScan.ScanAsync(script);

        Assert.Equal(
            plansPerValue,
            report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<UnparameterizedDynamicSqlFinding>()
                .Any(finding => finding.Kind == UnparameterizedDynamicSqlFindingKind.ConcatenatedValueInConstantSql));

        var server = SqlServerOptions.LocalDockerLatest;
        var database = await BlankDatabasePool.Shared.RentAsync(server, null, 170);
        try
        {
            await new Verify.Deployment.ScriptDeployer(server).DeployAsync(script, database);
            await using var connection = new SqlConnection(server.BuildConnectionString(database));
            await connection.OpenAsync();
            await using var run = new SqlCommand("EXEC dbo.P 'first'; EXEC dbo.P 'second';", connection);
            await run.ExecuteNonQueryAsync();
            await using var count = new SqlCommand(
                "SELECT COUNT(*) FROM sys.dm_exec_cached_plans AS p CROSS APPLY sys.dm_exec_sql_text(p.plan_handle) AS t "
                + "CROSS APPLY sys.dm_exec_plan_attributes(p.plan_handle) AS d "
                + "WHERE d.attribute = 'dbid' AND CAST(d.value AS INT) = DB_ID() AND p.objtype = 'Prepared' AND p.usecounts >= 2 AND t.text LIKE '(@%'",
                connection);
            Assert.Equal(plansPerValue ? 0 : 1, (int)(await count.ExecuteScalarAsync())!);
        }
        finally
        {
            await BlankDatabasePool.Shared.ReturnAsync(database);
        }
    }
}
