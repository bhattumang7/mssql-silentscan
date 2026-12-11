using Microsoft.Data.SqlClient;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ConcatenatedValueInConstantSqlRuleId)]
public sealed class DynamicSqlAutoParameterizationOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.AutoParamTarget (Id INT NOT NULL PRIMARY KEY, Code VARCHAR(20) NOT NULL, Name VARCHAR(50) NULL);
        GO
        """;

    [Theory]
    [InlineData("SELECT * FROM dbo.AutoParamTarget WHERE Code = 'A' OR Name = 'B'", false)]
    [InlineData("SELECT * FROM dbo.AutoParamTarget WHERE Code IN ('A', 'B')", false)]
    [InlineData("SELECT * FROM dbo.AutoParamTarget WHERE Code LIKE 'A%'", false)]
    [InlineData("SELECT * FROM dbo.AutoParamTarget WHERE Code <> 'A'", false)]
    [InlineData("SELECT * FROM dbo.AutoParamTarget WHERE Code = 'A' ORDER BY Id", true)]
    [InlineData("SELECT * FROM dbo.AutoParamTarget WHERE Name IS NULL AND Code = 'A'", true)]
    public async Task SimpleParameterization_MatchesSqlServerPlanCache(string query, bool expectedPrepared)
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString(DatabaseName));
        await connection.OpenAsync();

        await using (var clear = new SqlCommand("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;", connection))
        {
            await clear.ExecuteNonQueryAsync();
        }

        await using (var run = new SqlCommand(query, connection))
        {
            await run.ExecuteNonQueryAsync();
        }

        await using var check = new SqlCommand(
            """
            SELECT COUNT(*)
            FROM sys.dm_exec_cached_plans cp
            CROSS APPLY sys.dm_exec_sql_text(cp.plan_handle) st
            WHERE cp.objtype = N'Prepared'
              AND st.text LIKE N'%AutoParamTarget%'
              AND st.text NOT LIKE N'%dm_exec_cached_plans%';
            """,
            connection);
        var preparedCount = Convert.ToInt32(await check.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expectedPrepared, preparedCount > 0);
    }
}
