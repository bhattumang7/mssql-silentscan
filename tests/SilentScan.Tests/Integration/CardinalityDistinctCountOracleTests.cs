using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class CardinalityDistinctCountOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(CardinalityDistinctCountOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync() => await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Fact]
    public async Task GroupByOverAColumnSetWithOnlyAPartialMultiColumnDensity_MatchesSqlServer2025Showplan()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.Pc (a INT NOT NULL, b INT NOT NULL, c INT NOT NULL);
            GO
            WITH N AS (
                SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects x CROSS JOIN sys.all_objects y
            )
            INSERT INTO dbo.Pc (a, b, c) SELECT n % 100, n % 100, n % 1000 FROM N;
            GO
            CREATE STATISTICS s_a ON dbo.Pc (a) WITH FULLSCAN;
            CREATE STATISTICS s_b ON dbo.Pc (b) WITH FULLSCAN;
            CREATE STATISTICS s_c ON dbo.Pc (c) WITH FULLSCAN;
            CREATE STATISTICS s_ab ON dbo.Pc (a, b) WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var table = catalog.Find("dbo.Pc")!;
        var options = CardinalityModelOptions.New(160);
        var rows = table.RowCount!.Value;

        await CardinalityEstimatorParityOracleTests.AssertParityAsync(
            connectionString,
            "SELECT a, b, c FROM dbo.Pc GROUP BY a, b, c OPTION (USE HINT('FORCE_DEFAULT_CARDINALITY_ESTIMATION'));",
            GroupByAndTopCardinalityEstimator.EstimateGroupBy(table, ["a", "b", "c"], rows, rows, options),
            0.05);
    }

    [Fact]
    public async Task GroupByAfterAFilterOnAnotherColumnOverASkewedHistogram_MatchesSqlServer2025Showplan()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.Sk (k INT NOT NULL, f INT NOT NULL);
            GO
            WITH N AS (
                SELECT TOP (40000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects x CROSS JOIN sys.all_objects y
            )
            INSERT INTO dbo.Sk (k, f) SELECT CASE WHEN n % 10 < 9 THEN 1 ELSE n END, n % 100 FROM N;
            GO
            CREATE STATISTICS s_k ON dbo.Sk (k) WITH FULLSCAN;
            CREATE STATISTICS s_f ON dbo.Sk (f) WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var table = catalog.Find("dbo.Sk")!;
        var options = CardinalityModelOptions.New(160);
        var rows = table.RowCount!.Value;
        var predicate = new ColumnComparisonPredicate("f", ComparisonOperator.LessThanOrEqual, 9);
        var filteredRows = FilterCardinalityEstimator.EstimateRows(table, predicate, options);

        await CardinalityEstimatorParityOracleTests.AssertParityAsync(
            connectionString,
            "SELECT k FROM dbo.Sk WHERE f <= 9 GROUP BY k OPTION (USE HINT('FORCE_DEFAULT_CARDINALITY_ESTIMATION'));",
            GroupByAndTopCardinalityEstimator.EstimateGroupBy(table, ["k"], rows, filteredRows, options, predicate),
            0.05);
    }
}
