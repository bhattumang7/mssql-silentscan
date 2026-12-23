using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Parsing;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

public sealed class JoinDistinctFixture : IAsyncLifetime
{
    public static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public string DatabaseName { get; } = $"JoinDistinct_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(DatabaseName);
        await new ScriptDeployer(Options).DeployAsync("""
            CREATE TABLE dbo.W10JA (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, j INT NOT NULL, x INT NOT NULL);
            CREATE TABLE dbo.W10JC (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, j INT NOT NULL, x INT NOT NULL);
            CREATE TABLE dbo.W10JD (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, j INT NOT NULL);
            CREATE TABLE dbo.W10CA (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, j INT NOT NULL);
            CREATE TABLE dbo.W10CC (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, j INT NOT NULL);
            CREATE TABLE dbo.W10CD (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, j INT NOT NULL);
            CREATE TABLE dbo.W10CE (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, j INT NOT NULL);
            CREATE TABLE dbo.W10CF (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, j INT NOT NULL, m INT NOT NULL);
            CREATE TABLE dbo.W10YA (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, x INT NOT NULL);
            CREATE TABLE dbo.W10YC (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, x INT NOT NULL, j INT NOT NULL);
            CREATE TABLE dbo.W10YD (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, j INT NOT NULL);
            CREATE TABLE dbo.W10YE (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, j INT NOT NULL);
            CREATE TABLE dbo.W10NA (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, j INT NOT NULL);
            CREATE TABLE dbo.W10NC (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, j INT NOT NULL);
            CREATE TABLE dbo.W10ND (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, j INT NOT NULL);
            CREATE TABLE dbo.W9EA (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, j INT NOT NULL);
            CREATE TABLE dbo.W9EB (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, j INT NOT NULL);
            CREATE TABLE dbo.W9EC (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, j INT NOT NULL);
            CREATE TABLE dbo.W9ED (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, j INT NOT NULL);
            CREATE TABLE dbo.W9EE (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, j INT NOT NULL);
            CREATE TABLE dbo.W9EF (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, j INT NOT NULL);
            GO
            INSERT dbo.W10JA (k, j, x) SELECT TOP (1000) (n - 1) % 100 + 1, ((n - 1) % 100) / 10 + 1, (n - 1) % 100 + 1 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns p CROSS JOIN sys.all_columns q) AS s ORDER BY s.n;
            INSERT dbo.W10JC (k, j, x) SELECT TOP (100) n, (n - 1) % 10 + 1, n FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns p CROSS JOIN sys.all_columns q) AS s ORDER BY s.n;
            INSERT dbo.W10JD (k, j) SELECT TOP (100) n + 50, (n - 1) % 10 + 1 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns p CROSS JOIN sys.all_columns q) AS s ORDER BY s.n;
            INSERT dbo.W10CA (k, j) SELECT TOP (1000) (n - 1) % 100 + 1, ((n - 1) % 100) / 10 + 1 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns x CROSS JOIN sys.all_columns y) AS s ORDER BY s.n;
            INSERT dbo.W10CC (k, j) SELECT TOP (100) n, (n - 1) % 10 + 1 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns x CROSS JOIN sys.all_columns y) AS s ORDER BY s.n;
            INSERT dbo.W10CD (k, j) SELECT TOP (100) n, (n - 1) % 10 + 6 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns x CROSS JOIN sys.all_columns y) AS s ORDER BY s.n;
            INSERT dbo.W10CE (k, j) SELECT TOP (100) n + 50, (n - 1) % 10 + 6 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns x CROSS JOIN sys.all_columns y) AS s ORDER BY s.n;
            INSERT dbo.W10CF (k, j, m) SELECT TOP (100) n, (n - 1) / 10 + 1, (n - 1) % 10 + 6 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns x CROSS JOIN sys.all_columns y) AS s ORDER BY s.n;
            INSERT dbo.W10YA (k, x) SELECT TOP (1000) (n - 1) % 100 + 1, (n - 1) % 100 + 1 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns p CROSS JOIN sys.all_columns q) AS s ORDER BY s.n;
            INSERT dbo.W10YC (k, x, j) SELECT TOP (100) n, n, (n - 1) % 10 + 1 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns p CROSS JOIN sys.all_columns q) AS s ORDER BY s.n;
            INSERT dbo.W10YD (k, j) SELECT TOP (100) n, (n - 1) % 10 + 6 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns p CROSS JOIN sys.all_columns q) AS s ORDER BY s.n;
            INSERT dbo.W10YE (k, j) SELECT TOP (100) n + 50, (n - 1) % 10 + 6 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns p CROSS JOIN sys.all_columns q) AS s ORDER BY s.n;
            INSERT dbo.W10NA (k, j) SELECT TOP (1000) (n - 1) % 100 + 1, ((n - 1) % 100) / 10 + 1 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns p CROSS JOIN sys.all_columns q) AS s ORDER BY s.n;
            INSERT dbo.W10NC (k, j) SELECT TOP (100) n, (n - 1) % 10 + 1 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns p CROSS JOIN sys.all_columns q) AS s ORDER BY s.n;
            INSERT dbo.W10ND (k, j) SELECT TOP (100) n + 50, (n - 1) % 10 + 1 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns p CROSS JOIN sys.all_columns q) AS s ORDER BY s.n;
            INSERT dbo.W9EA (k, j) SELECT TOP (1000) (n - 1) % 100 + 1, ((n - 1) % 100) / 10 + 1 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns x CROSS JOIN sys.all_columns y) AS s ORDER BY s.n;
            INSERT dbo.W9EB (k, j) SELECT TOP (100) (n - 1) % 100 + 51, ((n - 1) % 100) / 10 + 6 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns x CROSS JOIN sys.all_columns y) AS s ORDER BY s.n;
            INSERT dbo.W9EC (k, j) SELECT TOP (100) n, (n - 1) / 10 + 1 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns x CROSS JOIN sys.all_columns y) AS s ORDER BY s.n;
            INSERT dbo.W9ED (k, j) SELECT TOP (50) n, (n - 1) / 10 + 1 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns x CROSS JOIN sys.all_columns y) AS s ORDER BY s.n;
            INSERT dbo.W9EE (k, j) SELECT TOP (100) (n - 1) % 50 + 501, ((n - 1) % 50) / 10 + 51 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns x CROSS JOIN sys.all_columns y) AS s ORDER BY s.n;
            INSERT dbo.W9EF (k, j) SELECT TOP (100) n + 5000, n FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns x CROSS JOIN sys.all_columns y) AS s ORDER BY s.n;
            GO
            CREATE STATISTICS ST_W10JAk ON dbo.W10JA (k) WITH FULLSCAN;
            CREATE STATISTICS ST_W10JAj ON dbo.W10JA (j) WITH FULLSCAN;
            CREATE STATISTICS ST_W10JAx ON dbo.W10JA (x) WITH FULLSCAN;
            CREATE STATISTICS ST_W10JCk ON dbo.W10JC (k) WITH FULLSCAN;
            CREATE STATISTICS ST_W10JCj ON dbo.W10JC (j) WITH FULLSCAN;
            CREATE STATISTICS ST_W10JCx ON dbo.W10JC (x) WITH FULLSCAN;
            CREATE STATISTICS ST_W10JDk ON dbo.W10JD (k) WITH FULLSCAN;
            CREATE STATISTICS ST_W10JDj ON dbo.W10JD (j) WITH FULLSCAN;
            CREATE STATISTICS ST_W10CAk ON dbo.W10CA (k) WITH FULLSCAN;
            CREATE STATISTICS ST_W10CAj ON dbo.W10CA (j) WITH FULLSCAN;
            CREATE STATISTICS ST_W10CAkj ON dbo.W10CA (k, j) WITH FULLSCAN;
            CREATE STATISTICS ST_W10CCk ON dbo.W10CC (k) WITH FULLSCAN;
            CREATE STATISTICS ST_W10CCj ON dbo.W10CC (j) WITH FULLSCAN;
            CREATE STATISTICS ST_W10CDk ON dbo.W10CD (k) WITH FULLSCAN;
            CREATE STATISTICS ST_W10CDj ON dbo.W10CD (j) WITH FULLSCAN;
            CREATE STATISTICS ST_W10CEk ON dbo.W10CE (k) WITH FULLSCAN;
            CREATE STATISTICS ST_W10CEj ON dbo.W10CE (j) WITH FULLSCAN;
            CREATE STATISTICS ST_W10CFk ON dbo.W10CF (k) WITH FULLSCAN;
            CREATE STATISTICS ST_W10CFj ON dbo.W10CF (j) WITH FULLSCAN;
            CREATE STATISTICS ST_W10CFm ON dbo.W10CF (m) WITH FULLSCAN;
            CREATE STATISTICS ST_W10CFkj ON dbo.W10CF (k, j) WITH FULLSCAN;
            CREATE STATISTICS ST_W10YAk ON dbo.W10YA (k) WITH FULLSCAN;
            CREATE STATISTICS ST_W10YAx ON dbo.W10YA (x) WITH FULLSCAN;
            CREATE STATISTICS ST_W10YCk ON dbo.W10YC (k) WITH FULLSCAN;
            CREATE STATISTICS ST_W10YCx ON dbo.W10YC (x) WITH FULLSCAN;
            CREATE STATISTICS ST_W10YCj ON dbo.W10YC (j) WITH FULLSCAN;
            CREATE STATISTICS ST_W10YDk ON dbo.W10YD (k) WITH FULLSCAN;
            CREATE STATISTICS ST_W10YDj ON dbo.W10YD (j) WITH FULLSCAN;
            CREATE STATISTICS ST_W10YEk ON dbo.W10YE (k) WITH FULLSCAN;
            CREATE STATISTICS ST_W10YEj ON dbo.W10YE (j) WITH FULLSCAN;
            CREATE STATISTICS ST_W10NAk ON dbo.W10NA (k) WITH FULLSCAN;
            CREATE STATISTICS ST_W10NAj ON dbo.W10NA (j) WITH FULLSCAN;
            CREATE STATISTICS ST_W10NCk ON dbo.W10NC (k) WITH FULLSCAN;
            CREATE STATISTICS ST_W10NCj ON dbo.W10NC (j) WITH FULLSCAN;
            CREATE STATISTICS ST_W10NDk ON dbo.W10ND (k) WITH FULLSCAN;
            CREATE STATISTICS ST_W10NDj ON dbo.W10ND (j) WITH FULLSCAN;
            CREATE STATISTICS ST_W9EAkj ON dbo.W9EA (k, j) WITH FULLSCAN;
            CREATE STATISTICS ST_W9EAj ON dbo.W9EA (j) WITH FULLSCAN;
            CREATE STATISTICS ST_W9EBkj ON dbo.W9EB (k, j) WITH FULLSCAN;
            CREATE STATISTICS ST_W9EBj ON dbo.W9EB (j) WITH FULLSCAN;
            CREATE STATISTICS ST_W9ECk ON dbo.W9EC (k) WITH FULLSCAN;
            CREATE STATISTICS ST_W9ECj ON dbo.W9EC (j) WITH FULLSCAN;
            CREATE STATISTICS ST_W9EDk ON dbo.W9ED (k) WITH FULLSCAN;
            CREATE STATISTICS ST_W9EDj ON dbo.W9ED (j) WITH FULLSCAN;
            CREATE STATISTICS ST_W9EEkj ON dbo.W9EE (k, j) WITH FULLSCAN;
            CREATE STATISTICS ST_W9EEj ON dbo.W9EE (j) WITH FULLSCAN;
            CREATE STATISTICS ST_W9EFk ON dbo.W9EF (k) WITH FULLSCAN;
            GO
            CREATE TABLE dbo.W16A (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, j INT NOT NULL, f INT NOT NULL);
            CREATE TABLE dbo.W16E (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, j INT NOT NULL);
            GO
            INSERT dbo.W16A (k, j, f) SELECT TOP (1000) (n - 1) % 100 + 1, (n - 1) % 7 + 1, (n - 1) / 100 + 1 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns p CROSS JOIN sys.all_columns q) AS s ORDER BY s.n;
            INSERT dbo.W16E (k, j) SELECT TOP (100) n + 10, (n - 1) % 10 + 1 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns p) AS s ORDER BY s.n;
            GO
            CREATE STATISTICS ST_W16Ak ON dbo.W16A (k) WITH FULLSCAN;
            CREATE STATISTICS ST_W16Aj ON dbo.W16A (j) WITH FULLSCAN;
            CREATE STATISTICS ST_W16Af ON dbo.W16A (f) WITH FULLSCAN;
            CREATE STATISTICS ST_W16Ek ON dbo.W16E (k) WITH FULLSCAN;
            CREATE STATISTICS ST_W16Ej ON dbo.W16E (j) WITH FULLSCAN;
            GO
            CREATE TABLE dbo.W16L (x INT NOT NULL, y INT NOT NULL);
            CREATE TABLE dbo.W16R (x INT NOT NULL, y INT NOT NULL);
            GO
            WITH N AS (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.W16L SELECT n % 100, (n % 100) % 10 FROM N;
            WITH N AS (SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.W16R SELECT n % 50, (n % 50) % 10 FROM N;
            GO
            CREATE STATISTICS ST_W16Lx ON dbo.W16L (x) WITH FULLSCAN;
            CREATE STATISTICS ST_W16Ly ON dbo.W16L (y) WITH FULLSCAN;
            CREATE STATISTICS ST_W16Rx ON dbo.W16R (x) WITH FULLSCAN;
            CREATE STATISTICS ST_W16Ry ON dbo.W16R (y) WITH FULLSCAN;
            GO
            """, DatabaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(DatabaseName);
}

[Trait("Category", "Oracle")]
public sealed class JoinDistinctEstimateOracleTests(JoinDistinctFixture fixture) : IClassFixture<JoinDistinctFixture>
{
    private const double ShowplanRelativePrecision = 2e-5;

    [Theory]
    [InlineData("SELECT a.id FROM dbo.W10CA a JOIN dbo.W10CC c ON c.k = a.k LEFT JOIN dbo.W10CD d ON d.k = a.k AND d.j = c.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT a.id FROM dbo.W10CA a JOIN dbo.W10CC c ON c.k = a.k JOIN dbo.W10CD d ON d.k = a.k AND d.j = c.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT a.id FROM dbo.W10CA a JOIN dbo.W10CC c ON c.k = a.k LEFT JOIN dbo.W10CE d ON d.k = a.k AND d.j = c.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT a.id FROM dbo.W10CA a JOIN dbo.W10CC c ON c.k = a.k JOIN dbo.W10CE d ON d.k = a.k AND d.j = c.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT a.id FROM dbo.W10CA a JOIN dbo.W10CC c ON c.k = a.k LEFT JOIN dbo.W10CF d ON d.k = a.k AND d.j = a.j AND d.m = c.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT a.id FROM dbo.W10CA a JOIN dbo.W10CC c ON c.k = a.k JOIN dbo.W10CF d ON d.k = a.k AND d.j = a.j AND d.m = c.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.k, c.j FROM dbo.W10YA a JOIN dbo.W10YC c ON c.k = a.k OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT a.id FROM dbo.W10YA a JOIN dbo.W10YC c ON c.x = a.x LEFT JOIN dbo.W10YD d ON d.k = a.k AND d.j = c.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT a.id FROM dbo.W10YA a JOIN dbo.W10YC c ON c.x = a.x JOIN dbo.W10YD d ON d.k = a.k AND d.j = c.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT a.id FROM dbo.W10YA a JOIN dbo.W10YC c ON c.x = a.x LEFT JOIN dbo.W10YE d ON d.k = a.k AND d.j = c.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT a.id FROM dbo.W10YA a JOIN dbo.W10YC c ON c.x = a.x JOIN dbo.W10YE d ON d.k = a.k AND d.j = c.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT a.id FROM dbo.W9EA a LEFT JOIN dbo.W9EB b ON b.k = a.k AND b.j = a.j OPTION (RECOMPILE)")]
    [InlineData("SELECT a.id FROM dbo.W9EA a JOIN dbo.W9EB b ON b.k = a.k AND b.j = a.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT a.id FROM dbo.W9EA a LEFT JOIN dbo.W9EE b ON b.k = a.k AND b.j = a.j OPTION (RECOMPILE)")]
    [InlineData("SELECT a.id FROM dbo.W9EA a JOIN dbo.W9EE b ON b.k = a.k AND b.j = a.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT a.id FROM dbo.W9EA a JOIN dbo.W9EC c ON c.k = a.k LEFT JOIN dbo.W9ED d ON d.k = a.k AND d.j = c.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT a.id FROM dbo.W9EA a JOIN dbo.W9EC c ON c.k = a.k JOIN dbo.W9ED d ON d.k = a.k AND d.j = c.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT a.id FROM dbo.W9EA a LEFT JOIN dbo.W9EF f ON f.k = a.k OPTION (RECOMPILE, USE HINT ('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_140'))")]
    [InlineData("SELECT a.id FROM dbo.W9EA a LEFT JOIN dbo.W9EF f ON f.k = a.k OPTION (RECOMPILE, USE HINT ('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_150'))")]
    [InlineData("SELECT a.id FROM dbo.W10NA a LEFT JOIN dbo.W10ND d ON d.k = a.k JOIN dbo.W10NC c ON c.k = d.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT a.id FROM dbo.W10NA a LEFT JOIN dbo.W10ND d ON d.k = a.k LEFT JOIN dbo.W10NA c ON c.k = d.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT a.id FROM dbo.W10NA a JOIN dbo.W10NC d ON d.k = a.k JOIN dbo.W10NA c ON c.k + a.k = c.j OPTION (RECOMPILE, FORCE ORDER)")]
    public Task ContextEdgeEstimateMatchesServer(string sql) => MatchesServer(sql);

    [Theory]
    [InlineData("SELECT a.k, c.j FROM dbo.W10CA a JOIN dbo.W10CC c ON c.k = a.k GROUP BY a.k, c.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT a.j, c.j AS cj FROM dbo.W10CA a JOIN dbo.W10CC c ON c.k = a.k GROUP BY a.j, c.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.k, a.j, c.j AS cj FROM dbo.W10CA a JOIN dbo.W10CC c ON c.k = a.k OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.j FROM dbo.W10CA a JOIN dbo.W10CC c ON c.k = a.k OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.k FROM dbo.W10CA a JOIN dbo.W10CC c ON c.k = a.k OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT c.k, c.j FROM dbo.W10CA a JOIN dbo.W10CC c ON c.k = a.k OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.k, c.j FROM dbo.W10YA a JOIN dbo.W10YC c ON c.x = a.x OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.k, c.j FROM dbo.W10YA a JOIN dbo.W10YC c ON c.k = a.k AND c.x = a.x OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.j, d.j AS dj FROM dbo.W9EA a JOIN dbo.W9ED d ON d.k = a.k OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.j, d.j AS dj FROM dbo.W9EA a JOIN dbo.W9EC c ON c.k = a.k JOIN dbo.W9ED d ON d.k = a.k OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.k, d.j FROM dbo.W10JA a JOIN dbo.W10JD d ON d.k = a.k OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT d.j FROM dbo.W10JA a JOIN dbo.W10JD d ON d.k = a.k OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT d.k, d.j FROM dbo.W10JA a JOIN dbo.W10JD d ON d.k = a.k GROUP BY d.k, d.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT d.k, a.j FROM dbo.W10JD d JOIN dbo.W10JA a ON a.k = d.k OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.k, a.j FROM dbo.W10JA a JOIN dbo.W10JD d ON d.k = a.k AND d.j = a.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.k, a.x FROM dbo.W10JA a JOIN dbo.W10JC c ON c.k = a.k AND c.x = a.x OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.k, c.j FROM dbo.W10NA a JOIN dbo.W10NC c ON c.k = a.k AND c.j + a.j > 3 OPTION (RECOMPILE, FORCE ORDER)")]
    public Task GroupingOverAJoinMatchesServer(string sql) => MatchesServer(sql);

    [Theory]
    [InlineData("SELECT DISTINCT c.k FROM dbo.W10NA a JOIN dbo.W10NC c ON a.k < c.k OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.k, a.j FROM dbo.W10NA a JOIN dbo.W10NC c ON a.k < c.k OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.j, c.j AS cj FROM dbo.W10NA a JOIN dbo.W10NC c ON a.k < c.k OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.k, c.k AS ck FROM dbo.W10NA a JOIN dbo.W10NC c ON a.k < c.k OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.k, d.j FROM dbo.W10NA a JOIN dbo.W10ND d ON d.k = a.k AND d.j <> a.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.k, a.j FROM dbo.W10NA a JOIN dbo.W10ND d ON d.k = a.k AND d.j = a.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT d.k FROM dbo.W10NA a JOIN dbo.W10ND d ON d.k = a.k OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT d.j FROM dbo.W10NA a LEFT JOIN dbo.W10ND d ON d.k = a.k OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.k FROM dbo.W10NA a LEFT JOIN dbo.W10ND d ON d.k = a.k OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT d.k FROM dbo.W10NA a LEFT JOIN dbo.W10ND d ON d.k = a.k OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT a.j, d.j AS dj FROM dbo.W10NA a LEFT JOIN dbo.W10ND d ON d.k = a.k GROUP BY a.j, d.j OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.k, d.k AS dk FROM dbo.W10NA a FULL JOIN dbo.W10ND d ON d.k = a.k OPTION (RECOMPILE)")]
    [InlineData("SELECT DISTINCT d.j FROM dbo.W10NA a FULL JOIN dbo.W10ND d ON d.k = a.k OPTION (RECOMPILE)")]
    [InlineData("SELECT DISTINCT a.j, c.j AS cj FROM dbo.W10NA a LEFT JOIN dbo.W10NC c ON a.k < c.k OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.k, a.j FROM dbo.W10NA a WHERE EXISTS (SELECT 1 FROM dbo.W10ND d WHERE d.k = a.k) OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.k FROM dbo.W10NA a WHERE EXISTS (SELECT 1 FROM dbo.W10ND d WHERE d.k = a.k) OPTION (RECOMPILE, FORCE ORDER)")]
    public Task GroupingOverANonEqualityOrOuterJoinMatchesServer(string sql) => MatchesServer(sql);

    [Theory]
    [InlineData("SELECT DISTINCT a.k FROM dbo.W16A a WHERE NOT EXISTS (SELECT 1 FROM dbo.W16E e WHERE e.k = a.k) OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.j FROM dbo.W16A a WHERE NOT EXISTS (SELECT 1 FROM dbo.W16E e WHERE e.k = a.k) OPTION (RECOMPILE, FORCE ORDER)")]
    [InlineData("SELECT DISTINCT a.k FROM dbo.W16A a WHERE EXISTS (SELECT 1 FROM dbo.W16E e WHERE e.k = a.k AND e.j <= 3) OPTION (RECOMPILE, FORCE ORDER)")]
    public Task GroupingOverAnAntiOrSemiJoinMatchesServer(string sql) => MatchesServer(sql);

    [Theory]
    [InlineData("SELECT DISTINCT a.k FROM dbo.W16A a LEFT JOIN dbo.W16E e ON e.k = a.k WHERE e.k IS NULL OPTION (RECOMPILE, USE HINT ('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160'))")]
    [InlineData("SELECT DISTINCT a.j FROM dbo.W16A a LEFT JOIN dbo.W16E e ON e.k = a.k WHERE e.k IS NULL OPTION (RECOMPILE, USE HINT ('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160'))")]
    [InlineData("SELECT DISTINCT a.k, a.j FROM dbo.W16A a LEFT JOIN dbo.W16E e ON e.k = a.k WHERE e.k IS NULL OPTION (RECOMPILE, USE HINT ('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160'))")]
    [InlineData("SELECT DISTINCT a.k FROM dbo.W16A a LEFT JOIN dbo.W16E e ON e.k = a.k WHERE e.k IS NULL OPTION (RECOMPILE, USE HINT ('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'))")]
    [InlineData("SELECT DISTINCT a.j FROM dbo.W16A a LEFT JOIN dbo.W16E e ON e.k = a.k WHERE e.k IS NULL OPTION (RECOMPILE, USE HINT ('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'))")]
    [InlineData("SELECT DISTINCT a.k, a.j FROM dbo.W16A a LEFT JOIN dbo.W16E e ON e.k = a.k WHERE e.k IS NULL OPTION (RECOMPILE, USE HINT ('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'))")]
    [InlineData("SELECT b.x, b.y FROM dbo.W16L a LEFT JOIN dbo.W16R b ON a.x = b.x WHERE b.x IS NULL GROUP BY b.x, b.y OPTION (RECOMPILE, USE HINT ('FORCE_DEFAULT_CARDINALITY_ESTIMATION', 'QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160'))")]
    [InlineData("SELECT b.y FROM dbo.W16L a LEFT JOIN dbo.W16R b ON a.x = b.x WHERE b.x IS NULL GROUP BY b.y OPTION (RECOMPILE, USE HINT ('FORCE_DEFAULT_CARDINALITY_ESTIMATION', 'QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160'))")]
    public Task GroupingOverAFilteredOuterJoinMatchesServer(string sql) => MatchesServer(sql);

    private async Task MatchesServer(string sql)
    {
        var connStr = JoinDistinctFixture.Options.BuildConnectionString(fixture.DatabaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql};");
        var script = (TSqlScript)SqlScriptParser.ParseText("j.sql", $"{sql};").Fragment!;
        var stmt = Assert.IsType<SelectStatement>(script.Batches[0].Statements[0]);
        var ours = JoinEstimateParityOracleTests.OurJoinRows($"{sql};", catalog, CardinalityModelOptions.From(catalog, stmt.OptimizerHints));
        Assert.True(
            ours >= (server * (1.0 - ShowplanRelativePrecision)) - 1e-6 && ours <= (server * (1.0 + ShowplanRelativePrecision)) + 1e-6,
            $"{sql} server={server} ours={ours}");
    }
}
