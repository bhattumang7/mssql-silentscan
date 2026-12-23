using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

public sealed class TypedColumnEstimateDatabase : IAsyncLifetime
{
    public static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public string DatabaseName { get; } = $"{nameof(TypedColumnEstimateOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(DatabaseName);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.TC_A (Id INT IDENTITY PRIMARY KEY, k INT NOT NULL, i INT NOT NULL, si SMALLINT NOT NULL, bi BIGINT NOT NULL, v VARCHAR(10) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, nv NVARCHAR(10) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, w VARCHAR(10) COLLATE Latin1_General_CI_AS NOT NULL, nw NVARCHAR(10) COLLATE Latin1_General_CI_AS NOT NULL, c CHAR(10) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, d DATE NOT NULL, dt DATETIME NOT NULL, d2 DATETIME2(7) NOT NULL, m2 DECIMAL(10,2) NOT NULL, m4 DECIMAL(12,4) NOT NULL, f FLOAT NOT NULL);
            GO
            WITH x AS (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS r FROM sys.all_columns a CROSS JOIN sys.all_columns b),
             y AS (SELECT r, CAST(r % 100 AS INT) AS g FROM x)
            INSERT dbo.TC_A (k, i, si, bi, v, nv, w, nw, c, d, dt, d2, m2, m4, f)
            SELECT r % 10, g, g, g, CAST(g AS VARCHAR(10)), CAST(g AS NVARCHAR(10)), CAST(g AS VARCHAR(10)), CAST(g AS NVARCHAR(10)), CAST(g AS CHAR(10)), DATEADD(DAY, g, CAST('20200101' AS DATE)), DATEADD(DAY, g, CAST('20200101' AS DATETIME)), DATEADD(DAY, g, CAST('20200101' AS DATETIME2(7))), g, g, g FROM y;
            CREATE STATISTICS s_TC_A_k ON dbo.TC_A (k) WITH FULLSCAN;
            CREATE STATISTICS s_TC_A_i ON dbo.TC_A (i) WITH FULLSCAN;
            CREATE STATISTICS s_TC_A_si ON dbo.TC_A (si) WITH FULLSCAN;
            CREATE STATISTICS s_TC_A_bi ON dbo.TC_A (bi) WITH FULLSCAN;
            CREATE STATISTICS s_TC_A_v ON dbo.TC_A (v) WITH FULLSCAN;
            CREATE STATISTICS s_TC_A_nv ON dbo.TC_A (nv) WITH FULLSCAN;
            CREATE STATISTICS s_TC_A_w ON dbo.TC_A (w) WITH FULLSCAN;
            CREATE STATISTICS s_TC_A_nw ON dbo.TC_A (nw) WITH FULLSCAN;
            CREATE STATISTICS s_TC_A_c ON dbo.TC_A (c) WITH FULLSCAN;
            CREATE STATISTICS s_TC_A_d ON dbo.TC_A (d) WITH FULLSCAN;
            CREATE STATISTICS s_TC_A_dt ON dbo.TC_A (dt) WITH FULLSCAN;
            CREATE STATISTICS s_TC_A_d2 ON dbo.TC_A (d2) WITH FULLSCAN;
            CREATE STATISTICS s_TC_A_m2 ON dbo.TC_A (m2) WITH FULLSCAN;
            CREATE STATISTICS s_TC_A_m4 ON dbo.TC_A (m4) WITH FULLSCAN;
            CREATE STATISTICS s_TC_A_f ON dbo.TC_A (f) WITH FULLSCAN;
            UPDATE STATISTICS dbo.TC_A WITH FULLSCAN;
            GO
            CREATE TABLE dbo.TC_B (Id INT IDENTITY PRIMARY KEY, k INT NOT NULL, i INT NOT NULL, si SMALLINT NOT NULL, bi BIGINT NOT NULL, v VARCHAR(10) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, nv NVARCHAR(10) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, w VARCHAR(10) COLLATE Latin1_General_CI_AS NOT NULL, nw NVARCHAR(10) COLLATE Latin1_General_CI_AS NOT NULL, c CHAR(10) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, d DATE NOT NULL, dt DATETIME NOT NULL, d2 DATETIME2(7) NOT NULL, m2 DECIMAL(10,2) NOT NULL, m4 DECIMAL(12,4) NOT NULL, f FLOAT NOT NULL);
            GO
            WITH x AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS r FROM sys.all_columns a CROSS JOIN sys.all_columns b),
             y AS (SELECT r, CAST(r % 50 AS INT) AS g FROM x)
            INSERT dbo.TC_B (k, i, si, bi, v, nv, w, nw, c, d, dt, d2, m2, m4, f)
            SELECT r % 10, g, g, g, CAST(g AS VARCHAR(10)), CAST(g AS NVARCHAR(10)), CAST(g AS VARCHAR(10)), CAST(g AS NVARCHAR(10)), CAST(g AS CHAR(10)), DATEADD(DAY, g, CAST('20200101' AS DATE)), DATEADD(DAY, g, CAST('20200101' AS DATETIME)), DATEADD(DAY, g, CAST('20200101' AS DATETIME2(7))), g, g, g FROM y;
            CREATE STATISTICS s_TC_B_k ON dbo.TC_B (k) WITH FULLSCAN;
            CREATE STATISTICS s_TC_B_i ON dbo.TC_B (i) WITH FULLSCAN;
            CREATE STATISTICS s_TC_B_si ON dbo.TC_B (si) WITH FULLSCAN;
            CREATE STATISTICS s_TC_B_bi ON dbo.TC_B (bi) WITH FULLSCAN;
            CREATE STATISTICS s_TC_B_v ON dbo.TC_B (v) WITH FULLSCAN;
            CREATE STATISTICS s_TC_B_nv ON dbo.TC_B (nv) WITH FULLSCAN;
            CREATE STATISTICS s_TC_B_w ON dbo.TC_B (w) WITH FULLSCAN;
            CREATE STATISTICS s_TC_B_nw ON dbo.TC_B (nw) WITH FULLSCAN;
            CREATE STATISTICS s_TC_B_c ON dbo.TC_B (c) WITH FULLSCAN;
            CREATE STATISTICS s_TC_B_d ON dbo.TC_B (d) WITH FULLSCAN;
            CREATE STATISTICS s_TC_B_dt ON dbo.TC_B (dt) WITH FULLSCAN;
            CREATE STATISTICS s_TC_B_d2 ON dbo.TC_B (d2) WITH FULLSCAN;
            CREATE STATISTICS s_TC_B_m2 ON dbo.TC_B (m2) WITH FULLSCAN;
            CREATE STATISTICS s_TC_B_m4 ON dbo.TC_B (m4) WITH FULLSCAN;
            CREATE STATISTICS s_TC_B_f ON dbo.TC_B (f) WITH FULLSCAN;
            UPDATE STATISTICS dbo.TC_B WITH FULLSCAN;
            """,
            DatabaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(DatabaseName);
}

[Trait("Category", "Oracle")]
public sealed class TypedColumnEstimateOracleTests(TypedColumnEstimateDatabase database)
    : IClassFixture<TypedColumnEstimateDatabase>
{
    private const double ShowplanRelativePrecision = 2e-5;

    private static readonly string[] Queries =
    [
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.v = b.i",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.i = b.v",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.v = b.i WHERE a.k = 3",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.v = b.i WHERE b.i = 5",
        "SELECT a.Id FROM dbo.TC_A a WHERE EXISTS (SELECT 1 FROM dbo.TC_B b WHERE a.v = b.i)",
        "SELECT Id FROM dbo.TC_A WHERE v = i",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.nv = b.i",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.i = b.nv",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.nv = b.i WHERE a.k = 3",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.nv = b.i WHERE b.i = 5",
        "SELECT a.Id FROM dbo.TC_A a WHERE EXISTS (SELECT 1 FROM dbo.TC_B b WHERE a.nv = b.i)",
        "SELECT Id FROM dbo.TC_A WHERE nv = i",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.w = b.i",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.i = b.w",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.w = b.i WHERE a.k = 3",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.w = b.i WHERE b.i = 5",
        "SELECT a.Id FROM dbo.TC_A a WHERE EXISTS (SELECT 1 FROM dbo.TC_B b WHERE a.w = b.i)",
        "SELECT Id FROM dbo.TC_A WHERE w = i",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.v = b.nv",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.nv = b.v",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.v = b.nv WHERE a.k = 3",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.v = b.nv WHERE b.nv = N'5'",
        "SELECT a.Id FROM dbo.TC_A a WHERE EXISTS (SELECT 1 FROM dbo.TC_B b WHERE a.v = b.nv)",
        "SELECT Id FROM dbo.TC_A WHERE v = nv",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.w = b.nw",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.nw = b.w",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.w = b.nw WHERE a.k = 3",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.w = b.nw WHERE b.nw = N'5'",
        "SELECT a.Id FROM dbo.TC_A a WHERE EXISTS (SELECT 1 FROM dbo.TC_B b WHERE a.w = b.nw)",
        "SELECT Id FROM dbo.TC_A WHERE w = nw",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.c = b.v",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.v = b.c",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.c = b.v WHERE a.k = 3",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.c = b.v WHERE b.v = '5'",
        "SELECT a.Id FROM dbo.TC_A a WHERE EXISTS (SELECT 1 FROM dbo.TC_B b WHERE a.c = b.v)",
        "SELECT Id FROM dbo.TC_A WHERE c = v",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.i = b.bi",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.bi = b.i",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.i = b.bi WHERE a.k = 3",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.i = b.bi WHERE b.bi = 5",
        "SELECT a.Id FROM dbo.TC_A a WHERE EXISTS (SELECT 1 FROM dbo.TC_B b WHERE a.i = b.bi)",
        "SELECT Id FROM dbo.TC_A WHERE i = bi",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.si = b.i",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.i = b.si",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.si = b.i WHERE a.k = 3",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.si = b.i WHERE b.i = 5",
        "SELECT a.Id FROM dbo.TC_A a WHERE EXISTS (SELECT 1 FROM dbo.TC_B b WHERE a.si = b.i)",
        "SELECT Id FROM dbo.TC_A WHERE si = i",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.m2 = b.m4",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.m4 = b.m2",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.m2 = b.m4 WHERE a.k = 3",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.m2 = b.m4 WHERE b.m4 = 5",
        "SELECT a.Id FROM dbo.TC_A a WHERE EXISTS (SELECT 1 FROM dbo.TC_B b WHERE a.m2 = b.m4)",
        "SELECT Id FROM dbo.TC_A WHERE m2 = m4",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.i = b.m2",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.m2 = b.i",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.i = b.m2 WHERE a.k = 3",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.i = b.m2 WHERE b.m2 = 5",
        "SELECT a.Id FROM dbo.TC_A a WHERE EXISTS (SELECT 1 FROM dbo.TC_B b WHERE a.i = b.m2)",
        "SELECT Id FROM dbo.TC_A WHERE i = m2",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.i = b.f",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.f = b.i",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.i = b.f WHERE a.k = 3",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.i = b.f WHERE b.f = 5",
        "SELECT a.Id FROM dbo.TC_A a WHERE EXISTS (SELECT 1 FROM dbo.TC_B b WHERE a.i = b.f)",
        "SELECT Id FROM dbo.TC_A WHERE i = f",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.d = b.dt",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.dt = b.d",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.d = b.dt WHERE a.k = 3",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.d = b.dt WHERE b.dt = '20200106'",
        "SELECT a.Id FROM dbo.TC_A a WHERE EXISTS (SELECT 1 FROM dbo.TC_B b WHERE a.d = b.dt)",
        "SELECT Id FROM dbo.TC_A WHERE d = dt",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.d = b.d2",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.d2 = b.d",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.d = b.d2 WHERE a.k = 3",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.d = b.d2 WHERE b.d2 = '20200106'",
        "SELECT a.Id FROM dbo.TC_A a WHERE EXISTS (SELECT 1 FROM dbo.TC_B b WHERE a.d = b.d2)",
        "SELECT Id FROM dbo.TC_A WHERE d = d2",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.dt = b.d2",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.d2 = b.dt",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.dt = b.d2 WHERE a.k = 3",
        "SELECT a.Id FROM dbo.TC_A a JOIN dbo.TC_B b ON a.dt = b.d2 WHERE b.d2 = '20200106'",
        "SELECT a.Id FROM dbo.TC_A a WHERE EXISTS (SELECT 1 FROM dbo.TC_B b WHERE a.dt = b.d2)",
        "SELECT Id FROM dbo.TC_A WHERE dt = d2",
    ];

    public static TheoryData<string, bool> Cases()
    {
        var cases = new TheoryData<string, bool>();
        foreach (var query in Queries)
        {
            cases.Add(query, false);
            cases.Add(query, true);
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task TypedColumnEstimatesMatchTheServer(string query, bool legacy)
    {
        var connectionString = TypedColumnEstimateDatabase.Options.BuildConnectionString(database.DatabaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var (model, option) = legacy
            ? (CardinalityModelOptions.Legacy(170), "OPTION (RECOMPILE, USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'))")
            : (CardinalityModelOptions.New(170), "OPTION (RECOMPILE)");

        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connectionString, $"{query} {option};");
        double ours;
        try
        {
            ours = JoinEstimateParityOracleTests.OurJoinRows(query, catalog, model);
        }
        catch (InvalidOperationException error)
        {
            Assert.Fail($"{query} legacy={legacy} server={server} declined={error.Message}");
            return;
        }

        Assert.True(Math.Abs(ours - server) <= server * ShowplanRelativePrecision, $"{query} legacy={legacy} server={server} ours={ours}");
    }
}
