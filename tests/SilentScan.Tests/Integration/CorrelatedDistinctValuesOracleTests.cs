using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Tests.Support;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class CorrelatedDistinctValuesOracleTests : OracleTestFixture
{
    private const string GroupBy = "SELECT A, B FROM dbo.Pairs GROUP BY A, B";

    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;

    protected override string Ddl => """
        CREATE TABLE dbo.Pairs (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, B INT NOT NULL);
        GO
        WITH N AS (SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.Pairs SELECT n, n % 20, n % 10 FROM N;
        GO
        CREATE STATISTICS ST_A ON dbo.Pairs (A) WITH FULLSCAN;
        CREATE STATISTICS ST_B ON dbo.Pairs (B) WITH FULLSCAN;
        """;

    [Fact]
    public async Task OnlyTheTraceFlagCombinesDistinctCountsWithBackoff()
    {
        var connectionString = Options.BuildConnectionString(DatabaseName);
        var table = (await new LiveCatalogReader(connectionString).ReadAsync()).Find("dbo.Pairs")!;
        var estimates = new List<string>();
        var expected = new List<string>();
        foreach (var level in new[] { 120, 130, 140, 150, 160, 170 })
        {
            foreach (var (hints, correlated) in new[]
            {
                ("", false),
                (", 'ENABLE_QUERY_OPTIMIZER_HOTFIXES'", false),
                ("), QUERYTRACEON 10074", true),
            })
            {
                var server = await JoinEstimateParityOracleTests.ServerRowsAsync(
                    connectionString,
                    $"{GroupBy} OPTION (RECOMPILE, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{level}'{hints}{(correlated ? "" : ")")});");
                var options = CardinalityModelOptions.New(level) with { AssumeCorrelatedDistinctValues = correlated };
                var ours = GroupByAndTopCardinalityEstimator.EstimateGroupBy(table, ["A", "B"], 2000.0, 2000.0, options);
                estimates.Add(FormattableString.Invariant($"{level}{hints}: {server:F1}"));
                expected.Add(FormattableString.Invariant($"{level}{hints}: {ours:F1}"));
            }
        }

        Assert.Equal(expected, estimates);
    }
}
