using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Parsing;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

public sealed class JoinEstimateDatabase : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public string Name { get; } = $"{nameof(JoinEstimateParityOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(Name);
        await new ScriptDeployer(Options).DeployAsync(JoinEstimateParityOracleTests.Script, Name);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(Name);
}

[Trait("Category", "Oracle")]
public sealed class JoinEstimateParityOracleTests(JoinEstimateDatabase database) : IClassFixture<JoinEstimateDatabase>
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = database.Name;
    internal const string Script = """
        ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;
        ALTER DATABASE CURRENT SET AUTO_CREATE_STATISTICS OFF;
        GO
        CREATE TABLE dbo.GrowA (K INT NOT NULL, J INT NOT NULL);
        CREATE TABLE dbo.GrowB (K INT NOT NULL, J INT NOT NULL);
        CREATE TABLE dbo.ShrinkA (K INT NOT NULL);
        CREATE TABLE dbo.ShrinkB (K INT NOT NULL);
        CREATE TABLE dbo.MixA (K INT NOT NULL);
        CREATE TABLE dbo.MixB (K INT NOT NULL);
        CREATE TABLE dbo.NullA (K INT NULL);
        CREATE TABLE dbo.NullB (K INT NULL);
        CREATE TABLE dbo.GuessA (X INT NOT NULL, Z INT NOT NULL);
        CREATE TABLE dbo.GuessB (X INT NOT NULL, Z INT NOT NULL);
        CREATE TABLE dbo.IneqA (X INT NOT NULL, Z INT NOT NULL);
        CREATE TABLE dbo.IneqB (X INT NOT NULL, Z INT NOT NULL);
        CREATE TABLE dbo.WideA (X INT NOT NULL);
        CREATE TABLE dbo.WideB (X INT NOT NULL);
        CREATE TABLE dbo.TinyA (X INT NOT NULL, Z INT NOT NULL);
        CREATE TABLE dbo.TinyB (X INT NOT NULL, Z INT NOT NULL);
        CREATE TABLE dbo.SkewA (Id INT NOT NULL, K INT NOT NULL);
        CREATE TABLE dbo.SkewB (Id INT NOT NULL, K INT NOT NULL);
        CREATE TABLE dbo.SkewKey (Id INT NOT NULL, K INT NOT NULL CONSTRAINT UQ_SkewKey UNIQUE);
        CREATE TABLE dbo.NearDim (Id INT NOT NULL, K INT NOT NULL, Z INT NOT NULL);
        CREATE TABLE dbo.NearFact (Id INT NOT NULL, K INT NOT NULL);
        CREATE TABLE dbo.TA (Id INT NOT NULL, D DATE NOT NULL, M DECIMAL(9,2) NOT NULL, S VARCHAR(12) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, G BIGINT NOT NULL);
        CREATE TABLE dbo.TB (Id INT NOT NULL, D DATE NOT NULL, M DECIMAL(9,2) NOT NULL, S VARCHAR(12) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, G BIGINT NOT NULL);
        CREATE TABLE dbo.FA (Id INT NOT NULL, K INT NOT NULL, N INT NULL);
        CREATE TABLE dbo.FB (Id INT NOT NULL, K INT NOT NULL, N INT NULL);
        CREATE TABLE dbo.FC (Id INT NOT NULL, K INT NOT NULL);
        GO
        WITH N AS (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.FA SELECT n, n % 800, CASE WHEN n % 10 = 0 THEN NULL ELSE n % 700 END FROM N;
        WITH N AS (SELECT TOP (6000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.FB SELECT n, n % 1000, CASE WHEN n % 20 = 0 THEN NULL ELSE n % 900 END FROM N;
        WITH N AS (SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.FC SELECT n, n % 400 FROM N;
        CREATE STATISTICS S_FA_K ON dbo.FA (K) WITH FULLSCAN;
        CREATE STATISTICS S_FB_K ON dbo.FB (K) WITH FULLSCAN;
        CREATE STATISTICS S_FC_K ON dbo.FC (K) WITH FULLSCAN;
        CREATE STATISTICS S_FA_N ON dbo.FA (N) WITH FULLSCAN;
        CREATE STATISTICS S_FB_N ON dbo.FB (N) WITH FULLSCAN;
        GO
        WITH N AS (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.SkewA SELECT n, CASE WHEN n <= 3000 THEN 1 ELSE n END FROM N;
        WITH N AS (SELECT TOP (8000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.SkewB SELECT n, CASE WHEN n <= 500 THEN 1 ELSE n END FROM N;
        WITH N AS (SELECT TOP (8000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.SkewKey SELECT n, n FROM N;
        WITH N AS (SELECT TOP (1001) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.NearDim SELECT n, CASE WHEN n = 1001 THEN 1 ELSE n END, n % 10 FROM N;
        WITH N AS (SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.NearFact SELECT n, n % 500 + 1 FROM N;
        GO
        CREATE STATISTICS S_SkewA_K ON dbo.SkewA (K) WITH FULLSCAN;
        CREATE STATISTICS S_SkewB_K ON dbo.SkewB (K) WITH FULLSCAN;
        UPDATE STATISTICS dbo.SkewKey WITH FULLSCAN;
        CREATE STATISTICS S_NearDim_K ON dbo.NearDim (K) WITH FULLSCAN;
        CREATE STATISTICS S_NearDim_Z ON dbo.NearDim (Z) WITH FULLSCAN;
        CREATE STATISTICS S_NearFact_K ON dbo.NearFact (K) WITH FULLSCAN;
        WITH N AS (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.TA SELECT n, DATEADD(DAY, n % 700, '2020-01-01'), (n % 900) * 1.25, 'k' + RIGHT('0000' + CAST(n % 800 AS VARCHAR(5)), 4), n % 600 FROM N;
        CREATE STATISTICS S_TA_Id ON dbo.TA (Id) WITH FULLSCAN;
        CREATE STATISTICS S_TA_D ON dbo.TA (D) WITH FULLSCAN;
        CREATE STATISTICS S_TA_M ON dbo.TA (M) WITH FULLSCAN;
        CREATE STATISTICS S_TA_S ON dbo.TA (S) WITH FULLSCAN;
        CREATE STATISTICS S_TA_G ON dbo.TA (G) WITH FULLSCAN;
        WITH N AS (SELECT TOP (6000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.TB SELECT n, DATEADD(DAY, n % 500, '2020-03-01'), (n % 400) * 2.5, 'k' + RIGHT('0000' + CAST(n % 1000 AS VARCHAR(5)), 4), n % 1500 FROM N;
        CREATE STATISTICS S_TB_Id ON dbo.TB (Id) WITH FULLSCAN;
        CREATE STATISTICS S_TB_D ON dbo.TB (D) WITH FULLSCAN;
        CREATE STATISTICS S_TB_M ON dbo.TB (M) WITH FULLSCAN;
        CREATE STATISTICS S_TB_S ON dbo.TB (S) WITH FULLSCAN;
        CREATE STATISTICS S_TB_G ON dbo.TB (G) WITH FULLSCAN;
        GO
        WITH N AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.GrowA SELECT n % 100 + 1, n % 10 FROM N;
        WITH N AS (SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.GrowB SELECT 5000 + n % 50, n % 5 FROM N;
        WITH N AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.ShrinkA SELECT n FROM N;
        WITH N AS (SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.ShrinkB SELECT 5000 + n FROM N;
        WITH N AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.MixA SELECT n FROM N;
        WITH N AS (SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.MixB SELECT 5000 + n FROM N;
        WITH N AS (SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.NullA SELECT CASE WHEN n % 5 = 0 THEN NULL ELSE n % 300 END FROM N;
        WITH N AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.NullB SELECT CASE WHEN n % 10 = 0 THEN NULL ELSE n % 200 END FROM N;
        WITH N AS (SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.GuessA SELECT n % 300, n % 50 FROM N;
        WITH N AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.GuessB SELECT n % 200, n % 30 FROM N;
        WITH N AS (SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.IneqA SELECT n % 300, n % 50 FROM N;
        WITH N AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.IneqB SELECT n % 200, n % 30 FROM N;
        CREATE STATISTICS ST_IneqA ON dbo.IneqA (X) WITH FULLSCAN;
        CREATE STATISTICS ST_IneqB ON dbo.IneqB (X) WITH FULLSCAN;
        CREATE TABLE dbo.HjA (k INT NOT NULL, x INT NOT NULL);
        CREATE TABLE dbo.OsA (k INT NOT NULL, x INT NOT NULL, z INT NOT NULL);
        CREATE TABLE dbo.OsB (k INT NOT NULL, y INT NOT NULL, w INT NOT NULL);
        CREATE TABLE dbo.HjB (k INT NOT NULL, y INT NOT NULL);
        CREATE TABLE dbo.TyA (D DATE NOT NULL, M DECIMAL(10,2) NOT NULL, V VARCHAR(12) NOT NULL, N INT NULL, Z INT NOT NULL);
        CREATE TABLE dbo.TyB (D DATE NOT NULL, M DECIMAL(10,2) NOT NULL, V VARCHAR(12) NOT NULL, N INT NULL, Z INT NOT NULL);
        WITH N AS (SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.TyA SELECT DATEADD(DAY, n % 300, '2020-01-01'), n % 300, CONCAT('k', RIGHT(CONCAT('000', n % 300), 3)), CASE WHEN n % 20 = 0 THEN NULL ELSE n % 300 END, n % 50 FROM N;
        WITH N AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.TyB SELECT DATEADD(DAY, n % 200, '2020-01-01'), n % 200, CONCAT('k', RIGHT(CONCAT('000', n % 200), 3)), CASE WHEN n % 10 = 0 THEN NULL ELSE n % 200 END, n % 30 FROM N;
        CREATE STATISTICS ST_TyAD ON dbo.TyA (D) WITH FULLSCAN;
        CREATE STATISTICS ST_TyBD ON dbo.TyB (D) WITH FULLSCAN;
        CREATE STATISTICS ST_TyAM ON dbo.TyA (M) WITH FULLSCAN;
        CREATE STATISTICS ST_TyBM ON dbo.TyB (M) WITH FULLSCAN;
        CREATE STATISTICS ST_TyAV ON dbo.TyA (V) WITH FULLSCAN;
        CREATE STATISTICS ST_TyBV ON dbo.TyB (V) WITH FULLSCAN;
        CREATE STATISTICS ST_TyAN ON dbo.TyA (N) WITH FULLSCAN;
        CREATE STATISTICS ST_TyBN ON dbo.TyB (N) WITH FULLSCAN;
        WITH N AS (SELECT TOP (4000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.WideA SELECT n % 1000 FROM N;
        WITH N AS (SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.WideB SELECT n % 900 FROM N;
        CREATE STATISTICS ST_WideA ON dbo.WideA (X) WITH FULLSCAN;
        CREATE STATISTICS ST_WideB ON dbo.WideB (X) WITH FULLSCAN;
        INSERT dbo.TinyA SELECT TOP (5) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 1 FROM sys.all_objects;
        INSERT dbo.TinyB SELECT TOP (8) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 1 FROM sys.all_objects;
        GO
        CREATE STATISTICS ST_GrowA ON dbo.GrowA (K) WITH FULLSCAN;
        CREATE STATISTICS ST_GrowB ON dbo.GrowB (K) WITH FULLSCAN;
        CREATE STATISTICS ST_GrowAJ ON dbo.GrowA (J) WITH FULLSCAN;
        CREATE STATISTICS ST_GrowBJ ON dbo.GrowB (J) WITH FULLSCAN;
        CREATE STATISTICS ST_ShrinkA ON dbo.ShrinkA (K) WITH FULLSCAN;
        CREATE STATISTICS ST_ShrinkB ON dbo.ShrinkB (K) WITH FULLSCAN;
        CREATE STATISTICS ST_MixA ON dbo.MixA (K) WITH FULLSCAN;
        CREATE STATISTICS ST_MixB ON dbo.MixB (K) WITH FULLSCAN;
        CREATE STATISTICS ST_NullA ON dbo.NullA (K) WITH FULLSCAN;
        CREATE STATISTICS ST_NullB ON dbo.NullB (K) WITH FULLSCAN;
        GO
        WITH N AS (SELECT TOP (300) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.GrowA SELECT 1000 + n, n % 10 FROM N;
        WITH N AS (SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.GrowB SELECT 5500 + n, n % 5 FROM N;
        DELETE TOP (400) FROM dbo.ShrinkA;
        DELETE TOP (100) FROM dbo.ShrinkB;
        DELETE TOP (500) FROM dbo.MixA;
        WITH N AS (SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.MixB SELECT 5500 + n FROM N;
        GO
        INSERT dbo.HjA (k, x)
        SELECT n, n % 7 FROM (SELECT TOP (100000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n
            FROM sys.all_columns p CROSS JOIN sys.all_columns q) AS s;
        INSERT dbo.HjB (k, y)
        SELECT n % 100, n % 11 FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n
            FROM sys.all_columns p CROSS JOIN sys.all_columns q) AS s;
        GO
        CREATE STATISTICS ST_HjAk ON dbo.HjA (k) WITH FULLSCAN;
        CREATE STATISTICS ST_HjAx ON dbo.HjA (x) WITH FULLSCAN;
        CREATE STATISTICS ST_HjBk ON dbo.HjB (k) WITH FULLSCAN;
        CREATE STATISTICS ST_HjBy ON dbo.HjB (y) WITH FULLSCAN;
        GO
        INSERT dbo.OsA (k, x, z)
        SELECT n, n % 7, n % 4 FROM (SELECT TOP (100000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n
            FROM sys.all_columns p CROSS JOIN sys.all_columns q) AS s;
        INSERT dbo.OsB (k, y, w)
        SELECT n % 100, n % 11, n % 5 FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n
            FROM sys.all_columns p CROSS JOIN sys.all_columns q) AS s;
        GO
        CREATE STATISTICS ST_OsAk ON dbo.OsA (k) WITH FULLSCAN;
        CREATE STATISTICS ST_OsAx ON dbo.OsA (x) WITH FULLSCAN;
        CREATE STATISTICS ST_OsAz ON dbo.OsA (z) WITH FULLSCAN;
        CREATE STATISTICS ST_OsBk ON dbo.OsB (k) WITH FULLSCAN;
        CREATE STATISTICS ST_OsBy ON dbo.OsB (y) WITH FULLSCAN;
        CREATE STATISTICS ST_OsBw ON dbo.OsB (w) WITH FULLSCAN;
        GO
        CREATE TABLE dbo.OjA (Id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, g INT NOT NULL);
        CREATE TABLE dbo.OjB (Id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL, g INT NOT NULL);
        CREATE TABLE dbo.OjC (Id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL);
        CREATE TABLE dbo.OjD (Id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL);
        GO
        INSERT dbo.OjA
        SELECT TOP (1000) CASE WHEN n <= 500 THEN 1 WHEN n <= 800 THEN 2 ELSE 3 END, n % 10
        FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns x CROSS JOIN sys.all_columns y) AS s ORDER BY n;
        INSERT dbo.OjB
        SELECT TOP (600) CASE WHEN n <= 400 THEN 1 ELSE 2 END, n % 10
        FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns x CROSS JOIN sys.all_columns y) AS s ORDER BY n;
        INSERT dbo.OjC
        SELECT TOP (60) CASE WHEN n <= 10 THEN 1 WHEN n <= 30 THEN 2 ELSE 3 END
        FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns x CROSS JOIN sys.all_columns y) AS s ORDER BY n;
        INSERT dbo.OjD
        SELECT TOP (550) CASE WHEN n <= 50 THEN 2 ELSE 4 END
        FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns x CROSS JOIN sys.all_columns y) AS s ORDER BY n;
        GO
        CREATE STATISTICS ST_OjA ON dbo.OjA (k) WITH FULLSCAN;
        CREATE STATISTICS ST_OjB ON dbo.OjB (k) WITH FULLSCAN;
        CREATE STATISTICS ST_OjC ON dbo.OjC (k) WITH FULLSCAN;
        CREATE STATISTICS ST_OjD ON dbo.OjD (k) WITH FULLSCAN;
        CREATE STATISTICS ST_OjAg ON dbo.OjA (g) WITH FULLSCAN;
        CREATE STATISTICS ST_OjBg ON dbo.OjB (g) WITH FULLSCAN;
        GO
        CREATE TABLE dbo.RcA (k INT NOT NULL, x INT NOT NULL, z INT NOT NULL, v INT NOT NULL);
        CREATE TABLE dbo.RcB (k INT NOT NULL, y INT NOT NULL, w INT NOT NULL, v INT NOT NULL);
        GO
        INSERT dbo.RcA (k, x, z, v)
        SELECT n, n % 7, n % 4, n % 1000 FROM (SELECT TOP (100000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n
            FROM sys.all_columns p CROSS JOIN sys.all_columns q) AS s;
        INSERT dbo.RcB (k, y, w, v)
        SELECT n % 100, n % 11, n % 5, n % 1000 FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n
            FROM sys.all_columns p CROSS JOIN sys.all_columns q) AS s;
        GO
        CREATE STATISTICS sk ON dbo.RcA (k) WITH FULLSCAN;
        CREATE STATISTICS sx ON dbo.RcA (x) WITH FULLSCAN;
        CREATE STATISTICS sz ON dbo.RcA (z) WITH FULLSCAN;
        CREATE STATISTICS sv ON dbo.RcA (v) WITH FULLSCAN;
        CREATE STATISTICS sk ON dbo.RcB (k) WITH FULLSCAN;
        CREATE STATISTICS sy ON dbo.RcB (y) WITH FULLSCAN;
        CREATE STATISTICS sw ON dbo.RcB (w) WITH FULLSCAN;
        CREATE STATISTICS sv ON dbo.RcB (v) WITH FULLSCAN;
        GO
        """;

    [Theory]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GrowA a INNER JOIN dbo.GrowB b ON a.K = b.K")]
    [InlineData(160, "SELECT 1 AS c FROM dbo.GrowA a INNER JOIN dbo.GrowB b ON a.K = b.K")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GrowA a WHERE EXISTS (SELECT 1 FROM dbo.GrowB b WHERE b.K = a.K)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GrowB b WHERE EXISTS (SELECT 1 FROM dbo.GrowA a WHERE a.K = b.K)")]
    [InlineData(160, "SELECT 1 AS c FROM dbo.GrowA a WHERE EXISTS (SELECT 1 FROM dbo.GrowB b WHERE b.K = a.K)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GrowA a WHERE NOT EXISTS (SELECT 1 FROM dbo.GrowB b WHERE b.K = a.K)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GrowB b WHERE NOT EXISTS (SELECT 1 FROM dbo.GrowA a WHERE a.K = b.K)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.ShrinkA a INNER JOIN dbo.ShrinkB b ON a.K = b.K")]
    [InlineData(160, "SELECT 1 AS c FROM dbo.ShrinkA a INNER JOIN dbo.ShrinkB b ON a.K = b.K")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.ShrinkA a WHERE EXISTS (SELECT 1 FROM dbo.ShrinkB b WHERE b.K = a.K)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.MixA a INNER JOIN dbo.MixB b ON a.K = b.K")]
    [InlineData(160, "SELECT 1 AS c FROM dbo.MixA a INNER JOIN dbo.MixB b ON a.K = b.K")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.NullA a INNER JOIN dbo.NullB b ON a.K = b.K")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.NullA a WHERE EXISTS (SELECT 1 FROM dbo.NullB b WHERE b.K = a.K)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GuessA a INNER JOIN dbo.GuessB b ON a.X + b.X = 5")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GuessA a INNER JOIN dbo.GuessB b ON a.X = b.X + a.Z")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GuessA a INNER JOIN dbo.GuessB b ON a.X + b.X < 5")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GuessA a INNER JOIN dbo.GuessB b ON a.X + b.X <> 5")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GuessA a LEFT JOIN dbo.GuessB b ON a.X + b.X = 5")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GuessA a RIGHT JOIN dbo.GuessB b ON a.X + b.X = 5")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GuessA a WHERE EXISTS (SELECT 1 FROM dbo.GuessB b WHERE a.X + b.X = 5)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GuessB b WHERE EXISTS (SELECT 1 FROM dbo.GuessA a WHERE a.X + b.X < 5)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GuessA a WHERE NOT EXISTS (SELECT 1 FROM dbo.GuessB b WHERE a.X + b.X = 5)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GuessB b WHERE NOT EXISTS (SELECT 1 FROM dbo.GuessA a WHERE a.X + b.X = 5)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GuessA a WHERE NOT EXISTS (SELECT 1 FROM dbo.GuessB b WHERE a.X + b.X < 5)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GuessA a WHERE NOT EXISTS (SELECT 1 FROM dbo.GuessB b WHERE a.X + b.X <> 5)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GuessA a WHERE NOT EXISTS (SELECT 1 FROM dbo.GuessB b WHERE a.X + b.X >= 5)")]
    [InlineData(130, "SELECT 1 AS c FROM dbo.GuessA a WHERE NOT EXISTS (SELECT 1 FROM dbo.GuessB b WHERE a.X + b.X = 5)")]
    [InlineData(130, "SELECT 1 AS c FROM dbo.GuessA a WHERE NOT EXISTS (SELECT 1 FROM dbo.GuessB b WHERE a.X + b.X < 5)")]
    [InlineData(130, "SELECT 1 AS c FROM dbo.GuessA a WHERE EXISTS (SELECT 1 FROM dbo.GuessB b WHERE a.X + b.X = 5)")]
    [InlineData(130, "SELECT 1 AS c FROM dbo.GuessA a INNER JOIN dbo.GuessB b ON a.X + b.X < 5")]
    [InlineData(120, "SELECT 1 AS c FROM dbo.GuessA a INNER JOIN dbo.GuessB b ON a.X + b.X = 5")]
    [InlineData(120, "SELECT 1 AS c FROM dbo.GuessA a INNER JOIN dbo.GuessB b ON a.X + b.X < 5")]
    [InlineData(120, "SELECT 1 AS c FROM dbo.GuessA a LEFT JOIN dbo.GuessB b ON a.X + b.X <> 5")]
    [InlineData(120, "SELECT 1 AS c FROM dbo.GuessA a WHERE EXISTS (SELECT 1 FROM dbo.GuessB b WHERE a.X + b.X = 5)")]
    [InlineData(120, "SELECT 1 AS c FROM dbo.GuessA a WHERE EXISTS (SELECT 1 FROM dbo.GuessB b WHERE a.X + b.X < 5)")]
    [InlineData(120, "SELECT 1 AS c FROM dbo.GuessA a WHERE NOT EXISTS (SELECT 1 FROM dbo.GuessB b WHERE a.X + b.X = 5)")]
    [InlineData(120, "SELECT 1 AS c FROM dbo.GuessA a WHERE NOT EXISTS (SELECT 1 FROM dbo.GuessB b WHERE a.X + b.X < 5)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.TinyA a INNER JOIN dbo.TinyB b ON a.X + b.X = 5")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.TinyA a LEFT JOIN dbo.TinyB b ON a.X + b.X = 5")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.TinyA a WHERE EXISTS (SELECT 1 FROM dbo.TinyB b WHERE a.X + b.X = 5)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GuessA a INNER JOIN dbo.GuessB b ON a.X + b.X = a.Z")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GuessA a WHERE NOT EXISTS (SELECT 1 FROM dbo.GuessB b WHERE a.X + b.X = a.Z)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GuessA a WHERE EXISTS (SELECT 1 FROM dbo.GuessB b WHERE a.X + a.Z + b.X + b.Z = 7)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GuessA a INNER JOIN dbo.GuessB b ON a.X + a.Z + b.X + b.Z = 7")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GuessA a INNER JOIN dbo.TinyA t ON a.Z = t.Z WHERE EXISTS (SELECT 1 FROM dbo.GuessB b INNER JOIN dbo.TinyB u ON b.Z = u.Z WHERE a.X + t.X + b.X + u.X = 7)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GuessA a INNER JOIN dbo.TinyA t ON a.Z = t.Z WHERE EXISTS (SELECT 1 FROM dbo.GuessB b INNER JOIN dbo.TinyB u ON b.Z = u.Z WHERE a.X + t.X + b.X = 7)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.GuessA a INNER JOIN dbo.TinyA t ON a.Z = t.Z WHERE NOT EXISTS (SELECT 1 FROM dbo.GuessB b INNER JOIN dbo.TinyB u ON b.Z = u.Z WHERE a.X + t.X + b.X = 7)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.HjA a INNER JOIN dbo.HjB b ON a.k = b.k")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.HjA a INNER JOIN dbo.HjB b ON a.k = b.k AND a.x = b.y")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.HjA a LEFT OUTER JOIN dbo.HjB b ON a.k = b.k")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.HjA a LEFT OUTER JOIN dbo.HjB b ON a.k = b.k AND a.x = b.y")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.HjA a RIGHT OUTER JOIN dbo.HjB b ON a.k = b.k")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.HjA a RIGHT OUTER JOIN dbo.HjB b ON a.k = b.k AND a.x = b.y")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.HjA a FULL OUTER JOIN dbo.HjB b ON a.k = b.k")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.HjA a FULL OUTER JOIN dbo.HjB b ON a.k = b.k AND a.x = b.y")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.HjA a INNER JOIN dbo.HjB b ON a.k = b.k AND a.x < b.y")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.HjA a INNER JOIN dbo.HjB b ON a.k = b.k AND a.x <> b.y")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.HjA a LEFT OUTER JOIN dbo.HjB b ON a.k = b.k AND a.x < b.y")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.HjA a LEFT OUTER JOIN dbo.HjB b ON a.k = b.k AND a.x <> b.y")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.HjA a RIGHT OUTER JOIN dbo.HjB b ON a.k = b.k AND a.x < b.y")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.HjA a RIGHT OUTER JOIN dbo.HjB b ON a.k = b.k AND a.x <> b.y")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.HjA a FULL OUTER JOIN dbo.HjB b ON a.k = b.k AND a.x < b.y")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.HjA a FULL OUTER JOIN dbo.HjB b ON a.k = b.k AND a.x <> b.y")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.OsA a INNER JOIN dbo.OsB b ON a.k = b.k AND a.x < b.y AND a.z = 1")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.OsA a INNER JOIN dbo.OsB b ON a.k = b.k AND a.x < b.y AND b.w = 1")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.OsA a LEFT OUTER JOIN dbo.OsB b ON a.k = b.k AND a.x < b.y AND a.z = 1")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.OsA a LEFT OUTER JOIN dbo.OsB b ON a.k = b.k AND a.x < b.y AND b.w = 1")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.OsA a RIGHT OUTER JOIN dbo.OsB b ON a.k = b.k AND a.x < b.y AND a.z = 1")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.OsA a RIGHT OUTER JOIN dbo.OsB b ON a.k = b.k AND a.x < b.y AND b.w = 1")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.OsA a FULL OUTER JOIN dbo.OsB b ON a.k = b.k AND a.x < b.y AND a.z = 1")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.OsA a FULL OUTER JOIN dbo.OsB b ON a.k = b.k AND a.x < b.y AND b.w = 1")]
    public async Task JoinEstimateMatchesServer(int compatibilityLevel, string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var hinted = $"{sql} OPTION (RECOMPILE, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{compatibilityLevel}'));";
        var server = await ServerRowsAsync(connStr, hinted);
        var ours = OurJoinRows(sql, catalog, CardinalityModelOptions.New(compatibilityLevel));
        Assert.InRange(ours, server * 0.97 - 0.01, server * 1.03 + 0.01);
    }

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.GrowA a INNER JOIN dbo.GrowB b ON a.K = b.K")]
    [InlineData("SELECT 1 AS c FROM dbo.GrowA a WHERE EXISTS (SELECT 1 FROM dbo.GrowB b WHERE b.K = a.K)")]
    [InlineData("SELECT 1 AS c FROM dbo.GrowB b WHERE NOT EXISTS (SELECT 1 FROM dbo.GrowA a WHERE a.K = b.K)")]
    [InlineData("SELECT 1 AS c FROM dbo.MixA a INNER JOIN dbo.MixB b ON a.K = b.K")]
    public async Task HintedLatestLevelEstimateMatchesServerOfAnyVersion(string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var hinted = $"{sql} OPTION (RECOMPILE, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'));";
        var server = await ServerRowsAsync(connStr, hinted);
        var script = (TSqlScript)SqlScriptParser.ParseText("j.sql", hinted).Fragment!;
        var stmt = Assert.IsType<SelectStatement>(script.Batches[0].Statements[0]);
        var ours = OurJoinRows(hinted, catalog, CardinalityModelOptions.From(catalog, stmt.OptimizerHints));
        Assert.InRange(ours, server * 0.97 - 0.01, server * 1.03 + 0.01);
    }

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.HjA a INNER JOIN dbo.HjB b ON a.k = b.k")]
    [InlineData("SELECT 1 AS c FROM dbo.HjA a INNER JOIN dbo.HjB b ON a.k = b.k AND a.x = b.y")]
    [InlineData("SELECT 1 AS c FROM dbo.HjA a LEFT OUTER JOIN dbo.HjB b ON a.k = b.k")]
    [InlineData("SELECT 1 AS c FROM dbo.HjA a LEFT OUTER JOIN dbo.HjB b ON a.k = b.k AND a.x = b.y")]
    [InlineData("SELECT 1 AS c FROM dbo.HjA a RIGHT OUTER JOIN dbo.HjB b ON a.k = b.k")]
    [InlineData("SELECT 1 AS c FROM dbo.HjA a FULL OUTER JOIN dbo.HjB b ON a.k = b.k")]
    [InlineData("SELECT 1 AS c FROM dbo.HjA a FULL OUTER JOIN dbo.HjB b ON a.k = b.k AND a.x = b.y")]
    [InlineData("SELECT 1 AS c FROM dbo.HjA a RIGHT OUTER JOIN dbo.HjB b ON a.k = b.k AND a.x = b.y")]
    [InlineData("SELECT 1 AS c FROM dbo.OsA a LEFT OUTER JOIN dbo.OsB b ON a.k = b.k AND a.z = 1")]
    [InlineData("SELECT 1 AS c FROM dbo.OsA a LEFT OUTER JOIN dbo.OsB b ON a.k = b.k AND b.w = 1")]
    [InlineData("SELECT 1 AS c FROM dbo.OsA a RIGHT OUTER JOIN dbo.OsB b ON a.k = b.k AND b.w = 1")]
    [InlineData("SELECT 1 AS c FROM dbo.OsA a RIGHT OUTER JOIN dbo.OsB b ON a.k = b.k AND a.z = 1")]
    [InlineData("SELECT 1 AS c FROM dbo.OsA a FULL OUTER JOIN dbo.OsB b ON a.k = b.k AND a.z = 1")]
    [InlineData("SELECT 1 AS c FROM dbo.OsA a FULL OUTER JOIN dbo.OsB b ON a.k = b.k AND b.w = 1")]
    [InlineData("SELECT 1 AS c FROM dbo.OsA a FULL OUTER JOIN dbo.OsB b ON a.k = b.k AND a.z = 1 AND b.w = 1")]
    [InlineData("SELECT 1 AS c FROM dbo.OsA a INNER JOIN dbo.OsB b ON a.k = b.k AND a.x = b.y AND a.z = b.w")]
    [InlineData("SELECT 1 AS c FROM dbo.OsA a LEFT OUTER JOIN dbo.OsB b ON a.k = b.k AND a.x = b.y AND a.z = b.w")]
    [InlineData("SELECT 1 AS c FROM dbo.OsA a RIGHT OUTER JOIN dbo.OsB b ON a.k = b.k AND a.x = b.y AND a.z = b.w")]
    [InlineData("SELECT 1 AS c FROM dbo.OsA a FULL OUTER JOIN dbo.OsB b ON a.k = b.k AND a.x = b.y AND a.z = b.w")]
    public async Task ForcedLegacyJoinEstimateMatchesServer(string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'));");
        var ours = OurJoinRows(sql, catalog, CardinalityModelOptions.Legacy(170));
        Assert.InRange(ours, server * 0.97 - 0.01, server * 1.03 + 0.01);
    }

    [Theory]
    [InlineData(110, "SELECT 1 AS c FROM dbo.GuessA a WHERE EXISTS (SELECT 1 FROM dbo.GuessB b WHERE a.X + b.X < 5)")]
    [InlineData(110, "SELECT 1 AS c FROM dbo.GuessA a WHERE NOT EXISTS (SELECT 1 FROM dbo.GuessB b WHERE a.X + b.X < 5)")]
    [InlineData(110, "SELECT 1 AS c FROM dbo.GuessA a INNER JOIN dbo.GuessB b ON a.X + b.X < 5")]
    [InlineData(110, "SELECT 1 AS c FROM dbo.GuessB b WHERE EXISTS (SELECT 1 FROM dbo.GuessA a WHERE a.X + b.X < 5)")]
    [InlineData(110, "SELECT 1 AS c FROM dbo.GuessB b WHERE b.Z < 5 AND NOT EXISTS (SELECT 1 FROM dbo.GuessA a WHERE a.X + b.X >= 5)")]
    [InlineData(110, "SELECT 1 AS c FROM dbo.GuessB b INNER JOIN dbo.GuessA a ON a.X + b.X > 5 WHERE b.Z < 5")]
    public async Task LegacyGuessJoinEstimateMatchesServer(int compatibilityLevel, string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var hinted = $"{sql} OPTION (RECOMPILE, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{compatibilityLevel}'));";
        var server = await ServerRowsAsync(connStr, hinted);
        var ours = OurJoinRows(sql, catalog, CardinalityModelOptions.Legacy(compatibilityLevel));
        Assert.InRange(ours, server * 0.97 - 0.01, server * 1.03 + 0.01);
    }

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.GuessA a WHERE EXISTS (SELECT 1 FROM dbo.GuessB b WHERE a.X + b.X = 5)", 405.36)]
    [InlineData("SELECT 1 AS c FROM dbo.GuessA a WHERE NOT EXISTS (SELECT 1 FROM dbo.GuessB b WHERE a.X + b.X = 5)", 2594.64)]
    [InlineData("SELECT 1 AS c FROM dbo.GuessA a INNER JOIN dbo.GuessB b ON a.X + b.X = 5", 72084.3)]
    [InlineData("SELECT 1 AS c FROM dbo.GuessB b WHERE EXISTS (SELECT 1 FROM dbo.GuessA a WHERE a.X + b.X = 5)", 177.828)]
    public async Task LegacyExpressionEqualityGuessIsDeclined(string sql, double recordedServerRows)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_110'));");
        Assert.InRange(server, recordedServerRows * 0.99, recordedServerRows * 1.01);
        var declined = Assert.Throws<InvalidOperationException>(() => OurJoinRows(sql, catalog, CardinalityModelOptions.Legacy(110)));
        Assert.Contains("legacy estimator", declined.Message);
    }

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.Z < 10 AND b.Z < 5", false)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.Z < 10 AND b.Z < 5", true)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE a.Z < 10 AND EXISTS (SELECT 1 FROM dbo.IneqB b WHERE b.Z < 5 AND a.X = b.X)", true)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE a.Z < 10 AND NOT EXISTS (SELECT 1 FROM dbo.IneqB b WHERE b.Z < 5 AND a.X = b.X)", true)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a LEFT JOIN dbo.IneqB b ON a.X = b.X AND b.Z < 5 WHERE a.Z < 10", true)]
    public async Task FilteredJoinEstimateMatchesServer(string sql, bool assumeJoinPredicateDependsOnFilters)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var hint = assumeJoinPredicateDependsOnFilters ? ", USE HINT('ASSUME_JOIN_PREDICATE_DEPENDS_ON_FILTERS')" : string.Empty;
        var server = await ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE{hint});");
        var model = CardinalityModelOptions.New(170) with { AssumeJoinPredicateDependsOnFilters = assumeJoinPredicateDependsOnFilters };
        var ours = OurJoinRows(sql, catalog, model);
        Assert.InRange(ours, server * 0.97 - 0.01, server * 1.03 + 0.01);
    }

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE a.Z < 10 AND EXISTS (SELECT 1 FROM dbo.IneqB b WHERE b.Z < 5 AND a.X = b.X)", false)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE a.Z < 10 AND NOT EXISTS (SELECT 1 FROM dbo.IneqB b WHERE b.Z < 5 AND a.X = b.X)", false)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a LEFT JOIN dbo.IneqB b ON a.X = b.X AND b.Z < 5 WHERE a.Z < 10", false)]
    public async Task FilteredNonInnerJoinEstimateMatchesServer(string sql, bool assumeJoinPredicateDependsOnFilters)
    {
        await AssertFilteredJoinMatchesServer(sql, assumeJoinPredicateDependsOnFilters);
    }

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X < 100 AND b.X < 100 AND b.Z < 5", true)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X < 100 AND b.X < 100 AND b.Z < 5", false)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X >= 50 AND a.X < 300", true)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X < 20 AND b.X < 20 AND b.Z < 5", true)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X < 10 AND b.X < 10 AND b.Z < 2", true)]
    [InlineData("SELECT 1 AS c FROM dbo.WideA a INNER JOIN dbo.WideB b ON a.X = b.X WHERE a.X < 503", true)]
    [InlineData("SELECT 1 AS c FROM dbo.WideA a INNER JOIN dbo.WideB b ON a.X = b.X WHERE a.X > 247", true)]
    [InlineData("SELECT 1 AS c FROM dbo.WideA a INNER JOIN dbo.WideB b ON a.X = b.X WHERE a.X >= 113", true)]
    [InlineData("SELECT 1 AS c FROM dbo.WideA a INNER JOIN dbo.WideB b ON a.X = b.X WHERE a.X <= 677", true)]
    [InlineData("SELECT 1 AS c FROM dbo.WideA a INNER JOIN dbo.WideB b ON a.X = b.X WHERE a.X < 2", true)]
    [InlineData("SELECT 1 AS c FROM dbo.WideA a INNER JOIN dbo.WideB b ON a.X = b.X WHERE a.X < 6", true)]
    [InlineData("SELECT 1 AS c FROM dbo.WideA a INNER JOIN dbo.WideB b ON a.X = b.X WHERE a.X > 896", true)]
    [InlineData("SELECT 1 AS c FROM dbo.WideA a INNER JOIN dbo.WideB b ON a.X = b.X WHERE a.X > 880", true)]
    public async Task FilteredJoinOnConstrainedJoinColumnEstimateMatchesServer(string sql, bool assumeJoinPredicateDependsOnFilters)
    {
        await AssertFilteredJoinMatchesServer(sql, assumeJoinPredicateDependsOnFilters);
    }

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE a.X = a.Z")]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE a.Z = a.X")]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE a.X <> a.Z")]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE a.X < a.Z")]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE a.X >= a.Z")]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE a.X = a.Z AND a.Z < 10")]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE a.X = a.Z AND a.X = a.Z + 0")]
    [InlineData("SELECT 1 AS c FROM dbo.WideA a WHERE a.X = a.X + 1")]
    public async Task SingleTableColumnToColumnEstimateMatchesServer(string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE);");
        var ours = OurJoinRows(sql, catalog, CardinalityModelOptions.New(170));
        Assert.InRange(ours, server * 0.97 - 0.01, server * 1.03 + 0.01);
    }

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.WideA a WHERE a.X >= 113 AND a.X <= 677")]
    [InlineData("SELECT 1 AS c FROM dbo.WideA a WHERE a.X > 113 AND a.X < 677")]
    [InlineData("SELECT 1 AS c FROM dbo.WideA a WHERE a.X >= 113 AND a.X < 677")]
    [InlineData("SELECT 1 AS c FROM dbo.WideA a WHERE a.X > 113 AND a.X <= 677")]
    [InlineData("SELECT 1 AS c FROM dbo.WideA a WHERE a.X BETWEEN 113 AND 677")]
    [InlineData("SELECT 1 AS c FROM dbo.WideA a WHERE a.X > 100 AND a.X > 200 AND a.X < 900")]
    [InlineData("SELECT 1 AS c FROM dbo.WideA a WHERE 113 <= a.X AND a.X <= 677")]
    [InlineData("SELECT 1 AS c FROM dbo.WideA a WHERE a.X >= 5 AND a.X <= 6")]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE a.X >= 50 AND a.X < 200 AND a.Z < 10")]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE a.X >= 50 AND a.X < 200")]
    public async Task SingleTableTwoSidedRangeEstimateMatchesServer(string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE);");
        var ours = OurJoinRows(sql, catalog, CardinalityModelOptions.New(170));
        Assert.InRange(ours, server * 0.97 - 0.01, server * 1.03 + 0.01);
    }

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X < 100 AND b.Z < 5", true)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X < 100 AND b.Z < 5", false)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X > 100 AND b.Z < 5", true)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X < 20 AND b.Z < 5", true)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X <= 50 AND b.Z < 5", false)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X > 300 AND b.Z < 5", true)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X < 20 AND b.X < 50 AND b.Z < 5", true)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X < 50 AND b.X < 20 AND b.Z < 5", false)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X >= 10 AND a.X < 50 AND b.X < 30 AND b.Z < 5", true)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X < 100 AND b.X > 50 AND b.Z < 5", true)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X < 100 AND b.X > 50 AND a.Z < 5", true)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqB b INNER JOIN dbo.IneqA a ON a.X = b.X WHERE a.X < 100 AND b.Z < 5", true)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X = 5 AND b.Z < 5", true)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE a.X < 100 AND EXISTS (SELECT 1 FROM dbo.IneqB b WHERE a.X = b.X AND b.Z < 5)", true)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE a.X < 100 AND EXISTS (SELECT 1 FROM dbo.IneqB b WHERE a.X = b.X AND b.Z < 5)", false)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE a.Z < 5 AND NOT EXISTS (SELECT 1 FROM dbo.IneqB b WHERE a.X = b.X AND b.Z < 5) AND a.X < 100", true)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a LEFT JOIN dbo.IneqB b ON a.X = b.X AND b.Z < 5 WHERE a.X < 100", true)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a LEFT JOIN dbo.IneqB b ON a.X = b.X AND b.Z < 5 WHERE a.X < 100", false)]
    public async Task FilteredJoinWithRangeImpliedOnOtherSideMatchesServer(string sql, bool assumeJoinPredicateDependsOnFilters)
    {
        await AssertFilteredJoinMatchesServer(sql, assumeJoinPredicateDependsOnFilters);
    }

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a INNER JOIN dbo.TyB b ON a.D = b.D WHERE a.D < '2020-04-01' AND b.Z < 5")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a WHERE EXISTS (SELECT 1 FROM dbo.TyB b WHERE a.D = b.D AND b.Z < 5) AND a.D < '2020-04-01'")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a LEFT JOIN dbo.TyB b ON a.D = b.D AND b.Z < 5 WHERE a.D < '2020-04-01'")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a INNER JOIN dbo.TyB b ON a.D = b.D WHERE a.D >= '2020-06-01' AND b.Z < 5")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a WHERE EXISTS (SELECT 1 FROM dbo.TyB b WHERE a.D = b.D AND b.Z < 5) AND a.D >= '2020-06-01'")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a LEFT JOIN dbo.TyB b ON a.D = b.D AND b.Z < 5 WHERE a.D >= '2020-06-01'")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a INNER JOIN dbo.TyB b ON a.D = b.D WHERE a.D BETWEEN '2020-02-01' AND '2020-05-01' AND b.D < '2020-04-01' AND b.Z < 5")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a LEFT JOIN dbo.TyB b ON a.D = b.D AND b.Z < 5 WHERE a.D BETWEEN '2020-02-01' AND '2020-05-01' AND b.D < '2020-04-01'")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a INNER JOIN dbo.TyB b ON a.M = b.M WHERE a.M < 100 AND b.Z < 5")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a WHERE EXISTS (SELECT 1 FROM dbo.TyB b WHERE a.M = b.M AND b.Z < 5) AND a.M < 100")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a LEFT JOIN dbo.TyB b ON a.M = b.M AND b.Z < 5 WHERE a.M < 100")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a INNER JOIN dbo.TyB b ON a.M = b.M WHERE a.M >= 50 AND a.M < 150 AND b.Z < 5")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a WHERE EXISTS (SELECT 1 FROM dbo.TyB b WHERE a.M = b.M AND b.Z < 5) AND a.M >= 50 AND a.M < 150")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a LEFT JOIN dbo.TyB b ON a.M = b.M AND b.Z < 5 WHERE a.M >= 50 AND a.M < 150")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a INNER JOIN dbo.TyB b ON a.M = b.M WHERE a.M < 100 AND b.M < 50 AND b.Z < 5")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a LEFT JOIN dbo.TyB b ON a.M = b.M AND b.Z < 5 WHERE a.M < 100 AND b.M < 50")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a INNER JOIN dbo.TyB b ON a.V = b.V WHERE a.V < 'k100' AND b.Z < 5")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a WHERE EXISTS (SELECT 1 FROM dbo.TyB b WHERE a.V = b.V AND b.Z < 5) AND a.V < 'k100'")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a LEFT JOIN dbo.TyB b ON a.V = b.V AND b.Z < 5 WHERE a.V < 'k100'")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a INNER JOIN dbo.TyB b ON a.V = b.V WHERE a.V >= 'k050' AND a.V < 'k150' AND b.Z < 5")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a WHERE EXISTS (SELECT 1 FROM dbo.TyB b WHERE a.V = b.V AND b.Z < 5) AND a.V >= 'k050' AND a.V < 'k150'")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a LEFT JOIN dbo.TyB b ON a.V = b.V AND b.Z < 5 WHERE a.V >= 'k050' AND a.V < 'k150'")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a INNER JOIN dbo.TyB b ON a.N = b.N WHERE a.N < 100 AND b.Z < 5")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a WHERE EXISTS (SELECT 1 FROM dbo.TyB b WHERE a.N = b.N AND b.Z < 5) AND a.N < 100")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a LEFT JOIN dbo.TyB b ON a.N = b.N AND b.Z < 5 WHERE a.N < 100")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a INNER JOIN dbo.TyB b ON a.N = b.N WHERE a.N IS NULL AND b.Z < 5")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a WHERE EXISTS (SELECT 1 FROM dbo.TyB b WHERE a.N = b.N AND b.Z < 5) AND a.N IS NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a LEFT JOIN dbo.TyB b ON a.N = b.N AND b.Z < 5 WHERE a.N IS NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a INNER JOIN dbo.TyB b ON a.N = b.N WHERE a.N IS NOT NULL AND b.Z < 5")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a WHERE EXISTS (SELECT 1 FROM dbo.TyB b WHERE a.N = b.N AND b.Z < 5) AND a.N IS NOT NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a LEFT JOIN dbo.TyB b ON a.N = b.N AND b.Z < 5 WHERE a.N IS NOT NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a INNER JOIN dbo.TyB b ON a.N = b.N WHERE a.N < 100 AND b.N > 20 AND b.Z < 5")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a LEFT JOIN dbo.TyB b ON a.N = b.N AND b.Z < 5 WHERE a.N < 100 AND b.N > 20")]
    public async Task FilteredJoinOnTypedJoinColumnMatchesServerOrDeclines(string sql)
    {
        try
        {
            await AssertFilteredJoinMatchesServer(sql, false);
        }
        catch (InvalidOperationException)
        {
        }
        catch (Xunit.Sdk.XunitException ex)
        {
            throw new InvalidDataException(sql + " :: " + ex.Message);
        }
    }

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a INNER JOIN dbo.TyB b ON a.N = b.N WHERE a.N IS NOT NULL AND b.Z < 5")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a WHERE EXISTS (SELECT 1 FROM dbo.TyB b WHERE a.N = b.N AND b.Z < 5) AND a.N IS NOT NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a INNER JOIN dbo.TyB b ON a.N = b.N WHERE b.N IS NOT NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.TyA a INNER JOIN dbo.TyB b ON a.N = b.N")]
    public async Task JoinWithNullRejectionOnJoinColumnMatchesServer(string sql) =>
        await AssertFilteredJoinMatchesServer(sql, false);

    [Theory]
    [InlineData("DECLARE @p INT = 100; SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X < @p AND b.Z < 5")]
    [InlineData("DECLARE @p INT = 100; SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X < @p")]
    [InlineData("DECLARE @p INT = 100; SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X < @p AND b.X < 50 AND b.Z < 5")]
    [InlineData("DECLARE @p INT = 100; SELECT 1 AS c FROM dbo.IneqA a WHERE a.X < @p AND EXISTS (SELECT 1 FROM dbo.IneqB b WHERE a.X = b.X AND b.Z < 5)")]
    public async Task FilteredJoinWithVariableBoundOnJoinColumnIsDeclined(string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE);");
        Assert.True(server > 0.0);
        var declined = Assert.Throws<InvalidOperationException>(() => OurJoinRows(sql, catalog, CardinalityModelOptions.New(170)));
        Assert.Contains("variable or parameter bound", declined.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X IN (5, 7, 150) AND b.Z < 5", true, 57.2)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X IN (5, 7, 150) AND b.Z < 5", false, 52.67)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE (a.X BETWEEN 3 AND 9 OR a.X BETWEEN 100 AND 120) AND b.Z < 5", true, 0.0)]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE (a.X BETWEEN 3 AND 9 OR a.X BETWEEN 100 AND 120) AND b.Z < 5", false, 0.0)]
    public async Task FilteredJoinOnMultiRangeJoinColumnMatchesServer(string sql, bool assumeJoinPredicateDependsOnFilters, double recordedServerRows)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var hint = assumeJoinPredicateDependsOnFilters ? ", USE HINT('ASSUME_JOIN_PREDICATE_DEPENDS_ON_FILTERS')" : string.Empty;
        var server = await ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE{hint});");
        if (recordedServerRows > 0.0)
        {
            Assert.InRange(server, recordedServerRows * 0.97, recordedServerRows * 1.03);
        }

        var model = CardinalityModelOptions.New(170) with { AssumeJoinPredicateDependsOnFilters = assumeJoinPredicateDependsOnFilters };
        var ours = OurJoinRows(sql, catalog, model);
        Assert.InRange(ours, server * 0.97 - 0.01, server * 1.03 + 0.01);
    }

    [Theory]
    [InlineData("FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X IN (5, 150) AND b.Z < 5")]
    [InlineData("FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X IN (1, 5, 40, 90, 150) AND b.Z < 5")]
    [InlineData("FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X IN (1, 2, 5, 7, 11, 20, 33, 40, 55, 60, 71, 80, 90, 101, 120, 130, 150, 170, 190, 250) AND b.Z < 5")]
    [InlineData("FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE (a.X BETWEEN 3 AND 20 OR a.X BETWEEN 10 AND 40) AND b.Z < 5")]
    [InlineData("FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE (a.X BETWEEN 3 AND 20 OR a.X BETWEEN 21 AND 40 OR a.X BETWEEN 100 AND 120) AND b.Z < 5")]
    [InlineData("FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE (a.X BETWEEN 3 AND 20 OR a.X BETWEEN 25 AND 40 OR a.X BETWEEN 100 AND 120 OR a.X BETWEEN 150 AND 170) AND b.Z < 5")]
    [InlineData("FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE (a.X BETWEEN 3 AND 20 OR a.X = 150) AND b.Z < 5")]
    [InlineData("FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X NOT IN (5, 7, 150) AND b.Z < 5")]
    [InlineData("FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X IN (5, 7, NULL) AND b.Z < 5")]
    [InlineData("FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X IN (5, 7, 150) AND b.X IN (7, 9, 150, 190)")]
    [InlineData("FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X = b.X WHERE a.X IN (5, 7, 150)")]
    [InlineData("FROM dbo.IneqA a WHERE a.X IN (5, 7, 150) AND EXISTS (SELECT 1 FROM dbo.IneqB b WHERE a.X = b.X AND b.Z < 5)")]
    [InlineData("FROM dbo.IneqA a WHERE a.X IN (5, 7, 150) AND NOT EXISTS (SELECT 1 FROM dbo.IneqB b WHERE a.X = b.X AND b.Z < 5)")]
    [InlineData("FROM dbo.IneqB b WHERE b.Z < 5 AND EXISTS (SELECT 1 FROM dbo.IneqA a WHERE a.X = b.X AND a.X IN (5, 7, 150))")]
    [InlineData("FROM dbo.IneqA a LEFT JOIN dbo.IneqB b ON a.X = b.X WHERE a.X IN (5, 7, 150)")]
    [InlineData("FROM dbo.IneqA a LEFT JOIN dbo.IneqB b ON a.X = b.X AND b.X IN (5, 7, 150)")]
    public async Task MultiRangeJoinColumnEstimateEitherMatchesServerOrDeclines(string fromClause)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var sql = "SELECT 1 AS c " + fromClause;
        var mismatches = new List<string>();
        foreach (var compat in new[] { 130, 150, 170 })
        {
            foreach (var assume in new[] { false, true })
            {
                var hint = $"QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{compat}" + (assume ? "', 'ASSUME_JOIN_PREDICATE_DEPENDS_ON_FILTERS" : string.Empty);
                var server = await ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT('{hint}'));");
                var model = CardinalityModelOptions.New(compat) with { AssumeJoinPredicateDependsOnFilters = assume };
                double ours;
                try
                {
                    ours = OurJoinRows(sql, catalog, model);
                }
                catch (InvalidOperationException)
                {
                    continue;
                }

                if (ours < server * 0.97 - 0.01 || ours > server * 1.03 + 0.01)
                {
                    mismatches.Add(string.Create(CultureInfo.InvariantCulture, $"compat {compat} assume {assume}: ours {ours} server {server}"));
                }
            }
        }

        Assert.True(mismatches.Count == 0, sql + " " + string.Join("; ", mismatches));
    }

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE (a.X BETWEEN 3 AND 20 OR a.X BETWEEN 21 AND 40)")]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE (a.X BETWEEN 3 AND 20 OR a.X BETWEEN 22 AND 40)")]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE (a.X BETWEEN 3 AND 20 OR a.X BETWEEN 25 AND 40 OR a.X BETWEEN 100 AND 120)")]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE (a.X BETWEEN 3 AND 20 OR a.X BETWEEN 25 AND 40 OR a.X BETWEEN 100 AND 120 OR a.X BETWEEN 150 AND 170)")]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE (a.X < 10 OR a.Z < 5 OR a.X > 280)")]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE (a.X < 10 OR a.Z < 5 OR a.X > 280 OR a.Z > 45)")]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE (a.Z < 5 OR a.Z > 45)")]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE (a.Z < 5 OR a.Z > 45 OR a.Z > 48)")]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE (a.Z < 10 OR a.Z < 5)")]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE (a.Z BETWEEN 1 AND 5 OR a.Z BETWEEN 20 AND 25 OR a.Z BETWEEN 30 AND 40)")]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE (a.Z < 5 OR a.Z > 45 OR a.X < 10)")]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE a.X IN (5, 6, 7)")]
    [InlineData("SELECT 1 AS c FROM dbo.IneqA a WHERE a.X IN (5, 7, 150)")]
    public async Task SingleTableMultiRangeFilterMatchesServer(string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE);");
        var ours = OurJoinRows(sql, catalog, CardinalityModelOptions.New(170));
        Assert.InRange(ours, server * 0.97 - 0.01, server * 1.03 + 0.01);
    }

    private async Task AssertFilteredJoinMatchesServer(string sql, bool assumeJoinPredicateDependsOnFilters)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var hint = assumeJoinPredicateDependsOnFilters ? ", USE HINT('ASSUME_JOIN_PREDICATE_DEPENDS_ON_FILTERS')" : string.Empty;
        var server = await ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE{hint});");
        var model = CardinalityModelOptions.New(170) with { AssumeJoinPredicateDependsOnFilters = assumeJoinPredicateDependsOnFilters };
        var ours = OurJoinRows(sql, catalog, model);
        Assert.InRange(ours, server * 0.97 - 0.01, server * 1.03 + 0.01);
    }

    [Theory]
    [InlineData(170, "SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X < b.X")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.IneqA a WHERE EXISTS (SELECT 1 FROM dbo.IneqB b WHERE a.X < b.X)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.IneqA a WHERE NOT EXISTS (SELECT 1 FROM dbo.IneqB b WHERE a.X < b.X)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X <= b.X")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.IneqA a WHERE EXISTS (SELECT 1 FROM dbo.IneqB b WHERE a.X <= b.X)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.IneqA a WHERE NOT EXISTS (SELECT 1 FROM dbo.IneqB b WHERE a.X <= b.X)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X > b.X")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.IneqA a WHERE EXISTS (SELECT 1 FROM dbo.IneqB b WHERE a.X > b.X)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.IneqA a WHERE NOT EXISTS (SELECT 1 FROM dbo.IneqB b WHERE a.X > b.X)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X >= b.X")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.IneqA a WHERE EXISTS (SELECT 1 FROM dbo.IneqB b WHERE a.X >= b.X)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.IneqA a WHERE NOT EXISTS (SELECT 1 FROM dbo.IneqB b WHERE a.X >= b.X)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.IneqA a INNER JOIN dbo.IneqB b ON a.X <> b.X")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.IneqA a WHERE EXISTS (SELECT 1 FROM dbo.IneqB b WHERE a.X <> b.X)")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.IneqA a WHERE NOT EXISTS (SELECT 1 FROM dbo.IneqB b WHERE a.X <> b.X)")]
    public async Task HistogramInequalityJoinEstimateMatchesServer(int compatibilityLevel, string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{compatibilityLevel}'));");
        var ours = OurJoinRows(sql, catalog, CardinalityModelOptions.New(compatibilityLevel));
        Assert.InRange(ours, server * 0.97 - 0.01, server * 1.03 + 0.01);
    }

    [Theory]
    [InlineData(120, false, "SELECT a.Id, b.Id FROM dbo.SkewA a JOIN dbo.SkewB b ON a.K = b.K")]
    [InlineData(170, false, "SELECT a.Id, b.Id FROM dbo.SkewA a JOIN dbo.SkewB b ON a.K = b.K")]
    [InlineData(110, true, "SELECT a.Id, b.Id FROM dbo.SkewA a JOIN dbo.SkewB b ON a.K = b.K")]
    [InlineData(120, false, "SELECT a.Id, b.Id FROM dbo.SkewA a JOIN dbo.SkewKey b ON a.K = b.K")]
    [InlineData(170, false, "SELECT a.Id, b.Id FROM dbo.SkewA a JOIN dbo.SkewKey b ON a.K = b.K")]
    [InlineData(110, true, "SELECT a.Id, b.Id FROM dbo.SkewA a JOIN dbo.SkewKey b ON a.K = b.K")]
    [InlineData(120, false, "SELECT a.Id, b.Id FROM dbo.SkewA a JOIN dbo.SkewA b ON a.K = b.K WHERE a.K < 5000")]
    [InlineData(170, false, "SELECT a.Id, b.Id FROM dbo.SkewA a JOIN dbo.SkewA b ON a.K = b.K WHERE a.K < 5000")]
    [InlineData(110, true, "SELECT a.Id, b.Id FROM dbo.SkewA a JOIN dbo.SkewA b ON a.K = b.K WHERE a.K < 5000")]
    [InlineData(120, false, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K")]
    [InlineData(170, false, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K")]
    [InlineData(110, true, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K")]
    [InlineData(120, false, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K WHERE d.Z = 3")]
    [InlineData(170, false, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K WHERE d.Z = 3")]
    [InlineData(110, true, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K WHERE d.Z = 3")]
    public async Task SkewedAndNearlyUniqueJoinEstimateMatchesServer(int compatibilityLevel, bool legacy, string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{compatibilityLevel}'));");
        var options = legacy ? CardinalityModelOptions.Legacy(compatibilityLevel) : CardinalityModelOptions.New(compatibilityLevel);
        var ours = OurJoinRows(sql, catalog, options);
        Assert.True(Math.Abs(ours - server) <= (server * 0.03) + 0.01, $"{sql} server={server} ours={ours}");
    }

    [Theory]
    [InlineData(170, "SELECT a.Id FROM dbo.TA a JOIN dbo.TB b ON a.D = b.D WHERE a.Id < 5000")]
    public async Task LegacyDateJoinReducedOnAnotherColumnStaysNearTheServerWhileTheWalkIsOpen(int compatibilityLevel, string sql) =>
        await LegacyFilteredJoinEstimateMatchesServer(compatibilityLevel, sql);

    [Theory]
    [InlineData(110, "SELECT a.Id, b.Id FROM dbo.SkewA a JOIN dbo.SkewB b ON a.K = b.K WHERE a.K < 5000")]
    [InlineData(170, "SELECT a.Id, b.Id FROM dbo.SkewA a JOIN dbo.SkewB b ON a.K = b.K WHERE a.K < 5000")]
    [InlineData(110, "SELECT a.Id, b.Id FROM dbo.SkewA a JOIN dbo.SkewB b ON a.K = b.K WHERE b.K < 5000")]
    [InlineData(170, "SELECT a.Id, b.Id FROM dbo.SkewA a JOIN dbo.SkewB b ON a.K = b.K WHERE b.K < 5000")]
    [InlineData(110, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K WHERE d.Z = 3")]
    [InlineData(170, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K WHERE d.Z = 3")]
    [InlineData(110, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K WHERE d.Z = 3 AND f.K < 200")]
    [InlineData(170, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K WHERE d.Z = 3 AND f.K < 200")]
    [InlineData(170, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K")]
    [InlineData(170, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K WHERE d.Z < 3")]
    [InlineData(170, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K WHERE d.Z < 9")]
    [InlineData(170, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K WHERE f.K < 200")]
    [InlineData(170, "SELECT a.Id FROM dbo.SkewA a JOIN dbo.SkewA b ON a.K = b.K")]
    [InlineData(170, "SELECT a.Id FROM dbo.SkewA a JOIN dbo.SkewA b ON a.K = b.K WHERE a.K < 5000")]
    [InlineData(170, "SELECT a.Id FROM dbo.SkewA a JOIN dbo.SkewA b ON a.K = b.K WHERE a.Id < 5000")]
    [InlineData(170, "SELECT a.Id FROM dbo.SkewA a JOIN dbo.SkewB b ON a.K = b.K WHERE a.Id < 1000")]
    [InlineData(170, "SELECT a.Id FROM dbo.SkewA a JOIN dbo.SkewA b ON a.K = b.K WHERE a.K < 5000 AND a.Id < 4000")]
    [InlineData(170, "SELECT a.Id FROM dbo.SkewA a JOIN dbo.SkewB b ON a.K = b.K WHERE a.K < 5000 AND a.Id < 1000")]
    [InlineData(170, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K WHERE f.K < 100")]
    [InlineData(170, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K WHERE f.K <= 200")]
    [InlineData(170, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K WHERE f.K < 201")]
    [InlineData(170, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K WHERE f.K < 400")]
    [InlineData(170, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K WHERE f.K > 200")]
    [InlineData(170, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K WHERE f.K < 400 AND d.Z < 5")]
    [InlineData(170, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K WHERE f.K < 400 AND d.Z < 9")]
    [InlineData(170, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K WHERE f.K > 100 AND f.K < 300")]
    [InlineData(170, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K WHERE f.K = 7")]
    [InlineData(170, "SELECT f.Id FROM dbo.NearFact f JOIN dbo.NearDim d ON f.K = d.K WHERE f.K IN (1, 7, 50)")]
    [InlineData(170, "SELECT a.Id FROM dbo.TA a JOIN dbo.TB b ON a.D = b.D")]
    [InlineData(170, "SELECT a.Id FROM dbo.TA a JOIN dbo.TB b ON a.D = b.D WHERE a.D < '20210101'")]
    [InlineData(170, "SELECT a.Id FROM dbo.TA a JOIN dbo.TB b ON a.M = b.M")]
    [InlineData(170, "SELECT a.Id FROM dbo.TA a JOIN dbo.TB b ON a.M = b.M WHERE a.M < 500")]
    [InlineData(170, "SELECT a.Id FROM dbo.TA a JOIN dbo.TB b ON a.S = b.S")]
    [InlineData(170, "SELECT a.Id FROM dbo.TA a JOIN dbo.TB b ON a.S = b.S WHERE a.S < 'k0400'")]
    [InlineData(170, "SELECT a.Id FROM dbo.TA a JOIN dbo.TB b ON a.G = b.G")]
    [InlineData(170, "SELECT a.Id FROM dbo.TA a JOIN dbo.TB b ON a.G = b.G WHERE a.G < 300")]
    [InlineData(170, "SELECT a.Id FROM dbo.TA a WHERE EXISTS (SELECT 1 FROM dbo.TB b WHERE a.G = b.G)")]
    [InlineData(170, "SELECT a.Id FROM dbo.TA a WHERE NOT EXISTS (SELECT 1 FROM dbo.TB b WHERE a.G = b.G)")]
    [InlineData(170, "SELECT b.Id FROM dbo.TB b WHERE NOT EXISTS (SELECT 1 FROM dbo.TA a WHERE a.G = b.G)")]
    [InlineData(170, "SELECT a.Id FROM dbo.TA a WHERE EXISTS (SELECT 1 FROM dbo.TB b WHERE a.S = b.S AND b.Id < 100)")]
    [InlineData(170, "SELECT d.Id FROM dbo.NearDim d LEFT JOIN dbo.NearFact f ON f.K = d.K")]
    [InlineData(170, "SELECT d.Id FROM dbo.NearDim d LEFT JOIN dbo.NearFact f ON f.K = d.K WHERE d.K > 400 AND d.K < 700")]
    [InlineData(170, "SELECT d.Id FROM dbo.NearFact f RIGHT JOIN dbo.NearDim d ON f.K = d.K")]
    [InlineData(170, "SELECT d.Id FROM dbo.NearFact f RIGHT JOIN dbo.NearDim d ON f.K = d.K WHERE d.Z < 3")]
    [InlineData(170, "SELECT d.Id FROM dbo.NearDim d FULL JOIN dbo.NearFact f ON f.K = d.K")]
    [InlineData(170, "SELECT d.Id FROM (SELECT Id, K FROM dbo.NearDim WHERE K < 600) d FULL JOIN (SELECT K FROM dbo.NearFact WHERE K > 300) f ON f.K = d.K")]
    [InlineData(170, "SELECT a.Id FROM dbo.TA a JOIN dbo.TB b ON a.S = b.S WHERE a.Id < 5000")]
    [InlineData(170, "SELECT a.Id FROM dbo.FA a JOIN dbo.FB b ON a.K = b.K")]
    [InlineData(170, "SELECT a.Id FROM dbo.FA a JOIN dbo.FB b ON a.K = b.K JOIN dbo.FC c ON a.K = c.K")]
    [InlineData(170, "SELECT a.Id FROM dbo.FA a JOIN dbo.FB b ON a.K = b.K WHERE EXISTS (SELECT 1 FROM dbo.FC c WHERE c.K = a.K)")]
    [InlineData(170, "SELECT b.Id FROM dbo.FB b WHERE EXISTS (SELECT 1 FROM dbo.FC c WHERE c.K = b.K)")]
    [InlineData(170, "SELECT a.Id FROM dbo.FA a JOIN dbo.FB b ON a.N IS NOT DISTINCT FROM b.N")]
    public async Task LegacyFilteredJoinEstimateMatchesServer(int compatibilityLevel, string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION', 'QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{compatibilityLevel}'));");
        var ours = OurJoinRows(sql, catalog, CardinalityModelOptions.Legacy(compatibilityLevel));
        Assert.True(Math.Abs(ours - server) <= (server * 0.03) + 0.01, $"{sql} server={server} ours={ours}");
    }

    [Theory]
    [InlineData(110, "SELECT Id FROM dbo.NearDim WHERE Z < 1")]
    [InlineData(110, "SELECT Id FROM dbo.NearDim WHERE Z < 2")]
    [InlineData(110, "SELECT Id FROM dbo.NearDim WHERE Z < 3")]
    [InlineData(110, "SELECT Id FROM dbo.NearDim WHERE Z < 4")]
    [InlineData(110, "SELECT Id FROM dbo.NearDim WHERE Z < 5")]
    [InlineData(110, "SELECT Id FROM dbo.NearDim WHERE Z < 9")]
    [InlineData(110, "SELECT Id FROM dbo.NearDim WHERE Z <= 2")]
    [InlineData(110, "SELECT Id FROM dbo.NearDim WHERE Z <= 3")]
    [InlineData(110, "SELECT Id FROM dbo.NearDim WHERE Z > 2")]
    [InlineData(110, "SELECT Id FROM dbo.NearDim WHERE Z > 3")]
    [InlineData(110, "SELECT Id FROM dbo.NearDim WHERE Z >= 3")]
    [InlineData(110, "SELECT Id FROM dbo.NearDim WHERE Z >= 4")]
    [InlineData(110, "SELECT Id FROM dbo.NearDim WHERE Z > 6")]
    [InlineData(110, "SELECT Id FROM dbo.NearDim WHERE Z BETWEEN 2 AND 5")]
    [InlineData(110, "SELECT Id FROM dbo.NearDim WHERE Z = 2")]
    [InlineData(110, "SELECT Id FROM dbo.NearDim WHERE Z = 3")]
    [InlineData(170, "SELECT Id FROM dbo.NearDim WHERE Z < 1")]
    [InlineData(170, "SELECT Id FROM dbo.NearDim WHERE Z < 2")]
    [InlineData(170, "SELECT Id FROM dbo.NearDim WHERE Z < 3")]
    [InlineData(170, "SELECT Id FROM dbo.NearDim WHERE Z < 4")]
    [InlineData(170, "SELECT Id FROM dbo.NearDim WHERE Z < 5")]
    [InlineData(170, "SELECT Id FROM dbo.NearDim WHERE Z < 9")]
    [InlineData(170, "SELECT Id FROM dbo.NearDim WHERE Z <= 2")]
    [InlineData(170, "SELECT Id FROM dbo.NearDim WHERE Z <= 3")]
    [InlineData(170, "SELECT Id FROM dbo.NearDim WHERE Z > 2")]
    [InlineData(170, "SELECT Id FROM dbo.NearDim WHERE Z > 3")]
    [InlineData(170, "SELECT Id FROM dbo.NearDim WHERE Z >= 3")]
    [InlineData(170, "SELECT Id FROM dbo.NearDim WHERE Z >= 4")]
    [InlineData(170, "SELECT Id FROM dbo.NearDim WHERE Z > 6")]
    [InlineData(170, "SELECT Id FROM dbo.NearDim WHERE Z BETWEEN 2 AND 5")]
    [InlineData(170, "SELECT Id FROM dbo.NearDim WHERE Z = 2")]
    [InlineData(170, "SELECT Id FROM dbo.NearDim WHERE Z = 3")]
    public async Task LegacySingleTableFilterEstimateMatchesServer(int compatibilityLevel, string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION', 'QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{compatibilityLevel}'));");
        var ours = OurJoinRows(sql, catalog, CardinalityModelOptions.Legacy(compatibilityLevel));
        Assert.True(Math.Abs(ours - server) <= (server * 0.0001) + 0.01, $"{sql} server={server} ours={ours}");
    }

    [Theory]
    [InlineData("SELECT a.Id FROM dbo.OjA a LEFT JOIN dbo.OjB b ON a.k = b.k JOIN dbo.OjC c ON c.k = a.k", true)]
    [InlineData("SELECT a.Id FROM dbo.OjA a LEFT JOIN dbo.OjB b ON a.k = b.k JOIN dbo.OjC c ON c.k = b.k", false)]
    [InlineData("SELECT a.Id FROM dbo.OjA a JOIN dbo.OjC c ON c.k = a.k WHERE NOT EXISTS (SELECT 1 FROM dbo.OjB b WHERE b.k = a.k)", false)]
    public async Task LegacyJoinOverOuterOrAntiJoinOutputMatchesServer(string sql, bool forceOrder)
    {
        var (server, ours) = await LegacyRowsAsync(sql, forceOrder);
        Assert.True(Math.Abs(ours - server) <= (server * 0.0001) + 0.01, $"{sql} server={server} ours={ours}");
    }

    [Theory]
    [InlineData("SELECT a.Id FROM dbo.OjA a LEFT JOIN dbo.OjB b ON a.k = b.k JOIN dbo.OjC c ON c.k = a.k")]
    [InlineData("SELECT a.Id FROM dbo.OjA a FULL JOIN dbo.OjD d ON a.k = d.k JOIN dbo.OjC c ON c.k = a.k")]
    [InlineData("SELECT a.Id FROM dbo.OjA a FULL JOIN dbo.OjD d ON a.k = d.k JOIN dbo.OjC c ON c.k = d.k")]
    [InlineData("SELECT a.Id FROM dbo.OjA a LEFT JOIN dbo.OjB b ON a.k = b.k JOIN dbo.OjC c ON c.k = a.k WHERE a.g + ISNULL(b.g, 0) > 5")]
    public async Task LegacyJoinReorderedByTheServerStaysNearTheServer(string sql)
    {
        var (server, ours) = await LegacyRowsAsync(sql, false);
        Assert.True(Math.Abs(ours - server) <= server * 0.01, $"{sql} server={server} ours={ours}");
    }

    [Theory]
    [InlineData("SELECT a.Id FROM dbo.OjA a JOIN dbo.OjC c ON c.k = a.k WHERE NOT EXISTS (SELECT 1 FROM dbo.OjB b WHERE b.k = a.k)", ", FORCE ORDER")]
    [InlineData("SELECT a.Id FROM dbo.OjA a JOIN dbo.OjC c ON c.k = a.k WHERE NOT EXISTS (SELECT 1 FROM dbo.OjB b WHERE b.k = a.k) AND NOT EXISTS (SELECT 1 FROM dbo.OjD d WHERE d.k = a.k)", "")]
    [InlineData("SELECT a.Id FROM dbo.OjA a JOIN dbo.OjC c ON c.k = a.k WHERE NOT EXISTS (SELECT 1 FROM dbo.OjB b WHERE b.g = 100)", "")]
    [InlineData("SELECT a.Id FROM dbo.OjA a JOIN dbo.OjC c ON c.k = a.k WHERE NOT EXISTS (SELECT 1 FROM dbo.OjD d WHERE d.k = c.k)", "")]
    [InlineData("SELECT a.Id FROM dbo.OjB b RIGHT JOIN dbo.OjA a ON b.k = a.k JOIN dbo.OjC c ON c.k = a.k", "")]
    [InlineData("SELECT a.Id FROM dbo.OjA a LEFT JOIN dbo.OjB b ON a.k = b.k LEFT JOIN dbo.OjD d ON d.k = a.k JOIN dbo.OjC c ON c.k = a.k", "")]
    [InlineData("SELECT a.Id FROM dbo.OjA a LEFT JOIN dbo.OjB b ON a.k = b.k JOIN dbo.OjC c ON c.k = a.k AND ISNULL(b.g, c.k) = c.k", "")]
    [InlineData("SELECT a.Id FROM dbo.OjA a LEFT JOIN dbo.OjB b ON a.k = b.k INNER HASH JOIN dbo.OjC c ON c.k = a.k", "")]
    [InlineData("SELECT a.Id FROM dbo.OjA a JOIN dbo.OjB b ON a.k = b.k JOIN dbo.OjC c ON c.k = a.k", "")]
    [InlineData("SELECT a.Id FROM dbo.OjA a JOIN dbo.OjD d ON a.k = d.k JOIN dbo.OjC c ON c.k = d.k", "")]
    [InlineData("SELECT a.Id FROM dbo.OjA a JOIN dbo.OjB b ON a.k = b.k JOIN dbo.OjC c ON c.k = b.k WHERE a.g = 3", "")]
    [InlineData("SELECT a.Id FROM dbo.OjA a CROSS JOIN dbo.OjB b CROSS JOIN dbo.OjC c", "")]
    public async Task RearrangedJoinTreeRowsMatchServerWithBothEstimators(string sql, string orderHint)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var order = orderHint.Length == 0 ? string.Empty : " OPTION (FORCE ORDER)";
        foreach (var (hints, options) in new[]
        {
            ("'FORCE_LEGACY_CARDINALITY_ESTIMATION', 'QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'", CardinalityModelOptions.Legacy(170)),
            ("'QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'", CardinalityModelOptions.New(170)),
        })
        {
            var server = await ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT({hints}){orderHint});");
            var ours = OurJoinRows(sql + order, catalog, options);
            Assert.True(Math.Abs(ours - server) <= (server * 0.0001) + 0.01, $"{sql}{orderHint} {options.Estimator} server={server} ours={ours}");
        }
    }

    [Theory]
    [InlineData("SELECT a.Id FROM dbo.OjA a LEFT JOIN dbo.OjD d ON d.k = a.k JOIN dbo.OjC c ON c.k = a.k")]
    [InlineData("SELECT a.Id FROM dbo.OjA a LEFT JOIN dbo.OjB b ON a.k = b.k LEFT JOIN dbo.OjD d ON d.k = a.k")]
    [InlineData("SELECT a.Id FROM dbo.OjA a JOIN dbo.OjC c ON c.k = a.k LEFT JOIN dbo.OjB b ON b.k = a.k")]
    [InlineData("SELECT a.Id FROM dbo.OjA a JOIN dbo.OjC c ON c.k = a.k LEFT JOIN dbo.OjD d ON d.k = a.k")]
    [InlineData("SELECT a.Id FROM dbo.OjA a LEFT JOIN dbo.OjD d ON d.k = a.k AND d.Id = a.Id")]
    [InlineData("SELECT a.Id FROM dbo.OjA a WHERE NOT EXISTS (SELECT 1 FROM dbo.OjD d WHERE d.k = a.k)")]
    public async Task OuterAndAntiJoinRowsMatchServer(string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE);");
        var ours = OurJoinRows(sql, catalog, CardinalityModelOptions.New(170));
        Assert.True(Math.Abs(ours - server) <= (server * 0.0001) + 0.01, $"{sql} server={server} ours={ours}");
    }

    [Theory]
    [InlineData("SELECT a.k FROM dbo.RcA AS a LEFT JOIN dbo.RcB AS b ON a.k = b.k AND a.x < b.y AND a.z <> b.w")]
    [InlineData("SELECT a.k FROM dbo.RcA AS a FULL JOIN dbo.RcB AS b ON a.k = b.k AND a.x < b.y AND a.z <> b.w")]
    [InlineData("SELECT a.k FROM dbo.RcA AS a FULL JOIN dbo.RcB AS b ON a.k = b.k AND a.x < b.y AND a.z < b.w")]
    [InlineData("SELECT a.k FROM dbo.RcA AS a FULL JOIN dbo.RcB AS b ON a.k = b.k AND a.z = 1 AND a.x = 1")]
    [InlineData("SELECT a.k FROM dbo.RcA AS a FULL JOIN dbo.RcB AS b ON a.k = b.k AND b.w = 1 AND b.y = 1")]
    [InlineData("SELECT a.k FROM dbo.RcA AS a FULL JOIN dbo.RcB AS b ON a.k = b.k AND a.z > 1")]
    [InlineData("SELECT a.k FROM dbo.RcA AS a INNER JOIN dbo.RcB AS b ON a.k = b.k AND a.v <> b.v")]
    [InlineData("SELECT a.k FROM dbo.RcA AS a LEFT JOIN dbo.RcB AS b ON a.k = b.k AND a.v <> b.v")]
    public async Task LegacyColumnComparisonJoinEstimateMatchesServer(string sql)
    {
        var (server, ours) = await LegacyRowsAsync(sql, false);

        Assert.True(Math.Abs(ours - server) <= (server * 0.001) + 0.01, $"{sql} server={server} ours={ours}");
    }

    private async Task<(double Server, double Ours)> LegacyRowsAsync(string sql, bool forceOrder)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var order = forceOrder ? ", FORCE ORDER" : string.Empty;
        var server = await ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION', 'QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'){order});");
        var ours = OurJoinRows(forceOrder ? $"{sql} OPTION (FORCE ORDER)" : sql, catalog, CardinalityModelOptions.Legacy(170));
        return (server, ours);
    }

    internal static double OurJoinRows(string sql, DatabaseCatalog catalog, CardinalityModelOptions options)
    {
        var script = (TSqlScript)SqlScriptParser.ParseText("j.sql", sql).Fragment!;
        var stmt = Assert.IsType<SelectStatement>(script.Batches[0].Statements[^1]);
        var result = CascadesEngine.Optimize(stmt, catalog, options, CostModelContext.From(catalog, statementMaxDop: 1), EngineRuleRegistry.CreateDefault());
        return (result.Plan ?? throw new InvalidOperationException(result.UnmodeledReason)).EstimatedRows;
    }

    internal static async Task<double> ServerRowsAsync(string connectionString, string sql)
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
