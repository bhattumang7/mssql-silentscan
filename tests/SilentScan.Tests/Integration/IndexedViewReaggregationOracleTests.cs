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
public sealed class IndexedViewReaggregationOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(IndexedViewReaggregationOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync() => await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Theory]
    [InlineData("SELECT a, SUM(x) AS s FROM dbo.T GROUP BY a OPTION (MAXDOP 1);")]
    [InlineData("SELECT a, b, SUM(x) AS s FROM dbo.T GROUP BY a, b OPTION (MAXDOP 1);")]
    public async Task GroupedIndexedViewOverTheSameTable_IsReadByTheServer_AndTheModelDeclinesInsteadOfPlanningTheBaseTable(string sql)
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.T (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b INT NOT NULL, x INT NOT NULL);
            GO
            INSERT dbo.T
            SELECT TOP (200000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), ROW_NUMBER() OVER (ORDER BY (SELECT 1)) % 50, ROW_NUMBER() OVER (ORDER BY (SELECT 1)) % 7, 1
            FROM sys.all_columns a, sys.all_columns b, sys.all_columns c;
            GO
            CREATE VIEW dbo.V WITH SCHEMABINDING AS
            SELECT a, b, SUM(x) AS sx, COUNT_BIG(*) AS c FROM dbo.T GROUP BY a, b;
            GO
            CREATE UNIQUE CLUSTERED INDEX ixv ON dbo.V (a, b);
            GO
            UPDATE STATISTICS dbo.T WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        Assert.Contains("[ixv]", await ShowplanAsync(connectionString, sql), StringComparison.Ordinal);

        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var result = CascadesEngine.Optimize(
            Parse(sql), catalog, CardinalityModelOptions.New(170), CostModelContext.From(catalog, statementMaxDop: 1));
        Assert.Null(result.Plan);
        Assert.True(result.IsUnmodeled);
    }

    private static Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement Parse(string sql)
    {
        var parsed = SqlScriptParser.ParseText("oracle.sql", sql);
        Assert.False(parsed.HasErrors);
        return Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement>(
            ((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
    }

    private static async Task<string> ShowplanAsync(string connectionString, string sql)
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
            return (string)(await cmd.ExecuteScalarAsync())!;
        }
        finally
        {
            await using var off = connection.CreateCommand();
            off.CommandText = "SET SHOWPLAN_XML OFF;";
            await off.ExecuteNonQueryAsync();
        }
    }
}
