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
public sealed class BatchModeRowstoreJoinHeuristicOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(BatchModeRowstoreJoinHeuristicOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync() => await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Fact]
    public async Task HashJoinMode_FollowsTheLargerInputGateAndTheJoinColumnIndexCheck()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.BuildSide (id INT NOT NULL, k INT NOT NULL, v INT NOT NULL);
            GO
            CREATE TABLE dbo.ProbeIx (id INT NOT NULL PRIMARY KEY, k INT NOT NULL);
            GO
            CREATE INDEX ix_k ON dbo.ProbeIx (k);
            GO
            CREATE TABLE dbo.ProbePlain (id INT NOT NULL, k INT NOT NULL);
            GO
            INSERT dbo.BuildSide
            SELECT TOP (700000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), ROW_NUMBER() OVER (ORDER BY (SELECT 1)) % 20000, ROW_NUMBER() OVER (ORDER BY (SELECT 1)) % 100
            FROM sys.all_columns a, sys.all_columns b, sys.all_columns c;
            GO
            INSERT dbo.ProbeIx
            SELECT TOP (1500000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), ROW_NUMBER() OVER (ORDER BY (SELECT 1)) % 100000
            FROM sys.all_columns a, sys.all_columns b, sys.all_columns c;
            GO
            INSERT dbo.ProbePlain SELECT id, k FROM dbo.ProbeIx;
            GO
            CREATE STATISTICS s_id ON dbo.BuildSide (id) WITH FULLSCAN;
            CREATE STATISTICS s_k ON dbo.BuildSide (k) WITH FULLSCAN;
            CREATE STATISTICS s_pk ON dbo.ProbePlain (k) WITH FULLSCAN;
            UPDATE STATISTICS dbo.ProbeIx WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var ce = CardinalityModelOptions.New(170);
        var cost = CostModelContext.From(catalog, statementMaxDop: 1);

        foreach (var (probe, upper, expectBatch) in new[] { ("ProbePlain", 5000, true), ("ProbePlain", 130000, true), ("ProbeIx", 120000, false) })
        {
            var sql = string.Create(CultureInfo.InvariantCulture, $"SELECT b.id, p.id FROM dbo.BuildSide b JOIN dbo.{probe} p ON p.k = b.k WHERE b.id <= {upper} OPTION (MAXDOP 1, HASH JOIN);");
            Assert.Equal(expectBatch, await ServerHashJoinIsBatchAsync(connectionString, sql));
            var node = FindHash(CascadesEngine.Optimize(Parse(sql), catalog, ce, cost).Plan);
            Assert.NotNull(node);
            Assert.Equal(expectBatch, node!.IsBatchMode);
        }
    }

    [Fact]
    public async Task HashJoinMode_RequiresBatchSupportedPredicateColumnTypes()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.IntA (id INT NOT NULL, k INT NOT NULL);
            CREATE TABLE dbo.IntB (id INT NOT NULL, k INT NOT NULL);
            CREATE TABLE dbo.MaxA (id INT NOT NULL, k VARCHAR(MAX) NOT NULL);
            CREATE TABLE dbo.MaxB (id INT NOT NULL, k VARCHAR(MAX) NOT NULL);
            CREATE TABLE dbo.VarA (id INT NOT NULL, k VARCHAR(20) NOT NULL);
            CREATE TABLE dbo.VarB (id INT NOT NULL, k VARCHAR(20) NOT NULL);
            GO
            INSERT dbo.IntA SELECT TOP (200000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), ROW_NUMBER() OVER (ORDER BY (SELECT 1)) % 5000 FROM sys.all_columns a, sys.all_columns b;
            INSERT dbo.IntB SELECT TOP (200000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), ROW_NUMBER() OVER (ORDER BY (SELECT 1)) % 5000 FROM sys.all_columns a, sys.all_columns b;
            INSERT dbo.MaxA SELECT id, CAST(k AS VARCHAR(20)) FROM dbo.IntA;
            INSERT dbo.MaxB SELECT id, CAST(k AS VARCHAR(20)) FROM dbo.IntB;
            INSERT dbo.VarA SELECT id, CAST(k AS VARCHAR(20)) FROM dbo.IntA;
            INSERT dbo.VarB SELECT id, CAST(k AS VARCHAR(20)) FROM dbo.IntB;
            GO
            CREATE STATISTICS s_ia ON dbo.IntA (k) WITH FULLSCAN;
            CREATE STATISTICS s_ib ON dbo.IntB (k) WITH FULLSCAN;
            CREATE STATISTICS s_ma ON dbo.MaxA (k) WITH FULLSCAN;
            CREATE STATISTICS s_mb ON dbo.MaxB (k) WITH FULLSCAN;
            CREATE STATISTICS s_va ON dbo.VarA (k) WITH FULLSCAN;
            CREATE STATISTICS s_vb ON dbo.VarB (k) WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var ce = CardinalityModelOptions.New(170);
        var cost = CostModelContext.From(catalog, statementMaxDop: 1);

        foreach (var (left, right, expectBatch) in new[] { ("IntA", "IntB", true), ("VarA", "VarB", true), ("MaxA", "MaxB", false) })
        {
            var sql = $"SELECT a.id, b.id FROM dbo.{left} a JOIN dbo.{right} b ON a.k = b.k OPTION (MAXDOP 1, HASH JOIN);";
            Assert.Equal(expectBatch, await ServerHashJoinIsBatchAsync(connectionString, sql));
            var node = FindHash(CascadesEngine.Optimize(Parse(sql), catalog, ce, cost).Plan);
            Assert.NotNull(node);
            Assert.Equal(expectBatch, node!.IsBatchMode);
        }
    }

    private static PhysicalPlanNode? FindHash(PhysicalPlanNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node.Kind == PhysicalOperatorKind.HashJoin)
        {
            return node;
        }

        return node.Children.Select(FindHash).FirstOrDefault(n => n is not null);
    }

    private static Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement Parse(string sql)
    {
        var parsed = SqlScriptParser.ParseText("oracle.sql", sql);
        Assert.False(parsed.HasErrors);
        return Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement>(
            ((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
    }

    private static async Task<bool> ServerHashJoinIsBatchAsync(string connectionString, string sql)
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
            var hash = XDocument.Parse(xml).Descendants(ns + "RelOp")
                .First(r => r.Attribute("PhysicalOp")?.Value == "Hash Match");
            return hash.Attribute("EstimatedExecutionMode")!.Value == "Batch";
        }
        finally
        {
            await using var off = connection.CreateCommand();
            off.CommandText = "SET SHOWPLAN_XML OFF;";
            await off.ExecuteNonQueryAsync();
        }
    }
}
