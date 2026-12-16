using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Parsing;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class AdaptiveJoinThresholdOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(AdaptiveJoinThresholdOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync() => await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Fact]
    public async Task RowstoreBuild_ServerPublishesAThresholdAboveTheBatchGate_AndTheModelDeclinesUntilItsCostLinesMatch()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.BuildSide (id INT NOT NULL, k INT NOT NULL, v INT NOT NULL);
            GO
            CREATE TABLE dbo.ProbeSide (id INT NOT NULL PRIMARY KEY, k INT NOT NULL);
            GO
            CREATE INDEX ix_k ON dbo.ProbeSide (k);
            GO
            INSERT dbo.BuildSide
            SELECT TOP (700000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), ROW_NUMBER() OVER (ORDER BY (SELECT 1)) % 20000, ROW_NUMBER() OVER (ORDER BY (SELECT 1)) % 100
            FROM sys.all_columns a, sys.all_columns b, sys.all_columns c;
            GO
            INSERT dbo.ProbeSide
            SELECT TOP (1500000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), ROW_NUMBER() OVER (ORDER BY (SELECT 1)) % 100000
            FROM sys.all_columns a, sys.all_columns b, sys.all_columns c;
            GO
            CREATE STATISTICS s_id ON dbo.BuildSide (id) WITH FULLSCAN;
            CREATE STATISTICS s_k ON dbo.BuildSide (k) WITH FULLSCAN;
            UPDATE STATISTICS dbo.ProbeSide WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var ce = CardinalityModelOptions.New(170);
        var cost = CostModelContext.From(catalog, statementMaxDop: 1);

        foreach (var upper in new[] { 200000, 500000, 700000 })
        {
            var sql = string.Create(CultureInfo.InvariantCulture, $"SELECT b.id, p.id FROM dbo.BuildSide b JOIN dbo.ProbeSide p ON p.k = b.k WHERE b.id <= {upper} OPTION (MAXDOP 1);");
            var server = await ServerAdaptiveAsync(connectionString, sql);
            Assert.NotNull(server);
            Assert.InRange(server!.Value, 10000.0, 20000.0);
            Assert.Null(Find(CascadesEngine.Optimize(Parse(sql), catalog, ce, cost).Plan));
        }

        foreach (var upper in new[] { 5000, 60000, 120000 })
        {
            var sql = string.Create(CultureInfo.InvariantCulture, $"SELECT b.id, p.id FROM dbo.BuildSide b JOIN dbo.ProbeSide p ON p.k = b.k WHERE b.id <= {upper} OPTION (MAXDOP 1);");
            Assert.Null(await ServerAdaptiveAsync(connectionString, sql));
            Assert.Null(Find(CascadesEngine.Optimize(Parse(sql), catalog, ce, cost).Plan));
        }
    }

    [Fact]
    public async Task ColumnstoreBuild_ServerPublishesAThreshold_AndTheModelDeclines()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.BuildSide (id INT NOT NULL, k INT NOT NULL);
            GO
            CREATE CLUSTERED COLUMNSTORE INDEX cci ON dbo.BuildSide;
            GO
            CREATE TABLE dbo.ProbeSide (id INT NOT NULL PRIMARY KEY, k INT NOT NULL);
            GO
            CREATE INDEX ix_k ON dbo.ProbeSide (k) INCLUDE (id);
            GO
            INSERT dbo.BuildSide
            SELECT TOP (200000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), ROW_NUMBER() OVER (ORDER BY (SELECT 1)) % 20000
            FROM sys.all_columns a, sys.all_columns b, sys.all_columns c;
            GO
            INSERT dbo.ProbeSide
            SELECT TOP (200000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), ROW_NUMBER() OVER (ORDER BY (SELECT 1)) % 20000
            FROM sys.all_columns a, sys.all_columns b, sys.all_columns c;
            GO
            UPDATE STATISTICS dbo.BuildSide WITH FULLSCAN;
            UPDATE STATISTICS dbo.ProbeSide WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var ce = CardinalityModelOptions.New(170);
        var cost = CostModelContext.From(catalog, statementMaxDop: 1);

        var sql = "SELECT b.id, p.id FROM dbo.BuildSide b JOIN dbo.ProbeSide p ON p.k = b.k WHERE b.id <= 20000 OPTION (MAXDOP 1);";
        Assert.NotNull(await ServerAdaptiveAsync(connectionString, sql));
        Assert.Null(Find(CascadesEngine.Optimize(Parse(sql), catalog, ce, cost).Plan));
    }

    private static PhysicalPlanNode? Find(PhysicalPlanNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node.Description.StartsWith("Adaptive Join", StringComparison.Ordinal))
        {
            return node;
        }

        return node.Children.Select(Find).FirstOrDefault(n => n is not null);
    }

    private static Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement Parse(string sql)
    {
        var parsed = SqlScriptParser.ParseText("oracle.sql", sql);
        Assert.False(parsed.HasErrors);
        return Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement>(
            ((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
    }

    private static async Task<double?> ServerAdaptiveAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var on = connection.CreateCommand())
        {
            on.CommandText = "SET SHOWPLAN_XML ON;";
            await on.ExecuteNonQueryAsync();
        }

        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            var xml = (string)(await cmd.ExecuteScalarAsync())!;
            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            var adaptive = XDocument.Parse(xml).Descendants(ns + "RelOp")
                .FirstOrDefault(r => r.Attribute("PhysicalOp")?.Value == "Adaptive Join");
            return adaptive is null
                ? null
                : double.Parse(adaptive.Attribute("AdaptiveThresholdRows")!.Value, CultureInfo.InvariantCulture);
        }
        finally
        {
            await using var off = connection.CreateCommand();
            off.CommandText = "SET SHOWPLAN_XML OFF;";
            await off.ExecuteNonQueryAsync();
        }
    }
}
