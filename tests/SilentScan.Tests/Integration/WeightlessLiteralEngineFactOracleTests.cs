using Microsoft.Data.SqlClient;
using SilentScan.Core.TypeInference;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WeightlessLiteralRuleId)]
public sealed class WeightlessLiteralEngineFactOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(WeightlessLiteralEngineFactOracleTests)}_{Guid.NewGuid():N}";

    private const string Ddl = """
        CREATE TABLE dbo.Names (
            Legacy NVARCHAR(40) COLLATE Latin1_General_CI_AS NOT NULL,
            Modern NVARCHAR(40) COLLATE Latin1_General_100_CI_AS NOT NULL,
            Binary2 NVARCHAR(40) COLLATE Latin1_General_100_BIN2 NOT NULL,
            SqlLegacy VARCHAR(40) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL);
        INSERT INTO dbo.Names (Legacy, Modern, Binary2, SqlLegacy) VALUES
            (N'', N'', N'', ''),
            (NCHAR(0xD83D) + NCHAR(0xDE01), NCHAR(0xD83D) + NCHAR(0xDE01), NCHAR(0xD83D) + NCHAR(0xDE01), 'z'),
            (N'a', N'a', N'a', 'a');
        GO
        """;

    private static readonly string Emoji = char.ConvertFromUtf32(0x1F600);

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync(Ddl, _databaseName);
    }

    public async Task DisposeAsync() =>
        await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    private async Task<int> CountAsync(string predicate)
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString(_databaseName));
        await connection.OpenAsync();
        await using var command = new SqlCommand($"SELECT COUNT(*) FROM dbo.Names WHERE {predicate};", connection);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    [Theory]
    [InlineData("Legacy", 2)]
    [InlineData("SqlLegacy", 1)]
    [InlineData("Modern", 0)]
    [InlineData("Binary2", 0)]
    public async Task EqualityWithASupplementaryLiteral_MatchesRowsOnlyUnderAVersion80Collation(string column, int expected)
    {
        Assert.Equal(expected, await CountAsync($"{column} = N'{Emoji}'"));
    }

    [Theory]
    [InlineData("Legacy <> N'{0}'", 1)]
    [InlineData("Modern <> N'{0}'", 3)]
    [InlineData("Legacy IN (N'{0}', N'q')", 2)]
    [InlineData("Modern IN (N'{0}', N'q')", 0)]
    [InlineData("Legacy BETWEEN N'{0}' AND N'{0}'", 2)]
    [InlineData("Modern BETWEEN N'{0}' AND N'{0}'", 0)]
    [InlineData("Legacy LIKE N'{0}'", 2)]
    [InlineData("Modern LIKE N'{0}'", 0)]
    [InlineData("Legacy = N'a{0}'", 1)]
    [InlineData("Modern = N'a{0}'", 0)]
    public async Task EveryComparisonShapeTheRuleNames_FollowsTheSameDivide(string predicate, int expected)
    {
        Assert.Equal(expected, await CountAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, predicate, Emoji)));
    }

    [Fact]
    public async Task AnExplicitCollateOnTheColumn_DecidesWhichBehaviourApplies()
    {
        Assert.Equal(0, await CountAsync($"Legacy COLLATE Latin1_General_100_CI_AS = N'{Emoji}'"));
        Assert.Equal(2, await CountAsync($"Modern COLLATE Latin1_General_CI_AS = N'{Emoji}'"));
    }

    [Theory]
    [InlineData("Latin1_General_CI_AS", 80)]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", 80)]
    [InlineData("Cyrillic_General_CI_AS", 80)]
    [InlineData("Japanese_CI_AS", 80)]
    [InlineData("Chinese_PRC_90_CI_AS", 90)]
    [InlineData("Latin1_General_100_CI_AS", 100)]
    [InlineData("Japanese_XJIS_140_CI_AS_VSS", 140)]
    [InlineData("Chinese_Simplified_Pinyin_160_CI_AS_SC_UTF8", 160)]
    public async Task EveryUnitTheCatalogCallsWeightless_IsIgnoredByTheEngine(string collation, int version)
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString(_databaseName));
        await connection.OpenAsync();
        await using var command = new SqlCommand($"""
            ;WITH n AS (SELECT TOP 65536 CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) - 1 AS INT) AS c FROM sys.all_objects a, sys.all_objects b)
            SELECT c FROM n WHERE (N'a' + NCHAR(c) + N'b') COLLATE {collation} = N'ab';
            """, connection);
        var ignored = new HashSet<int>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                ignored.Add(reader.GetInt32(0));
            }
        }

        var claimed = Enumerable.Range(0, 65536).Where(unit => WeightlessCodeUnits.Contains(version, (char)unit)).ToList();
        Assert.NotEmpty(claimed);
        foreach (var unit in claimed)
        {
            Assert.Contains(unit, ignored);
        }
        Assert.True(ignored.Count >= claimed.Count);
    }
}
