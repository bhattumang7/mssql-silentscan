using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class StringFilteredStatisticsOracleTests : IAsyncLifetime
{
    private const double RelativePrecision = 2e-5;

    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private static readonly (string Name, string Type)[] Columns =
    [
        ("VDefault", "VARCHAR(12)"),
        ("VWinCi", "VARCHAR(12) COLLATE Latin1_General_CI_AS"),
        ("VWinCs", "VARCHAR(12) COLLATE Latin1_General_CS_AS"),
        ("VBin2", "VARCHAR(12) COLLATE Latin1_General_BIN2"),
    ];

    private readonly string _databaseName = $"{nameof(StringFilteredStatisticsOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync(BuildScript(), _databaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    private static string BuildScript()
    {
        var columnDefinitions = string.Join(", ", Columns.Select(c => $"{c.Name} {c.Type} NOT NULL"));
        var tag = "CASE WHEN n % 5 = 0 THEN 'abc' WHEN n % 5 = 1 THEN 'ABC' WHEN n % 5 = 2 THEN 'Abc' ELSE CONCAT('x', n % 7) END";
        var selectList = string.Join(", ", Columns.Select(_ => tag));
        var statistics = string.Join("\n", Columns.SelectMany(c => new[]
        {
            $"CREATE STATISTICS ST_{c.Name} ON dbo.T ({c.Name}) WITH FULLSCAN;",
            $"CREATE STATISTICS ST_F_{c.Name} ON dbo.T (K) WHERE {c.Name} = 'abc' WITH FULLSCAN;",
        }));
        return $"""
            ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;
            ALTER DATABASE CURRENT SET AUTO_CREATE_STATISTICS OFF;
            GO
            CREATE TABLE dbo.T (K INT NOT NULL, {columnDefinitions});
            GO
            WITH N AS (SELECT TOP (4000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT dbo.T SELECT CASE WHEN n % 5 = 0 THEN n % 40 ELSE n % 400 END, {selectList} FROM N;
            {statistics}
            GO
            """;
    }

    public static TheoryData<string, string, int> Cases()
    {
        var data = new TheoryData<string, string, int>();
        foreach (var (name, _) in Columns)
        {
            foreach (var literal in new[] { "abc", "ABC", "Abc" })
            {
                foreach (var key in new[] { 5, 200 })
                {
                    data.Add(name, literal, key);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task FilteredStatisticsEstimateMatchesServerOrDeclines(string column, string literal, int key)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var sql = $"SELECT 1 AS c FROM dbo.T t WHERE t.{column} = '{literal}' AND t.K = {key}";
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE);");
        var table = catalog.Find("dbo.T")!;
        var predicate = new AndFilterPredicate(
        [
            new ColumnComparisonPredicate(column, ComparisonOperator.Equal, literal),
            new ColumnComparisonPredicate("K", ComparisonOperator.Equal, key),
        ]);
        if (!FilterCardinalityEstimator.TryEstimateRows(table, predicate, CardinalityModelOptions.From(catalog), out var ours))
        {
            return;
        }

        Assert.InRange(ours, server * (1.0 - RelativePrecision) - 0.01, server * (1.0 + RelativePrecision) + 0.01);
    }
}
