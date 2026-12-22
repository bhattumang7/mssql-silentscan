using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Parsing;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;
using static SilentScan.Tests.Integration.ShowplanCostOracle;

namespace SilentScan.Tests.Integration;

public sealed class LoopJoinCostDatabase : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public string Name { get; } = $"{nameof(LoopJoinCostFormulaOracleTests)}_{Guid.NewGuid():N}";

    public string RestoreSizes { get; private set; } = "";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(Name);
        await new DatabaseProvisioner(Options).SetCompatibilityLevelAsync(Name, 170);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.A (Id INT NOT NULL, K INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
            GO
            CREATE TABLE dbo.B (Id INT NOT NULL, K INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
            GO
            CREATE TABLE dbo.C (Id INT NOT NULL, K INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
            GO
            CREATE TABLE dbo.D (Id INT NOT NULL, K INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
            GO
            CREATE INDEX IX_D_Id ON dbo.D (Id);
            GO
            CREATE TABLE dbo.F (K INT NOT NULL, Id INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
            GO
            CREATE TABLE dbo.G (Id INT NOT NULL, K INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
            GO
            CREATE TABLE dbo.H (Id INT NOT NULL, K INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
            GO
            CREATE TABLE dbo.I (Id INT NOT NULL, K INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
            GO
            CREATE TABLE dbo.J (Id INT NOT NULL, K INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
            GO
            CREATE TABLE dbo.P (Id INT NOT NULL, K INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
            GO
            CREATE TABLE dbo.Q (Id INT NOT NULL, K INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
            GO
            CREATE TABLE dbo.R (Id INT NOT NULL, K INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
            GO
            CREATE TABLE dbo.S (Id INT NOT NULL, K INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
            GO
            CREATE TABLE dbo.U (Id INT NOT NULL, K INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
            GO
            CREATE TABLE dbo.V (Id INT NOT NULL, K INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
            GO
            CREATE TABLE dbo.W (Id INT NOT NULL, K INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
            GO
            CREATE TABLE dbo.X (Id INT NOT NULL, K INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
            GO
            WITH N AS (SELECT TOP (10) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.A(Id, K) SELECT n, n FROM N;
            GO
            WITH N AS (SELECT TOP (10) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.B(Id, K) SELECT n, n FROM N;
            GO
            WITH N AS (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.C(Id, K) SELECT n, n % 100 FROM N;
            GO
            WITH N AS (SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.D(Id, K) SELECT n, n % 50 FROM N;
            GO
            WITH N AS (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.F(K, Id) SELECT CASE WHEN n % 2 = 0 THEN 1 ELSE n % 1000 + 2 END, n FROM N;
            GO
            WITH N AS (SELECT TOP (20) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.G(Id, K) SELECT n, n FROM N;
            GO
            WITH N AS (SELECT TOP (40) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.H(Id, K) SELECT n, n % 8 FROM N;
            GO
            WITH N AS (SELECT TOP (50) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.I(Id, K) SELECT n, n % 25 FROM N;
            GO
            WITH N AS (SELECT TOP (300) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.J(Id, K) SELECT n, n % 60 FROM N;
            GO
            WITH N AS (SELECT TOP (3) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.P(Id, K) SELECT n, n FROM N;
            GO
            WITH N AS (SELECT TOP (3) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.Q(Id, K) SELECT n, n FROM N;
            GO
            WITH N AS (SELECT TOP (7) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.R(Id, K) SELECT n, n FROM N;
            GO
            WITH N AS (SELECT TOP (7) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.S(Id, K) SELECT n, n FROM N;
            GO
            WITH N AS (SELECT TOP (40) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.U(Id, K) SELECT n, n FROM N;
            GO
            WITH N AS (SELECT TOP (300) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.V(Id, K) SELECT n, n FROM N;
            GO
            WITH N AS (SELECT TOP (25) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.W(Id, K) SELECT n, n FROM N;
            GO
            WITH N AS (SELECT TOP (25) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.X(Id, K) SELECT n, n FROM N;
            GO
            CREATE STATISTICS st_F_K ON dbo.F (K) WITH FULLSCAN;
            CREATE STATISTICS st_A_Id ON dbo.A (Id) WITH FULLSCAN;
            CREATE STATISTICS st_A_K ON dbo.A (K) WITH FULLSCAN;
            CREATE STATISTICS st_B_Id ON dbo.B (Id) WITH FULLSCAN;
            CREATE STATISTICS st_B_K ON dbo.B (K) WITH FULLSCAN;
            CREATE STATISTICS st_C_K ON dbo.C (K) WITH FULLSCAN;
            CREATE STATISTICS st_C_Id ON dbo.C (Id) WITH FULLSCAN;
            CREATE STATISTICS st_D_K ON dbo.D (K) WITH FULLSCAN;
            UPDATE STATISTICS dbo.A WITH FULLSCAN;
            UPDATE STATISTICS dbo.B WITH FULLSCAN;
            UPDATE STATISTICS dbo.C WITH FULLSCAN;
            UPDATE STATISTICS dbo.D WITH FULLSCAN;
            UPDATE STATISTICS dbo.F WITH FULLSCAN;
            CREATE STATISTICS st_G_K ON dbo.G (K) WITH FULLSCAN;
            CREATE STATISTICS st_G_Id ON dbo.G (Id) WITH FULLSCAN;
            UPDATE STATISTICS dbo.G WITH FULLSCAN;
            CREATE STATISTICS st_H_K ON dbo.H (K) WITH FULLSCAN;
            CREATE STATISTICS st_H_Id ON dbo.H (Id) WITH FULLSCAN;
            UPDATE STATISTICS dbo.H WITH FULLSCAN;
            CREATE STATISTICS st_I_K ON dbo.I (K) WITH FULLSCAN;
            CREATE STATISTICS st_I_Id ON dbo.I (Id) WITH FULLSCAN;
            UPDATE STATISTICS dbo.I WITH FULLSCAN;
            CREATE STATISTICS st_J_K ON dbo.J (K) WITH FULLSCAN;
            CREATE STATISTICS st_J_Id ON dbo.J (Id) WITH FULLSCAN;
            UPDATE STATISTICS dbo.J WITH FULLSCAN;
            CREATE STATISTICS st_P_K ON dbo.P (K) WITH FULLSCAN;
            CREATE STATISTICS st_P_Id ON dbo.P (Id) WITH FULLSCAN;
            UPDATE STATISTICS dbo.P WITH FULLSCAN;
            CREATE STATISTICS st_Q_K ON dbo.Q (K) WITH FULLSCAN;
            CREATE STATISTICS st_Q_Id ON dbo.Q (Id) WITH FULLSCAN;
            UPDATE STATISTICS dbo.Q WITH FULLSCAN;
            CREATE STATISTICS st_R_K ON dbo.R (K) WITH FULLSCAN;
            CREATE STATISTICS st_R_Id ON dbo.R (Id) WITH FULLSCAN;
            UPDATE STATISTICS dbo.R WITH FULLSCAN;
            CREATE STATISTICS st_S_K ON dbo.S (K) WITH FULLSCAN;
            CREATE STATISTICS st_S_Id ON dbo.S (Id) WITH FULLSCAN;
            UPDATE STATISTICS dbo.S WITH FULLSCAN;
            CREATE STATISTICS st_U_K ON dbo.U (K) WITH FULLSCAN;
            CREATE STATISTICS st_U_Id ON dbo.U (Id) WITH FULLSCAN;
            UPDATE STATISTICS dbo.U WITH FULLSCAN;
            CREATE STATISTICS st_V_K ON dbo.V (K) WITH FULLSCAN;
            CREATE STATISTICS st_V_Id ON dbo.V (Id) WITH FULLSCAN;
            UPDATE STATISTICS dbo.V WITH FULLSCAN;
            CREATE STATISTICS st_W_K ON dbo.W (K) WITH FULLSCAN;
            CREATE STATISTICS st_W_Id ON dbo.W (Id) WITH FULLSCAN;
            UPDATE STATISTICS dbo.W WITH FULLSCAN;
            CREATE STATISTICS st_X_K ON dbo.X (K) WITH FULLSCAN;
            CREATE STATISTICS st_X_Id ON dbo.X (Id) WITH FULLSCAN;
            UPDATE STATISTICS dbo.X WITH FULLSCAN;
            """,
            Name);
        await using var connection = new SqlConnection(Options.BuildConnectionString(Name));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT STRING_AGG(CONVERT(nvarchar(max), CONCAT('UPDATE STATISTICS dbo.', OBJECT_NAME(p.object_id),
                CASE WHEN p.index_id > 1 THEN CONCAT(' (', i.name, ')') END,
                ' WITH ROWCOUNT = ', p.row_count, ', PAGECOUNT = ', p.in_row_data_page_count, ';')), ' ') WITHIN GROUP (ORDER BY p.object_id, p.index_id)
            FROM sys.dm_db_partition_stats p
            JOIN sys.indexes i ON i.object_id = p.object_id AND i.index_id = p.index_id
            WHERE p.object_id IN (OBJECT_ID('dbo.B'), OBJECT_ID('dbo.D'));
            """;
        RestoreSizes = (string)(await command.ExecuteScalarAsync())!;
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(Name);
}

[Trait("Category", "Oracle")]
public sealed class LoopJoinCostFormulaOracleTests(LoopJoinCostDatabase database) : IClassFixture<LoopJoinCostDatabase>, IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = database.Name;

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => ExecuteAsync(Options.BuildConnectionString(_databaseName), database.RestoreSizes);

    private const string Hints = "OPTION (LOOP JOIN, FORCE ORDER, MAXDOP 1)";

    public static TheoryData<string, string> HeapJoins => new()
    {
        { "inner join equality", $"SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.K = b.K {Hints}" },
        { "cross join", $"SELECT a.Id, b.Id FROM dbo.A a CROSS JOIN dbo.B b {Hints}" },
        { "inequality residual", $"SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.K < b.K {Hints}" },
        { "two conjuncts", $"SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.K = b.K AND a.Id = b.Id {Hints}" },
        { "three conjuncts", $"SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.K = b.K AND a.Id = b.Id AND a.Pad = b.Pad {Hints}" },
        { "left outer join", $"SELECT a.Id, b.Id FROM dbo.A a LEFT JOIN dbo.B b ON a.K = b.K {Hints}" },
        { "semi join", $"SELECT a.Id FROM dbo.A a WHERE EXISTS (SELECT b.K FROM dbo.B b WHERE b.K = a.K) {Hints}" },
        { "anti semi join", $"SELECT a.Id FROM dbo.A a WHERE NOT EXISTS (SELECT b.K FROM dbo.B b WHERE b.K = a.K) {Hints}" },
        { "anti semi join larger outer", $"SELECT g.Id FROM dbo.G g WHERE NOT EXISTS (SELECT u.K FROM dbo.U u WHERE u.K = g.K) {Hints}" },
        { "anti semi join three distinct values", $"SELECT p.Id FROM dbo.P p WHERE NOT EXISTS (SELECT q.K FROM dbo.Q q WHERE q.K = p.K) {Hints}" },
        { "anti semi join seven distinct values", $"SELECT r.Id FROM dbo.R r WHERE NOT EXISTS (SELECT s.K FROM dbo.S s WHERE s.K = r.K) {Hints}" },
        { "anti semi join twenty five distinct values", $"SELECT w.Id FROM dbo.W w WHERE NOT EXISTS (SELECT x.K FROM dbo.X x WHERE x.K = w.K) {Hints}" },
        { "inner side filter", $"SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.K = b.K AND b.Id > 5 {Hints}" },
        { "larger outer", $"SELECT c.Id, b.Id FROM dbo.C c JOIN dbo.B b ON c.K = b.K {Hints}" },
    };

    [Theory]
    [MemberData(nameof(HeapJoins))]
    public async Task LoopJoinOverHeaps_MatchesShowplan(string label, string sql)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        await AssertJoinPlanMatchesAsync(cs, label, sql);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(-1000)]
    public async Task LoopJoinInnerAroundCachedPages_MatchesShowplan(int offset)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        var cached = CostModelContext.From(await new LiveCatalogReader(cs).ReadAsync(), statementMaxDop: 1).EstimatedPagesCached;
        var pages = (int)Math.Ceiling(cached) + offset;
        await ExecuteAsync(cs, $"UPDATE STATISTICS dbo.B WITH ROWCOUNT = 10, PAGECOUNT = {pages};");
        await AssertJoinPlanMatchesAsync(
            cs,
            $"inner pages {pages}",
            $"SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.K = b.K {Hints}");
    }

    private static async Task AssertJoinPlanMatchesAsync(string cs, string label, string sql)
    {
        var catalog = await new LiveCatalogReader(cs).ReadAsync();
        var parsed = SqlScriptParser.ParseText("oracle.sql", sql);
        Assert.False(parsed.HasErrors);
        var select = Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement>(
            ((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
        var result = CascadesEngine.Optimize(select, catalog, CardinalityModelOptions.New(170), CostModelContext.From(catalog, statementMaxDop: 1));
        Assert.NotNull(result.Plan);

        var plan = await GetPlanAsync(cs, sql);
        var serverOps = plan.Descendants(Ns + "RelOp").ToList();
        var nodes = new List<PhysicalPlanNode>();
        Flatten(result.Plan!, nodes);
        var relevant = nodes.Where(n => n.Kind is PhysicalOperatorKind.NestedLoopsJoin or PhysicalOperatorKind.TableScan or PhysicalOperatorKind.TableSpool or PhysicalOperatorKind.IndexSeek or PhysicalOperatorKind.Top or PhysicalOperatorKind.IndexSpool or PhysicalOperatorKind.Sort).ToList();
        var serverRelevant = serverOps.Where(o => o.Attribute("PhysicalOp")!.Value is "Nested Loops" or "Table Scan" or "Table Spool" or "Index Seek" or "Top" or "Index Spool" or "Sort").ToList();
        Assert.True(
            serverRelevant.Count == relevant.Count,
            $"{label}: server {string.Join(",", serverRelevant.Select(o => o.Attribute("PhysicalOp")!.Value))} vs SilentScan {string.Join(",", relevant.Select(n => $"{n.Kind}:{n.Cost.SubtreeCost:F6}"))}");
        var mismatches = new List<string>();
        for (var i = 0; i < relevant.Count; i++)
        {
            var name = $"{label} node {i} {relevant[i].Kind}";
            Check(mismatches, name + " cpu", relevant[i].Cost.CpuCost, D(serverRelevant[i], "EstimateCPU"));
            Check(mismatches, name + " io", relevant[i].Cost.IoCost, D(serverRelevant[i], "EstimateIO"));
            Check(mismatches, name + " subtree", relevant[i].Cost.SubtreeCost, D(serverRelevant[i], "EstimatedTotalSubtreeCost"));
            Check(mismatches, name + " rewinds", relevant[i].EstimatedRewinds, D(serverRelevant[i], "EstimateRewinds"));
            Check(mismatches, name + " rebinds", relevant[i].EstimatedRebinds, D(serverRelevant[i], "EstimateRebinds"));
        }

        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches));
    }

    private static void Check(List<string> mismatches, string label, double actual, double expected)
    {
        if (Math.Abs(actual - expected) > Math.Max(1e-6, expected * 1e-4))
        {
            mismatches.Add($"{label}: SilentScan={actual:F7}, SQLServer={expected:F7}");
        }
    }

    [Theory]
    [InlineData("SELECT a.Id, b.Id FROM dbo.A a CROSS JOIN dbo.B b", 10, 1, 400)]
    [InlineData("SELECT c.Id, b.Id FROM dbo.C c CROSS JOIN dbo.B b", 10, 1, 400)]
    [InlineData("SELECT a.Id, b.Id FROM dbo.A a CROSS JOIN dbo.B b", 1000, 1, 400)]
    [InlineData("SELECT a.Id, b.Id FROM dbo.A a CROSS JOIN dbo.B b WHERE a.Id = 1", 10, 1, 400)]
    public async Task LoopJoinInnerPageSweep_MatchesShowplan(string query, int rows, int fromPages, int toPages)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        var failures = new List<string>();
        for (var pages = fromPages; pages <= toPages; pages++)
        {
            await ExecuteAsync(cs, $"UPDATE STATISTICS dbo.B WITH ROWCOUNT = {rows}, PAGECOUNT = {pages};");
            try
            {
                await AssertJoinPlanMatchesAsync(cs, $"rows {rows} pages {pages}", $"{query} {Hints}");
            }
            catch (Exception ex)
            {
                failures.Add($"pages {pages}: {ex.Message.Replace('\n', ' ')}");
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures.Take(12)));
    }

    public static TheoryData<int, int, string> SpoolInners => new()
    {
        { 10, 157887, "SELECT a.Id, b.Id FROM dbo.A a CROSS JOIN dbo.B b" },
        { 10, 157888, "SELECT a.Id, b.Id FROM dbo.A a CROSS JOIN dbo.B b" },
        { 10, 157889, "SELECT a.Id, b.Id FROM dbo.A a CROSS JOIN dbo.B b" },
        { 10, 400000, "SELECT a.Id, b.Id FROM dbo.A a CROSS JOIN dbo.B b" },
        { 100, 200000, "SELECT a.Id, b.Id FROM dbo.A a CROSS JOIN dbo.B b" },
        { 1000, 200000, "SELECT a.Id, b.Id FROM dbo.A a CROSS JOIN dbo.B b" },
        { 100000, 200000, "SELECT a.Id, b.Id FROM dbo.A a CROSS JOIN dbo.B b" },
        { 10, 200000, "SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.K = b.K" },
        { 1000, 200000, "SELECT c.Id, b.Id FROM dbo.C c JOIN dbo.B b ON c.K = b.K" },
        { 1000, 200000, "SELECT a.Id, b.Id FROM dbo.A a LEFT JOIN dbo.B b ON a.K = b.K" },
        { 1000, 200000, "SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.K = b.K AND a.Id = b.Id" },
        { 100, 3, "SELECT c.Id, b.Id FROM dbo.C c JOIN dbo.B b ON c.K = b.K" },
        { 1000, 30, "SELECT c.Id, b.Id FROM dbo.C c JOIN dbo.B b ON c.K = b.K" },
        { 10, 1, "SELECT c.Id, b.Id FROM dbo.C c JOIN dbo.B b ON c.K = b.K" },
        { 5000, 100, "SELECT c.Id, b.Id FROM dbo.C c CROSS JOIN dbo.B b" },
        { 5000000, 2000000, "SELECT a.Id, b.Id FROM dbo.A a CROSS JOIN dbo.B b" },
        { 20000000, 2000000, "SELECT a.Id, b.Id FROM dbo.A a CROSS JOIN dbo.B b" },
        { 100000000, 2000000, "SELECT a.Id, b.Id FROM dbo.A a CROSS JOIN dbo.B b" },
        { 100000000, 2000000, "SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.K = b.K" },
        { 100000000, 2000000, "SELECT a.Id, b.Id FROM dbo.A a LEFT JOIN dbo.B b ON a.K = b.K" },
        { 100000000, 2000000, "SELECT a.Id, b.K FROM dbo.A a JOIN dbo.B b ON a.K = b.K AND a.Id = b.Id" },
    };

    [Theory]
    [InlineData(-5)]
    [InlineData(5)]
    [InlineData(2000)]
    public async Task LoopJoinSpoolAroundSegmentMemory_MatchesShowplan(int pagesFromSegment)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        var context = CostModelContext.From(await new LiveCatalogReader(cs).ReadAsync(), statementMaxDop: 1);
        const int rowsPerTempPage = 732;
        var rows = (long)Math.Floor((Math.Ceiling(context.AvailableMemoryBytes / 8192.0) + pagesFromSegment) * rowsPerTempPage);
        await ExecuteAsync(cs, $"UPDATE STATISTICS dbo.B WITH ROWCOUNT = {rows}, PAGECOUNT = 2000000;");
        await AssertJoinPlanMatchesAsync(cs, $"spool rows {rows}", $"SELECT a.Id, b.Id FROM dbo.A a CROSS JOIN dbo.B b {Hints}");
    }

    public static TheoryData<string> AntiSemiTopOverSeveralRows => new()
    {
        { "SELECT g.Id FROM dbo.G g WHERE NOT EXISTS (SELECT h.K FROM dbo.H h WHERE h.K = g.K)" },
        { "SELECT i.Id FROM dbo.I i WHERE NOT EXISTS (SELECT j.K FROM dbo.J j WHERE j.K = i.K)" },
        { "SELECT g.Id FROM dbo.G g WHERE EXISTS (SELECT h.K FROM dbo.H h WHERE h.K = g.K)" },
    };

    [Theory]
    [MemberData(nameof(AntiSemiTopOverSeveralRows))]
    public async Task AntiSemiJoinTopOverSeveralQualifyingRows_MatchesShowplan(string query)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        await AssertJoinPlanMatchesAsync(cs, "anti semi top several rows", $"{query} {Hints}");
    }

    public static TheoryData<string> UnmodelledAntiSemiTopShapes => new()
    {
        { "SELECT i.Id FROM dbo.I i WHERE NOT EXISTS (SELECT v.K FROM dbo.V v WHERE v.K = i.K)" },
        { "SELECT i.Id FROM dbo.I i WHERE EXISTS (SELECT j.K FROM dbo.J j WHERE j.K = i.K)" },
        { "SELECT g.Id FROM dbo.G g WHERE NOT EXISTS (SELECT h.K FROM dbo.H h WHERE h.K = g.K AND h.Id = g.Id)" },
        { "SELECT i.Id FROM dbo.I i WHERE NOT EXISTS (SELECT j.K FROM dbo.J j WHERE j.K = i.K AND j.Id = i.Id)" },
        { "SELECT h.Id FROM dbo.H h WHERE NOT EXISTS (SELECT g.K FROM dbo.G g WHERE g.K = h.K AND g.Id = h.Id)" },
    };

    [Theory(Skip = "The server plans an eager index spool under the Top for a larger inner or a lazy spool over a distinct sort of the inner for a semi join, and several correlated conjuncts need the outer distinct count over several columns, which is not proven against the engine; neither is modelled yet")]
    [MemberData(nameof(UnmodelledAntiSemiTopShapes))]
    public async Task AntiSemiJoinTopOverUnmodelledShapes_MatchesShowplan(string query)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        await AssertJoinPlanMatchesAsync(cs, "anti semi top unmodelled", $"{query} {Hints}");
    }

    public static TheoryData<int, int, string> EagerIndexSpoolInners => new()
    {
        { 1000, 200000, "SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.K < b.K" },
        { 1000, 200000, "SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.K >= b.K" },
    };

    [Theory]
    [MemberData(nameof(EagerIndexSpoolInners))]
    public async Task LoopJoinInnerThatNeedsEagerIndexSpool_MatchesShowplan(int rows, int pages, string query)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        await ExecuteAsync(cs, $"UPDATE STATISTICS dbo.B WITH ROWCOUNT = {rows}, PAGECOUNT = {pages};");
        await AssertJoinPlanMatchesAsync(cs, $"index spool rows {rows} pages {pages}", $"{query} {Hints}");
    }

    public static TheoryData<int, int, string> UnmodelledSpoolAlternatives => new()
    {
        { 1000, 200000, "SELECT a.Id FROM dbo.A a WHERE EXISTS (SELECT b.K FROM dbo.B b WHERE b.K = a.K)" },
    };

    [Theory(Skip = "The server plans a hash-distinct inner under a lazy spool for a semi join; that alternative is not modelled yet")]
    [MemberData(nameof(UnmodelledSpoolAlternatives))]
    public async Task LoopJoinInnerWithUnmodelledSpoolAlternative_MatchesShowplan(int rows, int pages, string query)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        await ExecuteAsync(cs, $"UPDATE STATISTICS dbo.B WITH ROWCOUNT = {rows}, PAGECOUNT = {pages};");
        await AssertJoinPlanMatchesAsync(cs, $"unmodelled rows {rows} pages {pages}", $"{query} {Hints}");
    }

    [Theory]
    [MemberData(nameof(SpoolInners))]
    public async Task LoopJoinInnerThatNeedsLazySpool_MatchesShowplan(int rows, int pages, string query)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        await ExecuteAsync(cs, $"UPDATE STATISTICS dbo.B WITH ROWCOUNT = {rows}, PAGECOUNT = {pages};");
        await AssertJoinPlanMatchesAsync(cs, $"spool rows {rows} pages {pages}", $"{query} {Hints}");
    }

    public static TheoryData<string> RowGoalJoins => new()
    {
        { "SELECT TOP (5) c.Id, a.Id FROM dbo.C c CROSS JOIN dbo.A a OPTION (LOOP JOIN, FORCE ORDER, MAXDOP 1)" },
        { "SELECT TOP (50) c.Id, a.Id FROM dbo.C c CROSS JOIN dbo.A a OPTION (LOOP JOIN, FORCE ORDER, MAXDOP 1)" },
        { "SELECT TOP (5000) c.Id, a.Id FROM dbo.C c CROSS JOIN dbo.A a OPTION (LOOP JOIN, FORCE ORDER, MAXDOP 1)" },
        { "SELECT TOP (5) c.Id, d.Id FROM dbo.C c JOIN dbo.D d ON c.K = d.K OPTION (LOOP JOIN, FORCE ORDER, MAXDOP 1)" },
        { "SELECT c.Id, a.Id FROM dbo.C c CROSS JOIN dbo.A a OPTION (FAST 7, LOOP JOIN, FORCE ORDER, MAXDOP 1)" },
        { "SELECT c.Id, a.Id FROM dbo.C c CROSS JOIN dbo.A a OPTION (FAST 1000, LOOP JOIN, FORCE ORDER, MAXDOP 1)" },
        { "SELECT TOP (5) a.Id, c.Id FROM dbo.A a CROSS JOIN dbo.C c OPTION (LOOP JOIN, FORCE ORDER, MAXDOP 1)" },
        { "SELECT TOP (500) a.Id, c.Id FROM dbo.A a JOIN dbo.C c ON a.K = c.K OPTION (LOOP JOIN, FORCE ORDER, MAXDOP 1)" },
    };

    [Theory]
    [MemberData(nameof(RowGoalJoins))]
    public async Task LoopJoinUnderRowGoal_MatchesShowplan(string query)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        await AssertJoinPlanMatchesAsync(cs, "row goal", query);
    }

    public static TheoryData<int, int, int, string> CorrelatedSeekInners => new()
    {
        { 3000, 40, 8, "SELECT a.Id, d.Id FROM dbo.A a JOIN dbo.D d ON a.K = d.Id" },
        { 3000, 40, 8, "SELECT c.Id, d.Id FROM dbo.C c JOIN dbo.D d ON c.Id = d.Id" },
        { 3000, 40, 8, "SELECT c.Id, d.Id FROM dbo.C c JOIN dbo.D d ON c.K = d.Id" },
        { 3000, 40, 8, "SELECT f.Id, d.Id FROM dbo.F f JOIN dbo.D d ON f.K = d.Id" },
        { 3000000, 40000, 10000, "SELECT a.Id, d.Id FROM dbo.A a JOIN dbo.D d ON a.K = d.Id" },
        { 3000000, 40000, 10000, "SELECT c.Id, d.Id FROM dbo.C c JOIN dbo.D d ON c.Id = d.Id" },
        { 3000000, 40000, 10000, "SELECT c.Id, d.Id FROM dbo.C c JOIN dbo.D d ON c.K = d.Id" },
        { 3000000, 40000, 10000, "SELECT f.Id, d.Id FROM dbo.F f JOIN dbo.D d ON f.K = d.Id" },
        { 300000000, 4000000, 1000000, "SELECT c.Id, d.Id FROM dbo.C c JOIN dbo.D d ON c.Id = d.Id" },
    };

    [Theory]
    [MemberData(nameof(CorrelatedSeekInners))]
    public async Task LoopJoinCorrelatedIndexSeekInner_MatchesShowplan(int rows, int tablePages, int indexPages, string query)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        await ExecuteAsync(cs, $"UPDATE STATISTICS dbo.D WITH ROWCOUNT = {rows}, PAGECOUNT = {tablePages};");
        await ExecuteAsync(cs, $"UPDATE STATISTICS dbo.D (IX_D_Id) WITH ROWCOUNT = {rows}, PAGECOUNT = {indexPages};");
        await AssertJoinPlanMatchesAsync(cs, $"seek rows {rows} index pages {indexPages}", $"{query} {Hints}");
    }

    [Theory]
    [InlineData("correlated join after a join", "SELECT a.Id, d.Id FROM dbo.A a CROSS JOIN dbo.P p JOIN dbo.D d ON p.K = d.Id")]
    [InlineData("correlated join inside an uncorrelated inner", "SELECT a.Id, d.Id FROM dbo.A a CROSS JOIN (dbo.P p JOIN dbo.D d ON p.K = d.Id)")]
    [InlineData("correlated join inside a joined inner", "SELECT a.Id, d.Id FROM dbo.A a JOIN (dbo.P p JOIN dbo.D d ON p.K = d.Id) ON a.K = p.Id")]
    public async Task LoopJoinNestedCorrelatedSeek_MatchesShowplan(string label, string query)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        await AssertJoinPlanMatchesAsync(cs, label, $"{query} {Hints}");
    }

    [Theory]
    [InlineData(10, 200000, "SELECT a.Id, b.Id FROM dbo.A a CROSS JOIN dbo.B b")]
    [InlineData(1000, 200000, "SELECT c.Id, b.Id FROM dbo.C c JOIN dbo.B b ON c.K = b.K")]
    [InlineData(1000, 30, "SELECT c.Id, b.Id FROM dbo.C c JOIN dbo.B b ON c.K = b.K")]
    public async Task LoopJoinWithoutPerformanceSpool_MatchesShowplan(int rows, int pages, string query)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        await ExecuteAsync(cs, $"UPDATE STATISTICS dbo.B WITH ROWCOUNT = {rows}, PAGECOUNT = {pages};");
        await AssertJoinPlanMatchesAsync(cs, $"no spool rows {rows} pages {pages}", $"{query} OPTION (LOOP JOIN, FORCE ORDER, MAXDOP 1, NO_PERFORMANCE_SPOOL)");
    }

    [Theory]
    [InlineData("SELECT a.Id, d.Id FROM dbo.A a CROSS JOIN (dbo.P p JOIN dbo.D d ON p.K = d.Id)")]
    [InlineData("SELECT a.Id, d.Id FROM dbo.A a JOIN (dbo.P p JOIN dbo.D d ON p.K = d.Id) ON a.K = p.Id")]
    [InlineData("SELECT a.Id, d.Id FROM dbo.A a CROSS JOIN (dbo.R r CROSS JOIN (dbo.P p JOIN dbo.D d ON p.K = d.Id))")]
    public async Task LoopJoinRepeatedInnerJoinWithoutSpool_MatchesShowplan(string query)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        await AssertJoinPlanMatchesAsync(cs, "repeated inner join", $"{query} OPTION (LOOP JOIN, FORCE ORDER, MAXDOP 1, NO_PERFORMANCE_SPOOL)");
    }

    [Theory(Skip = "An aggregate or sort on a repeated inner side has no rewind and rebind cost lines yet and does not pass the loop join context to its child")]
    [InlineData("SELECT a.Id, g.K FROM dbo.A a CROSS JOIN (SELECT p.K, COUNT(*) AS n FROM dbo.P p GROUP BY p.K) g")]
    public async Task LoopJoinRepeatedInnerAggregateWithoutSpool_MatchesShowplan(string query)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        await AssertJoinPlanMatchesAsync(cs, "repeated inner aggregate", $"{query} OPTION (LOOP JOIN, FORCE ORDER, MAXDOP 1, NO_PERFORMANCE_SPOOL)");
    }

    [Theory(Skip = "The server pushes the outer join condition down into the scan inside the inner join and runs that join as an apply; the tool does not rewrite an outer join over a join that way yet")]
    [InlineData("SELECT a.Id, q.Id FROM dbo.A a LEFT JOIN (dbo.P p LEFT JOIN dbo.Q q ON p.K = q.K) ON a.K = p.K")]
    public async Task LoopJoinPushedOuterJoinCondition_MatchesShowplan(string query)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        await AssertJoinPlanMatchesAsync(cs, "pushed outer join condition", $"{query} OPTION (LOOP JOIN, FORCE ORDER, MAXDOP 1, NO_PERFORMANCE_SPOOL)");
    }

    [Theory]
    [InlineData("SELECT a.Id FROM dbo.A a OPTION (MAXDOP 1)")]
    [InlineData("SELECT TOP (5) c.Id FROM dbo.C c OPTION (MAXDOP 1)")]
    [InlineData("SELECT c.K, COUNT(*) FROM dbo.C c GROUP BY c.K OPTION (MAXDOP 1)")]
    public async Task HeapScan_MatchesShowplan(string sql)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(cs).ReadAsync();
        var parsed = SqlScriptParser.ParseText("oracle.sql", sql);
        Assert.False(parsed.HasErrors);
        var select = Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement>(
            ((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
        var result = CascadesEngine.Optimize(select, catalog, CardinalityModelOptions.New(170), CostModelContext.From(catalog, statementMaxDop: 1));
        var plan = await GetPlanAsync(cs, sql);
        var nodes = new List<PhysicalPlanNode>();
        Flatten(result.Plan!, nodes);
        var scan = Assert.Single(nodes, n => n.Kind == PhysicalOperatorKind.TableScan);
        var serverScan = Assert.Single(plan.Descendants(Ns + "RelOp"), o => o.Attribute("PhysicalOp")!.Value == "Table Scan");
        AssertClose("cpu", scan.Cost.CpuCost, D(serverScan, "EstimateCPU"));
        AssertClose("io", scan.Cost.IoCost, D(serverScan, "EstimateIO"));
        AssertClose("subtree", scan.Cost.SubtreeCost, D(serverScan, "EstimatedTotalSubtreeCost"));
    }

    private static void Flatten(PhysicalPlanNode node, List<PhysicalPlanNode> into)
    {
        into.Add(node);
        foreach (var child in node.Children)
        {
            Flatten(child, into);
        }
    }
}
