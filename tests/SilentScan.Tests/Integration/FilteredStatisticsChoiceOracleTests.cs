using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

public sealed class FilteredStatisticsChoiceDatabase : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(FilteredStatisticsChoiceOracleTests)}_{Guid.NewGuid():N}";

    public string ConnectionString => Options.BuildConnectionString(_databaseName);

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync(
            """
            ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;
            ALTER DATABASE CURRENT SET AUTO_CREATE_STATISTICS OFF;
            GO
            CREATE TABLE dbo.T (K INT NOT NULL, Narrow INT NOT NULL, Other INT NOT NULL, Wide INT NOT NULL, Left5 INT NOT NULL, Right5 INT NOT NULL, M INT NOT NULL);
            GO
            WITH N AS (SELECT TOP (40000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT dbo.T SELECT CASE WHEN n % 5 = 0 THEN n % 40 ELSE n % 400 END, n % 5, n % 13, n % 10, n % 5, (n / 5) % 5, n % 7 FROM N;
            CREATE STATISTICS ST_K ON dbo.T (K) WITH FULLSCAN;
            CREATE STATISTICS ST_Narrow ON dbo.T (Narrow) WITH FULLSCAN;
            CREATE STATISTICS ST_Other ON dbo.T (Other) WITH FULLSCAN;
            CREATE STATISTICS ST_Wide ON dbo.T (Wide) WITH FULLSCAN;
            CREATE STATISTICS ST_Left5 ON dbo.T (Left5) WITH FULLSCAN;
            CREATE STATISTICS ST_Right5 ON dbo.T (Right5) WITH FULLSCAN;
            CREATE STATISTICS ST_M ON dbo.T (M) WITH FULLSCAN;
            CREATE STATISTICS ST_F_Wider ON dbo.T (K) WHERE Narrow = 0 WITH FULLSCAN;
            CREATE STATISTICS ST_F_Narrower ON dbo.T (K) WHERE Narrow = 0 AND Other = 3 WITH FULLSCAN;
            CREATE STATISTICS ST_F_Range ON dbo.T (Other) WHERE Wide > 3 WITH FULLSCAN;
            CREATE STATISTICS ST_F_Left ON dbo.T (M) WHERE Left5 = 1 WITH FULLSCAN;
            CREATE STATISTICS ST_F_Right ON dbo.T (M) WHERE Right5 = 1 WITH SAMPLE 1000 ROWS;
            GO
            CREATE TABLE dbo.P1 (n INT NOT NULL, K INT NOT NULL, Pad INT NOT NULL);
            INSERT dbo.P1 SELECT n, n % 100, (n / 100) % 4
            FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
            CREATE STATISTICS ST_P1_K ON dbo.P1 (K) WITH FULLSCAN;
            CREATE STATISTICS ST_P1_Pad ON dbo.P1 (Pad) WITH FULLSCAN;
            UPDATE dbo.P1 SET K = 5 WHERE K IN (1, 2);
            CREATE STATISTICS ST_P1_KF ON dbo.P1 (K) WHERE K > 3 WITH FULLSCAN;
            GO
            CREATE TABLE dbo.P1n (K INT NOT NULL);
            INSERT dbo.P1n SELECT K FROM dbo.P1;
            CREATE STATISTICS ST_P1n_KF ON dbo.P1n (K) WHERE K > 3 WITH FULLSCAN;
            GO
            CREATE TABLE dbo.P2 (W INT NOT NULL, M INT NOT NULL);
            INSERT dbo.P2 SELECT n % 10, CASE WHEN n % 10 > 3 THEN (n / 10) % 5 ELSE 7 END
            FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
            CREATE STATISTICS ST_P2_W ON dbo.P2 (W) WITH FULLSCAN;
            CREATE STATISTICS ST_P2_M ON dbo.P2 (M) WITH FULLSCAN;
            CREATE STATISTICS ST_P2_MF ON dbo.P2 (M) WHERE W > 3 WITH FULLSCAN;
            GO
            CREATE TABLE dbo.P3 (n INT NOT NULL, A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, D INT NOT NULL);
            INSERT dbo.P3 SELECT n, CASE WHEN n % 2 = 1 OR n % 10 = 0 THEN (n / 20) % 4 ELSE 9 END, n % 2,
                CASE WHEN (n / 2) % 5 = 1 THEN (n / 10) % 10 ELSE 99 END, (n / 2) % 5
            FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
            CREATE STATISTICS ST_P3_B ON dbo.P3 (B) WITH FULLSCAN;
            UPDATE dbo.P3 SET B = 1 WHERE n % 10 = 0;
            CREATE STATISTICS ST_P3_A ON dbo.P3 (A) WITH FULLSCAN;
            CREATE STATISTICS ST_P3_C ON dbo.P3 (C) WITH FULLSCAN;
            CREATE STATISTICS ST_P3_D ON dbo.P3 (D) WITH FULLSCAN;
            CREATE STATISTICS ST_P3_AF ON dbo.P3 (A) WHERE B = 1 WITH FULLSCAN;
            CREATE STATISTICS ST_P3_CF ON dbo.P3 (C) WHERE D = 1 WITH FULLSCAN;
            GO
            CREATE TABLE dbo.P4 (n INT NOT NULL, F INT NOT NULL, K INT NOT NULL);
            INSERT dbo.P4 SELECT n, n % 2, (n / 2) % 10
            FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
            CREATE STATISTICS ZZ_P4_first ON dbo.P4 (K) WHERE F = 1 WITH FULLSCAN;
            UPDATE dbo.P4 SET K = (n / 2) % 5 WHERE F = 1;
            CREATE STATISTICS AA_P4_second ON dbo.P4 (K) WHERE F = 1 WITH FULLSCAN;
            CREATE STATISTICS ST_P4_K ON dbo.P4 (K) WITH FULLSCAN;
            GO
            CREATE TABLE dbo.P4i (n INT NOT NULL, F INT NOT NULL, K INT NOT NULL);
            INSERT dbo.P4i SELECT n, n % 2, (n / 2) % 10
            FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
            CREATE STATISTICS ST_P4i_first ON dbo.P4i (K) WHERE F = 1 WITH FULLSCAN;
            UPDATE dbo.P4i SET K = (n / 2) % 5 WHERE F = 1;
            CREATE INDEX IX_P4i_second ON dbo.P4i (K) WHERE F = 1;
            CREATE STATISTICS ST_P4i_K ON dbo.P4i (K) WITH FULLSCAN;
            GO
            CREATE TABLE dbo.P5 (A INT NOT NULL, B INT NOT NULL, C INT NOT NULL);
            CREATE STATISTICS ST_P5_AF ON dbo.P5 (A) WHERE B = 1;
            INSERT dbo.P5 SELECT n % 10, (n / 10) % 4, (n / 40) % 5
            FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
            CREATE STATISTICS ST_P5_A ON dbo.P5 (A) WITH FULLSCAN;
            CREATE STATISTICS ST_P5_B ON dbo.P5 (B) WITH FULLSCAN;
            CREATE STATISTICS ST_P5_C ON dbo.P5 (C) WITH FULLSCAN;
            GO
            CREATE TABLE dbo.P6 (F INT NOT NULL, K INT NOT NULL);
            INSERT dbo.P6 SELECT n % 2, CASE WHEN n % 2 = 1 THEN (n / 2) % 10 ELSE (n / 2) % 100 END
            FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
            CREATE STATISTICS ST_P6_F ON dbo.P6 (F) WITH FULLSCAN;
            CREATE STATISTICS ST_P6_K ON dbo.P6 (K) WITH FULLSCAN;
            CREATE STATISTICS ST_P6_KF ON dbo.P6 (K) WHERE F = 1 WITH FULLSCAN;
            GO
            CREATE TABLE dbo.P7 (F INT NOT NULL, K INT NOT NULL);
            INSERT dbo.P7 SELECT F, K FROM dbo.P6;
            CREATE STATISTICS ST_P7_F ON dbo.P7 (F) WITH FULLSCAN;
            CREATE STATISTICS ST_P7_K ON dbo.P7 (K) WITH FULLSCAN;
            CREATE STATISTICS ST_P7_KF ON dbo.P7 (K) WHERE F = 1 WITH FULLSCAN;
            CREATE STATISTICS ST_P7_KK ON dbo.P7 (K) WHERE K > 3 WITH FULLSCAN;
            GO
            CREATE TABLE dbo.Q1 (n INT NOT NULL, F INT NOT NULL, K INT NOT NULL);
            INSERT dbo.Q1 SELECT n, n % 2, (n / 2) % 10
            FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
            CREATE STATISTICS AA_Q1 ON dbo.Q1 (K) WHERE F = 1 WITH FULLSCAN;
            UPDATE dbo.Q1 SET K = (n / 2) % 5 WHERE F = 1;
            CREATE STATISTICS ZZ_Q1 ON dbo.Q1 (K) WHERE F = 1 WITH FULLSCAN;
            CREATE STATISTICS ST_Q1_K ON dbo.Q1 (K) WITH FULLSCAN;
            GO
            CREATE TABLE dbo.Q2 (n INT NOT NULL, F INT NOT NULL, K INT NOT NULL);
            INSERT dbo.Q2 SELECT n, n % 2, (n / 2) % 10
            FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
            CREATE STATISTICS ZZ_Q2 ON dbo.Q2 (K) WHERE F = 1 WITH FULLSCAN;
            UPDATE dbo.Q2 SET K = (n / 2) % 5 WHERE F = 1;
            CREATE STATISTICS AA_Q2 ON dbo.Q2 (K) WHERE F = 1 WITH FULLSCAN;
            WAITFOR DELAY '00:00:02';
            UPDATE dbo.Q2 SET K = (n / 2) % 4 WHERE F = 1;
            UPDATE STATISTICS dbo.Q2 ZZ_Q2 WITH FULLSCAN;
            CREATE STATISTICS ST_Q2_K ON dbo.Q2 (K) WITH FULLSCAN;
            GO
            CREATE TABLE dbo.S1 (n INT NOT NULL, A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, D INT NOT NULL);
            INSERT dbo.S1 (n, A, B, C, D) SELECT n, CASE WHEN n % 2 = 1 OR n % 10 = 0 THEN (n / 20) % 4 ELSE 9 END, n % 2,
                CASE WHEN n % 10 IN (2, 3, 4) THEN (n / 10) % 10 ELSE 99 END, (n / 2) % 5
            FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
            CREATE STATISTICS ST_S1_B ON dbo.S1 (B) WITH FULLSCAN;
            CREATE STATISTICS ST_S1_D ON dbo.S1 (D) WITH FULLSCAN;
            UPDATE dbo.S1 SET B = 1 WHERE n % 10 = 0;
            UPDATE dbo.S1 SET D = 1 WHERE n % 10 = 4;
            CREATE STATISTICS ST_S1_A ON dbo.S1 (A) WITH FULLSCAN;
            CREATE STATISTICS ST_S1_C ON dbo.S1 (C) WITH FULLSCAN;
            CREATE STATISTICS ST_S1_AF ON dbo.S1 (A) WHERE B = 1 WITH FULLSCAN;
            CREATE STATISTICS ST_S1_CF ON dbo.S1 (C) WHERE D = 1 WITH FULLSCAN;
            GO
            CREATE TABLE dbo.S2 (n INT NOT NULL, A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, D INT NOT NULL);
            INSERT dbo.S2 (n, A, B, C, D) SELECT n, CASE WHEN n % 2 = 1 OR n % 10 = 0 THEN (n / 20) % 4 ELSE 9 END, n % 2,
                CASE WHEN n % 10 IN (2, 3, 4) THEN (n / 10) % 10 ELSE 99 END, (n / 2) % 5
            FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
            CREATE STATISTICS ST_S2_B ON dbo.S2 (B) WITH FULLSCAN;
            CREATE STATISTICS ST_S2_D ON dbo.S2 (D) WITH FULLSCAN;
            UPDATE dbo.S2 SET B = 1 WHERE n % 10 = 0;
            UPDATE dbo.S2 SET D = 1 WHERE n % 10 = 4;
            CREATE STATISTICS ST_S2_A ON dbo.S2 (A) WITH FULLSCAN;
            CREATE STATISTICS ST_S2_C ON dbo.S2 (C) WITH FULLSCAN;
            CREATE STATISTICS ZZ_S2_AF ON dbo.S2 (A) WHERE B = 1 WITH FULLSCAN;
            CREATE STATISTICS AA_S2_CF ON dbo.S2 (C) WHERE D = 1 WITH FULLSCAN;
            GO
            CREATE TABLE dbo.S3 (n INT NOT NULL, A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, D INT NOT NULL);
            INSERT dbo.S3 (n, A, B, C, D) SELECT n, CASE WHEN n % 2 = 1 OR n % 10 = 0 THEN (n / 20) % 4 ELSE 9 END, n % 2,
                CASE WHEN n % 10 IN (2, 3, 4) THEN (n / 10) % 10 ELSE 99 END, (n / 2) % 5
            FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
            CREATE STATISTICS ST_S3_B ON dbo.S3 (B) WITH FULLSCAN;
            CREATE STATISTICS ST_S3_D ON dbo.S3 (D) WITH FULLSCAN;
            UPDATE dbo.S3 SET B = 1 WHERE n % 10 = 0;
            UPDATE dbo.S3 SET D = 1 WHERE n % 10 = 4;
            CREATE STATISTICS ST_S3_A ON dbo.S3 (A) WITH FULLSCAN;
            CREATE STATISTICS ST_S3_C ON dbo.S3 (C) WITH FULLSCAN;
            CREATE STATISTICS ST_S3_CF ON dbo.S3 (C) WHERE D = 1 WITH FULLSCAN;
            CREATE STATISTICS ST_S3_AF ON dbo.S3 (A) WHERE B = 1 WITH FULLSCAN;
            GO
            CREATE TABLE dbo.S4 (n INT NOT NULL, C INT NOT NULL, D INT NOT NULL, A INT NOT NULL, B INT NOT NULL);
            INSERT dbo.S4 (n, A, B, C, D) SELECT n, CASE WHEN n % 2 = 1 OR n % 10 = 0 THEN (n / 20) % 4 ELSE 9 END, n % 2,
                CASE WHEN n % 10 IN (2, 3, 4) THEN (n / 10) % 10 ELSE 99 END, (n / 2) % 5
            FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
            CREATE STATISTICS ST_S4_B ON dbo.S4 (B) WITH FULLSCAN;
            CREATE STATISTICS ST_S4_D ON dbo.S4 (D) WITH FULLSCAN;
            UPDATE dbo.S4 SET B = 1 WHERE n % 10 = 0;
            UPDATE dbo.S4 SET D = 1 WHERE n % 10 = 4;
            CREATE STATISTICS ST_S4_A ON dbo.S4 (A) WITH FULLSCAN;
            CREATE STATISTICS ST_S4_C ON dbo.S4 (C) WITH FULLSCAN;
            CREATE STATISTICS ST_S4_AF ON dbo.S4 (A) WHERE B = 1 WITH FULLSCAN;
            CREATE STATISTICS ST_S4_CF ON dbo.S4 (C) WHERE D = 1 WITH FULLSCAN;
            GO
            CREATE TABLE dbo.S5 (F INT NOT NULL, G INT NOT NULL, K INT NOT NULL);
            INSERT dbo.S5 SELECT n % 2, (n / 2) % 5, CASE WHEN (n / 2) % 5 = 1 THEN (n / 10) % 4 ELSE (n / 10) % 20 END
            FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
            CREATE STATISTICS ST_S5_F ON dbo.S5 (F) WITH FULLSCAN;
            CREATE STATISTICS ST_S5_G ON dbo.S5 (G) WITH FULLSCAN;
            CREATE STATISTICS ST_S5_K ON dbo.S5 (K) WITH FULLSCAN;
            CREATE STATISTICS ZZ_S5_KG ON dbo.S5 (K) WHERE G = 1 WITH FULLSCAN;
            CREATE STATISTICS AA_S5_KF ON dbo.S5 (K) WHERE F = 1 WITH FULLSCAN;
            GO
            CREATE TABLE dbo.P8 (K INT NULL, Pad INT NOT NULL);
            INSERT dbo.P8 SELECT CASE WHEN n % 4 = 0 THEN NULL ELSE n % 100 END, (n / 100) % 4
            FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
            CREATE STATISTICS ST_P8_K ON dbo.P8 (K) WITH FULLSCAN;
            CREATE STATISTICS ST_P8_Pad ON dbo.P8 (Pad) WITH FULLSCAN;
            CREATE STATISTICS ST_P8_KN ON dbo.P8 (K) WHERE K IS NOT NULL WITH FULLSCAN;
            GO
            CREATE TABLE dbo.L (Cat INT NOT NULL, K INT NOT NULL, Other INT NOT NULL, M INT NOT NULL);
            INSERT dbo.L SELECT n % 5, CASE WHEN n % 5 = 0 THEN (n / 5) % 10 ELSE (n / 5) % 100 END, (n / 5) % 4, n % 7
            FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
            CREATE TABLE dbo.G (Cat INT NOT NULL, K INT NOT NULL);
            INSERT dbo.G SELECT Cat, K FROM dbo.L;
            CREATE STATISTICS ST_L_Cat ON dbo.L (Cat) WITH FULLSCAN;
            CREATE STATISTICS ST_L_K ON dbo.L (K) WITH FULLSCAN;
            CREATE STATISTICS ST_L_Other ON dbo.L (Other) WITH FULLSCAN;
            CREATE STATISTICS ST_L_M ON dbo.L (M) WITH FULLSCAN;
            CREATE STATISTICS ST_L_KF ON dbo.L (K) WHERE Cat = 0 WITH FULLSCAN;
            CREATE STATISTICS ST_G_Cat ON dbo.G (Cat) WITH FULLSCAN;
            CREATE STATISTICS ST_G_K ON dbo.G (K) WITH FULLSCAN;
            CREATE STATISTICS ST_G_KF ON dbo.G (K) WHERE Cat = 0 WITH FULLSCAN;
            INSERT dbo.G SELECT Cat, K FROM dbo.G;
            CREATE TABLE dbo.L2 (Cat INT NOT NULL, K INT NOT NULL);
            INSERT dbo.L2 SELECT Cat, K FROM dbo.L;
            CREATE STATISTICS ST_L2_Cat ON dbo.L2 (Cat) WITH FULLSCAN;
            CREATE STATISTICS ST_L2_K ON dbo.L2 (K) WITH FULLSCAN;
            CREATE STATISTICS ST_L2_KF ON dbo.L2 (K) WHERE Cat < 2 WITH FULLSCAN;
            CREATE TABLE dbo.L3 (Cat INT NOT NULL, K INT NOT NULL, Other INT NOT NULL);
            INSERT dbo.L3 SELECT Cat, K, Other FROM dbo.L;
            CREATE STATISTICS ST_L3_Cat ON dbo.L3 (Cat) WITH FULLSCAN;
            CREATE STATISTICS ST_L3_Other ON dbo.L3 (Other) WITH FULLSCAN;
            CREATE STATISTICS ST_L3_K ON dbo.L3 (K) WITH FULLSCAN;
            CREATE STATISTICS ST_L3_Narrow ON dbo.L3 (K) WHERE Cat = 0 AND Other = 1 WITH FULLSCAN;
            CREATE STATISTICS ST_L3_Wide ON dbo.L3 (K) WHERE Cat = 0 WITH FULLSCAN;
            GO
            CREATE TABLE dbo.LR (Left5 INT NOT NULL, Right5 INT NOT NULL, M INT NOT NULL);
            INSERT dbo.LR SELECT n % 5, (n / 5) % 5, CASE WHEN n % 5 = 1 THEN (n / 25) % 4 WHEN (n / 5) % 5 = 1 THEN (n / 25) % 8 ELSE 9 END
            FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
            CREATE TABLE dbo.RL (Left5 INT NOT NULL, Right5 INT NOT NULL, M INT NOT NULL);
            INSERT dbo.RL SELECT * FROM dbo.LR;
            CREATE STATISTICS LR_L5 ON dbo.LR (Left5) WITH FULLSCAN;
            CREATE STATISTICS LR_R5 ON dbo.LR (Right5) WITH FULLSCAN;
            CREATE STATISTICS LR_M ON dbo.LR (M) WITH FULLSCAN;
            CREATE STATISTICS LR_Left ON dbo.LR (M) WHERE Left5 = 1 WITH FULLSCAN;
            CREATE STATISTICS RL_L5 ON dbo.RL (Left5) WITH FULLSCAN;
            CREATE STATISTICS RL_R5 ON dbo.RL (Right5) WITH FULLSCAN;
            CREATE STATISTICS RL_M ON dbo.RL (M) WITH FULLSCAN;
            CREATE STATISTICS RL_Right ON dbo.RL (M) WHERE Right5 = 1 WITH FULLSCAN;
            WAITFOR DELAY '00:00:02';
            CREATE STATISTICS LR_Right ON dbo.LR (M) WHERE Right5 = 1 WITH FULLSCAN;
            CREATE STATISTICS RL_Left ON dbo.RL (M) WHERE Left5 = 1 WITH FULLSCAN;
            GO
            CREATE TABLE dbo.C (U INT NOT NULL, D1000 INT NOT NULL, D10 INT NOT NULL, D4 INT NOT NULL, D7 INT NOT NULL, N INT NULL);
            INSERT dbo.C SELECT n, n % 1000, n % 10, n % 4, n % 7, CASE WHEN n % 2 = 0 THEN NULL ELSE n % 4 END
            FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
            CREATE STATISTICS C_U ON dbo.C (U) WITH FULLSCAN;
            CREATE STATISTICS C_D1000 ON dbo.C (D1000) WITH FULLSCAN;
            CREATE STATISTICS C_D10 ON dbo.C (D10) WITH FULLSCAN;
            CREATE STATISTICS C_D4 ON dbo.C (D4) WITH FULLSCAN;
            CREATE STATISTICS C_D7 ON dbo.C (D7) WITH FULLSCAN;
            CREATE STATISTICS C_N ON dbo.C (N) WITH FULLSCAN;
            GO
            """,
            _databaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);
}

[Trait("Category", "Oracle")]
public sealed class FilteredStatisticsChoiceOracleTests(FilteredStatisticsChoiceDatabase database)
    : IClassFixture<FilteredStatisticsChoiceDatabase>
{
    private const double RelativePrecision = 2e-5;

    [Theory]
    [InlineData("T", "t.Narrow = 0 AND t.K = 5")]
    [InlineData("T", "t.Narrow = 0 AND t.Other = 3 AND t.K = 5")]
    [InlineData("T", "t.Narrow = 0 AND t.K = 5 AND t.Wide = 2")]
    [InlineData("T", "t.Wide > 3 AND t.Other = 3")]
    [InlineData("T", "t.Wide = 5 AND t.Other = 3")]
    [InlineData("T", "t.Wide > 5 AND t.Other = 3")]
    [InlineData("T", "t.Left5 = 1 AND t.M = 3")]
    [InlineData("T", "t.Right5 = 1 AND t.M = 3")]
    [InlineData("T", "t.Left5 = 1 AND t.Right5 = 1 AND t.M = 3")]
    [InlineData("T", "t.Narrow = 0 AND t.K = 5 AND t.Wide > 3 AND t.Other = 3")]
    public async Task ChosenFilteredStatisticsMatchServerOrDecline(string table, string predicate)
    {
        double server;
        double ours;
        try
        {
            (server, ours) = await EstimateBothAsync(table, predicate);
        }
        catch (InvalidOperationException)
        {
            return;
        }

        AssertSameRows(server, ours);
    }

    [Theory]
    [InlineData("P1", "t.K = 5")]
    [InlineData("P1", "t.K = 5 AND t.Pad = 1")]
    [InlineData("P1", "t.K BETWEEN 5 AND 6")]
    [InlineData("P1n", "t.K = 5")]
    [InlineData("P2", "t.W = 5 AND t.M = 3")]
    [InlineData("P5", "t.A = 1 AND t.B = 1 AND t.C = 1")]
    [InlineData("P5", "t.A = 1 AND t.B = 2 AND t.C = 1")]
    [InlineData("P6", "t.F = 1 AND t.K IN (1, 2)")]
    [InlineData("P6", "t.F = 1 AND t.K BETWEEN 1 AND 3")]
    [InlineData("P7", "t.F = 1 AND t.K = 5")]
    [InlineData("P3", "t.A = 0 AND t.B = 1 AND t.C = 0 AND t.D = 1")]
    [InlineData("P4", "t.F = 1 AND t.K = 0")]
    [InlineData("P4i", "t.F = 1 AND t.K = 0")]
    [InlineData("Q1", "t.F = 1 AND t.K = 0")]
    [InlineData("Q2", "t.F = 1 AND t.K = 0")]
    [InlineData("S1", "t.B = 1")]
    [InlineData("S1", "t.D = 1")]
    [InlineData("S1", "t.A = 0 AND t.B = 1 AND t.C = 0 AND t.D = 1")]
    [InlineData("S2", "t.B = 1")]
    [InlineData("S2", "t.D = 1")]
    [InlineData("S2", "t.A = 0 AND t.B = 1 AND t.C = 0 AND t.D = 1")]
    [InlineData("S3", "t.B = 1")]
    [InlineData("S3", "t.D = 1")]
    [InlineData("S3", "t.A = 0 AND t.B = 1 AND t.C = 0 AND t.D = 1")]
    [InlineData("S4", "t.B = 1")]
    [InlineData("S4", "t.D = 1")]
    [InlineData("S4", "t.A = 0 AND t.B = 1 AND t.C = 0 AND t.D = 1")]
    [InlineData("S5", "t.F = 1 AND t.G = 1 AND t.K = 0")]
    [InlineData("P8", "t.K = 5 AND t.Pad = 1")]
    [InlineData("LR", "t.Left5 = 1 AND t.Right5 = 1 AND t.M = 3")]
    [InlineData("RL", "t.Left5 = 1 AND t.Right5 = 1 AND t.M = 3")]
    public async Task MeasuredFilteredStatisticsShapesMatchServer(string table, string predicate)
    {
        var (server, ours) = await EstimateBothAsync(table, predicate);

        AssertSameRows(server, ours);
    }

    [Theory]
    [InlineData("L", "t.Cat = 0 AND t.K = 3")]
    [InlineData("L", "t.Cat = 0 AND t.K = 3 AND t.Other < t.M")]
    [InlineData("G", "t.Cat = 0 AND t.K = 3")]
    [InlineData("G", "t.Cat = 0")]
    [InlineData("L2", "t.Cat = 0 AND t.K = 3")]
    [InlineData("L3", "t.Cat = 0 AND t.Other = 1 AND t.K = 3")]
    [InlineData("LR", "t.Left5 = 1 AND t.Right5 = 1 AND t.M = 3")]
    [InlineData("RL", "t.Left5 = 1 AND t.Right5 = 1 AND t.M = 3")]
    [InlineData("C", "t.D4 = t.D7")]
    [InlineData("C", "t.D4 <> t.D7")]
    [InlineData("C", "t.D4 < t.D7")]
    [InlineData("C", "t.D4 >= t.D7")]
    [InlineData("C", "t.D10 = t.D1000")]
    [InlineData("C", "t.U = t.D4")]
    [InlineData("C", "t.N = t.D7")]
    [InlineData("C", "t.N < t.D7")]
    public Task LegacyEstimatorShapesMatchServer(string table, string predicate) =>
        AssertHintedAsync(table, predicate, "FORCE_LEGACY_CARDINALITY_ESTIMATION", CardinalityModelOptions.Legacy());

    [Theory]
    [InlineData("L", "t.Cat = 0 AND t.K = 3 AND t.Other = 1", "ASSUME_MIN_SELECTIVITY_FOR_FILTER_ESTIMATES", 170, FilterCombinationStrategy.MinSelectivity)]
    [InlineData("L", "t.Cat = 0 AND t.K = 3 AND t.Other = 1", "ASSUME_FULL_INDEPENDENCE_FOR_FILTER_ESTIMATES", 170, FilterCombinationStrategy.Independence)]
    [InlineData("L", "t.Cat = 0 AND t.K = 3", "QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_120", 120, FilterCombinationStrategy.ExponentialBackoff)]
    [InlineData("LR", "t.Left5 = 1 AND t.M = 3", "QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_120", 120, FilterCombinationStrategy.ExponentialBackoff)]
    public Task NewEstimatorHintedShapesMatchServer(string table, string predicate, string hint, int level, FilterCombinationStrategy strategy) =>
        AssertHintedAsync(table, predicate, hint, CardinalityModelOptions.New(level) with { FilterStrategy = strategy });

    private async Task AssertHintedAsync(string table, string predicate, string hint, CardinalityModelOptions options)
    {
        var connStr = database.ConnectionString;
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var sql = $"SELECT 1 AS c FROM dbo.{table} t WHERE {predicate}";
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT('{hint}'));");

        AssertSameRows(server, JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, options));
    }

    private async Task<(double Server, double Ours)> EstimateBothAsync(string table, string predicate)
    {
        var connStr = database.ConnectionString;
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var sql = $"SELECT 1 AS c FROM dbo.{table} t WHERE {predicate}";
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE);");
        return (server, JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.From(catalog)));
    }

    private static void AssertSameRows(double server, double ours) =>
        Assert.InRange(ours, server * (1.0 - RelativePrecision) - 0.01, server * (1.0 + RelativePrecision) + 0.01);
}
