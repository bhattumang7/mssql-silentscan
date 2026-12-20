using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.TvfFenceNestedUnderViewOrTvfRuleId)]
[Collection(ClrServerSettings.Collection)]
public sealed class ClrTableFunctionNestedFenceOracleTests
{
    [Fact]
    public async Task ViewOverClrTableFunctionIsReportedAtCompatibility170_BecauseTheEngineKeepsTheFunctionOperator()
    {
        var clr = new ClrServerSettings("ProbeClrTvf.dll");
        await clr.EnableAsync();
        try
        {
            var script = "CREATE TABLE dbo.Src (Id INT NOT NULL PRIMARY KEY);\nGO\n"
                + clr.CreateAssembly + "\nGO\n"
                + "CREATE FUNCTION dbo.NoAccessRows(@x INT) RETURNS TABLE (n INT) AS EXTERNAL NAME ProbeClrTvf.TvfFns.NoAccessRows;\nGO\n"
                + "CREATE VIEW dbo.V AS SELECT n FROM dbo.NoAccessRows(5000);\nGO\n"
                + "CREATE PROCEDURE dbo.P AS SELECT s.Id FROM dbo.Src AS s JOIN dbo.V AS v ON v.n = s.Id;\nGO\n";

            var report = await EngineAuthoritativeScan.ScanOnAsync(script, SqlServerOptions.LocalDockerLatest, 170);

            Assert.Contains(
                report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<TvfFenceFinding>(),
                finding => finding.Kind == TvfFenceFindingKind.NestedUnderViewOrTvf && finding.ReferencedObjectQualifiedName == "dbo.V");

            var databaseName = await BlankDatabasePool.Shared.RentAsync(SqlServerOptions.LocalDockerLatest, null, 170);
            try
            {
                await new Verify.Deployment.ScriptDeployer(SqlServerOptions.LocalDockerLatest).DeployAsync(script, databaseName);
                var plan = await EstimatedPlanAsync(databaseName, "SELECT s.Id FROM dbo.Src AS s JOIN dbo.V AS v ON v.n = s.Id;");
                Assert.Single(ShowPlan.Ops(plan, "Table-valued function"));
            }
            finally
            {
                await BlankDatabasePool.Shared.ReturnAsync(databaseName);
            }
        }
        finally
        {
            await clr.RestoreAsync();
        }
    }

    private static async Task<XDocument> EstimatedPlanAsync(string database, string statement)
    {
        await using var connection = new SqlConnection(SqlServerOptions.LocalDockerLatest.BuildConnectionString(database));
        await connection.OpenAsync();
        await using var on = new SqlCommand("SET SHOWPLAN_XML ON;", connection);
        await on.ExecuteNonQueryAsync();
        await using var command = new SqlCommand(statement, connection);
        return XDocument.Parse((string)(await command.ExecuteScalarAsync())!);
    }
}
