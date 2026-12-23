using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Parsing;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

public sealed class FullJoinPlanDatabase : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public string Name { get; } = $"{nameof(FullJoinPlanOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(Name);
        await new ScriptDeployer(Options).DeployAsync(FullJoinPlanOracleTests.Script, Name);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(Name);
}

[Trait("Category", "Oracle")]
public sealed class FullJoinPlanOracleTests(FullJoinPlanDatabase database) : IClassFixture<FullJoinPlanDatabase>
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    internal const string Script = """
        ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;
        GO
        CREATE TABLE dbo.L (v INT NOT NULL);
        CREATE TABLE dbo.R (v INT NOT NULL);
        CREATE TABLE dbo.Small (v INT NOT NULL);
        GO
        WITH N AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.L SELECT n FROM N;
        WITH N AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.R SELECT n FROM N;
        INSERT dbo.Small VALUES (1), (2), (3);
        CREATE STATISTICS S_L ON dbo.L (v) WITH FULLSCAN;
        CREATE STATISTICS S_R ON dbo.R (v) WITH FULLSCAN;
        CREATE STATISTICS S_Small ON dbo.Small (v) WITH FULLSCAN;
        GO
        CREATE TABLE dbo.BinA (b VARBINARY(8) NOT NULL, g UNIQUEIDENTIFIER NOT NULL, u NVARCHAR(12) COLLATE Latin1_General_BIN2 NOT NULL);
        CREATE TABLE dbo.BinB (b VARBINARY(8) NOT NULL, g UNIQUEIDENTIFIER NOT NULL, u NVARCHAR(12) COLLATE Latin1_General_BIN2 NOT NULL);
        GO
        WITH N AS (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.BinA SELECT CAST((n * 37) % 3000 AS VARBINARY(8)), CAST(HASHBYTES('MD5', CAST((n * 37) % 3000 AS VARCHAR(12))) AS UNIQUEIDENTIFIER), CONCAT(N'k', (n * 37) % 3000) FROM N;
        WITH N AS (SELECT TOP (6000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.BinB SELECT CAST((n * 53) % 2000 + 500 AS VARBINARY(8)), CAST(HASHBYTES('MD5', CAST((n * 53) % 2000 + 500 AS VARCHAR(12))) AS UNIQUEIDENTIFIER), CONCAT(N'k', (n * 53) % 2000 + 500) FROM N;
        CREATE STATISTICS S_BinA_b ON dbo.BinA (b) WITH FULLSCAN;
        CREATE STATISTICS S_BinB_b ON dbo.BinB (b) WITH FULLSCAN;
        CREATE STATISTICS S_BinA_g ON dbo.BinA (g) WITH FULLSCAN;
        CREATE STATISTICS S_BinB_g ON dbo.BinB (g) WITH FULLSCAN;
        CREATE STATISTICS S_BinA_u ON dbo.BinA (u) WITH FULLSCAN;
        CREATE STATISTICS S_BinB_u ON dbo.BinB (u) WITH FULLSCAN;
        """;

    [Theory]
    [InlineData("SELECT l.v FROM dbo.L AS l FULL JOIN dbo.R AS r ON l.v < r.v")]
    [InlineData("SELECT l.v FROM dbo.L AS l FULL JOIN dbo.R AS r ON l.v > r.v")]
    [InlineData("SELECT l.v FROM dbo.L AS l FULL JOIN dbo.Small AS r ON l.v < r.v")]
    [InlineData("SELECT l.v FROM dbo.Small AS l FULL JOIN dbo.R AS r ON l.v <> r.v")]
    [InlineData("SELECT l.v FROM dbo.L AS l FULL JOIN dbo.R AS r ON 1 = 1")]
    public async Task FullJoinWithoutEquality_MatchesServerMergeJoin(string sql)
    {
        var (server, ours) = await PlansAsync(sql);

        Assert.Contains("Merge Join", server.Operators);
        Assert.Contains(Nodes(ours), node => node.Kind == PhysicalOperatorKind.MergeJoin);
        Assert.InRange(ours.EstimatedRows, (server.Rows * 0.99) - 0.01, (server.Rows * 1.01) + 0.01);
        Assert.InRange(ours.Cost.SubtreeCost, server.Cost * 0.99, server.Cost * 1.01);
    }

    [Theory]
    [InlineData("SELECT l.v FROM dbo.L AS l FULL JOIN dbo.R AS r ON l.v < r.v OPTION (LOOP JOIN)")]
    [InlineData("SELECT l.v, r.v FROM dbo.L AS l FULL JOIN dbo.R AS r ON 1 = 0")]
    public async Task FullJoinConcatenation_MatchesServerShape(string sql)
    {
        var (server, ours) = await PlansAsync(sql);

        Assert.Contains("Concatenation", server.Operators);
        Assert.Contains(Nodes(ours), node => node.Kind == PhysicalOperatorKind.Concatenation);
        Assert.InRange(ours.EstimatedRows, (server.Rows * 0.99) - 0.01, (server.Rows * 1.01) + 0.01);
    }

    [Theory]
    [InlineData("SELECT a.b FROM dbo.BinA AS a INNER JOIN dbo.BinB AS b ON a.b = b.b")]
    [InlineData("SELECT a.g FROM dbo.BinA AS a INNER JOIN dbo.BinB AS b ON a.g = b.g")]
    [InlineData("SELECT a.u FROM dbo.BinA AS a INNER JOIN dbo.BinB AS b ON a.u = b.u")]
    public async Task LegacyJoinOnBinaryKeys_MatchesServerEstimate(string sql)
    {
        var connStr = Options.BuildConnectionString(database.Name);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await ShowPlanAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'))");

        var ours = JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.Legacy(170));

        Assert.InRange(ours, (server.Rows * 0.99) - 0.01, (server.Rows * 1.01) + 0.01);
    }

    [Fact]
    public async Task FullJoinWithoutEqualityUnderHashHint_IsRejectedByBoth()
    {
        const string Sql = "SELECT l.v FROM dbo.L AS l FULL JOIN dbo.R AS r ON l.v < r.v OPTION (HASH JOIN)";
        var connStr = Options.BuildConnectionString(database.Name);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();

        var error = await Assert.ThrowsAsync<SqlException>(() => ShowPlanAsync(connStr, Sql));

        Assert.Equal(8622, error.Number);
        Assert.Null(Ours(Sql, catalog).Plan);
    }

    private async Task<((double Rows, double Cost, IReadOnlyList<string> Operators) Server, PhysicalPlanNode Ours)> PlansAsync(string sql)
    {
        var connStr = Options.BuildConnectionString(database.Name);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await ShowPlanAsync(connStr, sql);
        var result = Ours(sql, catalog);
        return (server, result.Plan ?? throw new InvalidOperationException(result.UnmodeledReason));
    }

    private static OptimizationResult Ours(string sql, DatabaseCatalog catalog)
    {
        var script = (TSqlScript)SqlScriptParser.ParseText("f.sql", sql).Fragment!;
        var statement = Assert.IsType<SelectStatement>(script.Batches[0].Statements[^1]);
        return CascadesEngine.Optimize(statement, catalog, CardinalityModelOptions.New(170), CostModelContext.From(catalog, statementMaxDop: 1), EngineRuleRegistry.CreateDefault());
    }

    private static IEnumerable<PhysicalPlanNode> Nodes(PhysicalPlanNode node) => node.Children.SelectMany(Nodes).Prepend(node);

    private static async Task<(double Rows, double Cost, IReadOnlyList<string> Operators)> ShowPlanAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var onCmd = connection.CreateCommand())
        {
            onCmd.CommandText = "SET SHOWPLAN_XML ON;";
            await onCmd.ExecuteNonQueryAsync();
        }

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        var xml = XDocument.Parse((string)(await cmd.ExecuteScalarAsync())!);
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var statement = xml.Descendants(ns + "StmtSimple").Last(e => e.Attribute("StatementEstRows") is not null);
        return (
            double.Parse(statement.Attribute("StatementEstRows")!.Value, CultureInfo.InvariantCulture),
            double.Parse(statement.Attribute("StatementSubTreeCost")!.Value, CultureInfo.InvariantCulture),
            xml.Descendants(ns + "RelOp").Select(e => e.Attribute("PhysicalOp")!.Value).ToList());
    }
}
