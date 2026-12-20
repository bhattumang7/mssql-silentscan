using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedParameterizationJsonValuePathLiteralRuleId)]
public sealed class ForcedParameterizationJsonValuePathOlderEngineOracleTests : OracleTestFixture
{
    protected override string Ddl => "CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, Name VARCHAR(40) NOT NULL);";

    [Fact]
    public async Task EnginesThatParameterizeTheJsonPathAreNotReported()
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET PARAMETERIZATION FORCED;");
        try
        {
            await ExecuteAsync("EXEC (N'SELECT Id FROM dbo.T WHERE JSON_VALUE(Name, ''$.pathprobe'') = ''x''');");
            var parameterized = await ScalarAsync<int>(
                "SELECT COUNT(*) FROM sys.dm_exec_cached_plans AS p CROSS APPLY sys.dm_exec_sql_text(p.plan_handle) AS t WHERE p.objtype = 'Prepared' AND t.text LIKE '(@0 %JSON[_]VALUE%Name , @%' AND t.text NOT LIKE '%pathprobe%';");
            Assert.True(parameterized > 0);
        }
        finally
        {
            await ExecuteAsync("ALTER DATABASE CURRENT SET PARAMETERIZATION SIMPLE;");
        }

        var report = await EngineAuthoritativeScan.ScanOnAsync(
            "ALTER DATABASE CURRENT SET PARAMETERIZATION FORCED;\nGO\n" + Ddl
            + "\nGO\nCREATE PROCEDURE dbo.Run @v INT AS BEGIN DECLARE @sql NVARCHAR(MAX) = N'SELECT Id FROM dbo.T WHERE JSON_VALUE(Name, ''$.p' + CAST(@v AS NVARCHAR(10)) + N''') = ''x'''; EXEC (@sql); END\nGO\n",
            Options, null);

        Assert.DoesNotContain(
            report.FindingsByRuleId.Values.SelectMany(group => group),
            finding => finding is ForcedParameterizationFinding { Kind: ForcedParameterizationFindingKind.JsonValuePathLiteral });
    }
}
