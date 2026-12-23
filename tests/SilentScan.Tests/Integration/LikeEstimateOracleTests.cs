using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Parsing;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class LikeEstimateOracleTests : IAsyncLifetime
{
    private const double RelativePrecision = 2e-5;

    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private static readonly int[] Levels = [110, 120, 150, 170];

    private static readonly string[] Columns = ["Vi", "Vb", "Ni", "Nb"];

    private readonly string _databaseName = $"{nameof(LikeEstimateOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync(
            """
            ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;
            ALTER DATABASE CURRENT SET AUTO_CREATE_STATISTICS OFF;
            GO
            CREATE TABLE dbo.T (
                A INT NOT NULL,
                Vi VARCHAR(20) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
                Vb VARCHAR(20) COLLATE Latin1_General_100_BIN2 NOT NULL,
                Ni NVARCHAR(20) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
                Nb NVARCHAR(20) COLLATE Latin1_General_100_BIN2 NOT NULL);
            GO
            WITH N AS (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT dbo.T
            SELECT n, v, v, v, v
            FROM N CROSS APPLY (SELECT CONCAT(CHAR(97 + n % 26), CHAR(97 + (n / 26) % 26), n)) AS x(v);
            CREATE STATISTICS ST_Vi ON dbo.T (Vi) WITH FULLSCAN;
            CREATE STATISTICS ST_Vb ON dbo.T (Vb) WITH FULLSCAN;
            CREATE STATISTICS ST_Ni ON dbo.T (Ni) WITH FULLSCAN;
            CREATE STATISTICS ST_Nb ON dbo.T (Nb) WITH FULLSCAN;
            GO
            """,
            _databaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    private sealed record Shape(string Predicate, bool UsesSummary, bool Modelled, string Declare = "", bool LegacyModelled = true, bool VarcharOnly = false, bool LegacyWide = false);

    private static readonly Shape[] Shapes =
    [
        new("{0} LIKE 'ab%'", true, true),
        new("{0} LIKE '%12'", true, true),
        new("{0} LIKE '%12%'", true, true),
        new("{0} LIKE 'a_1%'", true, true),
        new("{0} LIKE '[a-c]b%'", true, true),
        new("{0} LIKE '[^a-c]%1'", true, true),
        new("{0} NOT LIKE 'ab%'", true, true),
        new("{0} NOT LIKE '%12%'", true, true),
        new("{0} LIKE 'ab27'", true, true),
        new("{0} LIKE '%12!%%' ESCAPE '!'", false, true),
        new("{0} LIKE 'ab!%%' ESCAPE '!'", false, true, VarcharOnly: true),
        new("{0} LIKE 'a!b%' ESCAPE '!'", false, true, VarcharOnly: true),
        new("{0} LIKE 'a!b%1' ESCAPE '!'", false, true, VarcharOnly: true, LegacyWide: true),
        new("{0} LIKE 'a[bc]!%%' ESCAPE '!'", false, true, VarcharOnly: true, LegacyWide: true),
        new("{0} LIKE 'a[b-d]%!%' ESCAPE '!'", false, true, VarcharOnly: true, LegacyWide: true),
        new("{0} LIKE @p", false, true, "DECLARE @p VARCHAR(20) = 'ab%'; ", LegacyModelled: false),
    ];

    [Fact]
    public async Task LikeEstimatesMatchServer()
    {
        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var mismatches = new List<string>();
        foreach (var level in Levels)
        {
            foreach (var column in Columns)
            {
                foreach (var shape in Shapes)
                {
                    await CompareAsync(connectionString, catalog, level, column, shape, mismatches);
                }
            }
        }

        Assert.True(mismatches.Count == 0, string.Join('\n', mismatches));
    }

    private static async Task CompareAsync(string connectionString, DatabaseCatalog catalog, int level, string column, Shape shape, List<string> mismatches)
    {
        var legacy = level < 120;
        if (legacy && !shape.LegacyModelled && shape.Declare.Length > 0)
        {
            return;
        }

        var predicate = string.Format(System.Globalization.CultureInfo.InvariantCulture, shape.Predicate, column);
        var sql = $"{shape.Declare}SELECT 1 AS c FROM dbo.T WHERE {predicate} OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{level}'));";
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connectionString, sql);
        var script = (TSqlScript)SqlScriptParser.ParseText("j.sql", sql).Fragment!;
        var statement = (SelectStatement)script.Batches[0].Statements[^1];
        var modelled = shape.Modelled
            && (!legacy || shape.LegacyModelled)
            && !(shape.UsesSummary && column == "Ni")
            && !(shape.VarcharOnly && column.StartsWith('N') && !(column == "Nb" && !legacy) && !(legacy && shape.LegacyWide));
        double ours;
        try
        {
            ours = JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.From(catalog, statement.OptimizerHints));
        }
        catch (InvalidOperationException exception)
        {
            if (modelled)
            {
                mismatches.Add($"{level} {predicate}: server {server}, declined: {exception.Message}");
            }

            return;
        }

        if (!modelled)
        {
            mismatches.Add($"{level} {predicate}: server {server}, expected a decline, got {ours}");
        }
        else if (Math.Abs(ours - server) > (server * RelativePrecision) + 0.01)
        {
            mismatches.Add($"{level} {predicate}: server {server}, ours {ours}");
        }
    }
}
