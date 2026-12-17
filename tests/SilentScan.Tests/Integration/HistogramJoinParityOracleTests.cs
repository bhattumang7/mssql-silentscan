using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class HistogramJoinParityOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(HistogramJoinParityOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync() => await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    private static string SkewedPair(string suffix, int heavyKey) => $"""
        CREATE TABLE dbo.Hj{suffix}A (K INT NOT NULL);
        CREATE TABLE dbo.Hj{suffix}B (K INT NOT NULL);
        GO
        WITH N AS (SELECT TOP (1500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.Hj{suffix}A SELECT CASE WHEN n <= 600 THEN {heavyKey} ELSE (n % 200) + 1 END FROM N;
        WITH N AS (SELECT TOP (1500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.Hj{suffix}B SELECT CASE WHEN n <= 600 THEN {heavyKey} ELSE (n % 200) + 1 END FROM N;
        GO
        CREATE STATISTICS ST_Hj{suffix}A ON dbo.Hj{suffix}A (K) WITH FULLSCAN;
        CREATE STATISTICS ST_Hj{suffix}B ON dbo.Hj{suffix}B (K) WITH FULLSCAN;
        GO
        """;

    [Theory]
    [InlineData("Mid", 100)]
    [InlineData("Max", 1000)]
    [InlineData("Min", 0)]
    public async Task HeavyHitterOnBothSides_DoesNotSwitchDefaultHistogramJoinToFineAlignment(string suffix, int heavyKey)
    {
        await new ScriptDeployer(Options).DeployAsync(SkewedPair(suffix, heavyKey), _databaseName);
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var opts = CardinalityModelOptions.New(170);

        var sql = $"SELECT l.K FROM dbo.Hj{suffix}A l INNER JOIN dbo.Hj{suffix}B r ON l.K = r.K";
        var serverDefault = await ServerRowsAsync(connStr, sql + " OPTION (RECOMPILE);");
        var serverFine = await ServerRowsAsync(connStr, sql + " OPTION (RECOMPILE, QUERYTRACEON 9474);");

        var ours = OurJoinRows(sql, catalog, opts);
        Assert.InRange(ours, serverDefault * 0.90, serverDefault * 1.10);

        var optsFine = opts with { UseFineHistogramJoinAlignment = true };
        var oursFine = OurJoinRows(sql, catalog, optsFine);
        Assert.InRange(oursFine, serverFine * 0.90, serverFine * 1.10);

        if (heavyKey != 0)
        {
            Assert.True(serverFine > serverDefault * 10.0, $"fine {serverFine} default {serverDefault}");
        }
    }

    private static double OurJoinRows(string sql, DatabaseCatalog catalog, CardinalityModelOptions opts)
    {
        var stmt = Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement>(((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)SqlScriptParser.ParseText("j.sql", sql).Fragment!).Batches[0].Statements[0]);
        var bound = SqlAlgebrizer.Bind(stmt, catalog);
        var join = FindJoin(bound.Root) ?? throw new InvalidOperationException("no join");
        var l = Assert.IsType<RelGet>(join.Left);
        var r = Assert.IsType<RelGet>(join.Right);
        var (rows, _) = JoinCeCalculator.EstimateJoin(
            EngineStatsState.FromTable(l.Table, l.ColumnBindings, bound.ColRefs, catalog, opts),
            EngineStatsState.FromTable(r.Table, r.ColumnBindings, bound.ColRefs, catalog, opts),
            join,
            bound.ColRefs,
            opts);
        return rows;
    }

    private static RelJoin? FindJoin(RelOp op) => op switch
    {
        RelJoin j => j,
        RelProject p => FindJoin(p.Child),
        RelSelect s => FindJoin(s.Child),
        _ => null,
    };

    private static async Task<double> ServerRowsAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var onCmd = connection.CreateCommand())
        {
            onCmd.CommandText = "SET SHOWPLAN_XML ON;";
            await onCmd.ExecuteNonQueryAsync();
        }

        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            var xmlText = (string)(await cmd.ExecuteScalarAsync())!;
            var doc = XDocument.Parse(xmlText);
            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            var stmt = doc.Descendants(ns + "StmtSimple").Last(e => e.Attribute("StatementEstRows") is not null);
            return double.Parse(stmt.Attribute("StatementEstRows")!.Value, CultureInfo.InvariantCulture);
        }
        finally
        {
            await using var offCmd = connection.CreateCommand();
            offCmd.CommandText = "SET SHOWPLAN_XML OFF;";
            await offCmd.ExecuteNonQueryAsync();
        }
    }
}
