using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Costing;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using System.Xml.Linq;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.UntrustedForeignKeyRuleId)]
public abstract class JoinEliminationTempdbEngineAgreementTests
{
    protected abstract SqlServerOptions Options { get; }

    [Theory]
    [InlineData("SELECT c.Id FROM dbo.JoinElimTempdbChild AS c JOIN dbo.JoinElimTempdbParent AS p ON c.A = p.A OPTION (MAXDOP 1);", true)]
    [InlineData("SELECT c.Id FROM dbo.JoinElimTempdbChild AS c WHERE EXISTS (SELECT 1 FROM dbo.JoinElimTempdbParent AS p WHERE c.A = p.A) OPTION (MAXDOP 1);", false)]
    public async Task ModelKeepsTheParentOfAForeignKeyInTempdbExactlyWhereTheEngineKeepsIt(string statement, bool joinKept)
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString("tempdb"));
        await connection.OpenAsync();
        await Exec(connection, "DROP TABLE IF EXISTS dbo.JoinElimTempdbChild; DROP TABLE IF EXISTS dbo.JoinElimTempdbParent;");
        await Exec(connection, "CREATE TABLE dbo.JoinElimTempdbParent (A INT NOT NULL PRIMARY KEY, V INT NOT NULL); CREATE TABLE dbo.JoinElimTempdbChild (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL CONSTRAINT FK_JoinElimTempdb FOREIGN KEY REFERENCES dbo.JoinElimTempdbParent (A));");
        try
        {
            await Exec(connection, "SET SHOWPLAN_XML ON;");
            var plan = XDocument.Parse(await ScalarPlan(connection, statement));
            await Exec(connection, "SET SHOWPLAN_XML OFF;");
            var engineReadsParent = plan.Descendants().Any(e => e.Name.LocalName == "Object" && (string?)e.Attribute("Table") == "[JoinElimTempdbParent]");

            var liveCatalog = await new LiveCatalogReader(Options.BuildConnectionString("tempdb")).ReadAsync();

            Assert.Equal(joinKept, engineReadsParent);
            Assert.Equal(joinKept, ModelKeepsJoin(liveCatalog, statement));
        }
        finally
        {
            await Exec(connection, "SET SHOWPLAN_XML OFF; DROP TABLE IF EXISTS dbo.JoinElimTempdbChild; DROP TABLE IF EXISTS dbo.JoinElimTempdbParent;");
        }
    }

    [Fact]
    public async Task ModelKeepsTheParentOfAForeignKeyBetweenTemporaryTablesExactlyWhereTheEngineKeepsIt()
    {
        const string ddl = "CREATE TABLE #JoinElimTempP (A INT NOT NULL PRIMARY KEY, V INT NOT NULL); CREATE TABLE #JoinElimTempC (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL CONSTRAINT FK_JoinElimTempC FOREIGN KEY REFERENCES #JoinElimTempP (A));";
        const string query = "SELECT c.Id FROM #JoinElimTempC AS c JOIN #JoinElimTempP AS p ON c.A = p.A OPTION (MAXDOP 1);";
        await using var connection = new SqlConnection(Options.BuildConnectionString("tempdb"));
        await connection.OpenAsync();
        await Exec(connection, ddl);
        await Exec(connection, "SET SHOWPLAN_XML ON;");
        var plan = XDocument.Parse(await ScalarPlan(connection, query));
        await Exec(connection, "SET SHOWPLAN_XML OFF;");
        var engineReadsParent = plan.Descendants().Any(e => e.Name.LocalName == "Object" && (string?)e.Attribute("Table") == "[#JoinElimTempP]");

        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", ddl + query)]);
        var parsed = SqlScriptParser.ParseText("q.sql", ddl + query);
        var statements = ((TSqlScript)parsed.Fragment!).Batches[0].Statements;
        var select = Assert.IsType<SelectStatement>(statements[^1]);
        var result = CascadesEngine.Optimize(
            select, catalog, CardinalityModelOptions.New(catalog.CompatibilityLevel ?? 170), CostModelContext.From(catalog, statementMaxDop: 1));
        Assert.NotNull(result.Plan);

        Assert.True(engineReadsParent);
        Assert.True(CountLeaves(result.Plan) > 1);
    }

    private static bool ModelKeepsJoin(DatabaseCatalog catalog, string sql)
    {
        var parsed = SqlScriptParser.ParseText("oracle.sql", sql);
        Assert.False(parsed.HasErrors);
        var statement = Assert.IsType<SelectStatement>(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
        var result = CascadesEngine.Optimize(
            statement, catalog, CardinalityModelOptions.New(catalog.CompatibilityLevel ?? 170), CostModelContext.From(catalog, statementMaxDop: 1));
        Assert.NotNull(result.Plan);
        return CountLeaves(result.Plan) > 1;
    }

    private static int CountLeaves(PhysicalPlanNode node) =>
        node.Children.Count == 0 ? 1 : node.Children.Sum(CountLeaves);

    private static async Task Exec(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string> ScalarPlan(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        return (string)(await command.ExecuteScalarAsync())!;
    }
}

public sealed class JoinEliminationTempdbOnDockerTests : JoinEliminationTempdbEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDocker;
}

public sealed class JoinEliminationTempdbOnLatestTests : JoinEliminationTempdbEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
