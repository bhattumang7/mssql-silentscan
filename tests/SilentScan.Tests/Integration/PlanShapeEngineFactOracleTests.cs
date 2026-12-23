using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Parsing;
using SilentScan.Tests.Support;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class PlanShapeEngineFactOracleTests : OracleTestFixture
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;

    protected override string Ddl => """
        CREATE TABLE dbo.Src (Id INT PRIMARY KEY, K INT NOT NULL);
        INSERT INTO dbo.Src SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects a, sys.all_objects b;
        GO
        CREATE TABLE dbo.RlNoIdx (Id INT PRIMARY KEY, TenantId INT NOT NULL, Pad CHAR(100) DEFAULT 'x');
        CREATE TABLE dbo.RlIdx (Id INT PRIMARY KEY, TenantId INT NOT NULL, Pad CHAR(100) DEFAULT 'x');
        INSERT INTO dbo.RlNoIdx (Id, TenantId) SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 100 FROM sys.all_objects a, sys.all_objects b;
        INSERT INTO dbo.RlIdx (Id, TenantId) SELECT Id, TenantId FROM dbo.RlNoIdx;
        CREATE INDEX IX_RlIdx_Tenant ON dbo.RlIdx(TenantId);
        GO
        CREATE SCHEMA sec;
        GO
        CREATE FUNCTION sec.fn(@TenantId INT) RETURNS TABLE WITH SCHEMABINDING AS RETURN SELECT 1 AS ok WHERE @TenantId = CAST(SESSION_CONTEXT(N'tid') AS INT);
        GO
        CREATE SECURITY POLICY sec.pol
            ADD FILTER PREDICATE sec.fn(TenantId) ON dbo.RlNoIdx,
            ADD FILTER PREDICATE sec.fn(TenantId) ON dbo.RlIdx
            WITH (STATE = ON);
        GO
        CREATE TABLE dbo.Fp (Id INT PRIMARY KEY, Status INT NOT NULL, K INT NOT NULL);
        INSERT INTO dbo.Fp SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), CASE WHEN ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 100 = 0 THEN 1 ELSE 0 END, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects a, sys.all_objects b;
        CREATE INDEX IX_Fp ON dbo.Fp(K) WHERE Status = 1;
        GO
        CREATE TABLE dbo.Ansi (Id INT PRIMARY KEY, S VARCHAR(10) NOT NULL, K INT NOT NULL);
        INSERT INTO dbo.Ansi SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 'a', ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects a, sys.all_objects b;
        CREATE INDEX IX_Ansi ON dbo.Ansi(K) WHERE S = 'a';
        GO
        CREATE TABLE dbo.E1 (Id INT PRIMARY KEY);
        CREATE TABLE dbo.E2 (Id INT PRIMARY KEY);
        CREATE TABLE dbo.E3 (Id INT PRIMARY KEY);
        GO
        CREATE VIEW dbo.VE1 AS SELECT a.Id FROM dbo.E1 a JOIN dbo.E2 b ON a.Id = b.Id;
        GO
        CREATE VIEW dbo.VE2 AS SELECT v.Id FROM dbo.VE1 v JOIN dbo.E3 c ON v.Id = c.Id;
        GO
        CREATE TABLE dbo.Big (Id INT PRIMARY KEY, V INT NOT NULL);
        INSERT INTO dbo.Big SELECT TOP (200000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 1 FROM sys.all_objects a, sys.all_objects b, sys.all_objects c;
        GO
        CREATE FUNCTION dbo.Su(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END;
        GO
        CREATE VIEW dbo.VSu AS SELECT Id, dbo.Su(V) AS W FROM dbo.Big;
        GO
        CREATE VIEW dbo.VPlain AS SELECT Id, V + 1 AS W FROM dbo.Big;
        GO
        CREATE FUNCTION dbo.Loop(@x INT) RETURNS INT AS BEGIN DECLARE @i INT = 0; WHILE @i < 0 SET @i += 1; RETURN @x + 1; END;
        GO
        CREATE VIEW dbo.VLoop AS SELECT Id, dbo.Loop(V) AS W FROM dbo.Big;
        GO
        ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 130;
        GO
        CREATE FUNCTION dbo.MsSmall() RETURNS @t TABLE (Id INT, V INT) AS BEGIN INSERT @t VALUES (1, 1), (2, 2); RETURN; END;
        GO
        CREATE FUNCTION dbo.MsBig() RETURNS @t TABLE (Id INT, V INT) AS BEGIN INSERT @t SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 1 FROM sys.all_objects a, sys.all_objects b; RETURN; END;
        GO
        CREATE VIEW dbo.VMsSmall AS SELECT Id, V FROM dbo.MsSmall();
        GO
        CREATE VIEW dbo.VMsBig AS SELECT Id, V FROM dbo.MsBig();
        GO
        CREATE VIEW dbo.VMsNested AS SELECT Id, V FROM dbo.VMsBig;
        GO
        CREATE TABLE dbo.OrdA (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL);
        CREATE TABLE dbo.OrdC (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL);
        CREATE TABLE dbo.OrdD (id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, k INT NOT NULL);
        INSERT dbo.OrdA (k) SELECT TOP (1000) CASE WHEN n <= 500 THEN 1 WHEN n <= 800 THEN 2 ELSE 3 END FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns x CROSS JOIN sys.all_columns y) AS s ORDER BY n;
        INSERT dbo.OrdC (k) SELECT TOP (60) CASE WHEN n <= 10 THEN 1 WHEN n <= 30 THEN 2 ELSE 3 END FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns) AS s ORDER BY n;
        INSERT dbo.OrdD (k) SELECT TOP (550) CASE WHEN n <= 50 THEN 2 ELSE 4 END FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns x CROSS JOIN sys.all_columns y) AS s ORDER BY n;
        CREATE STATISTICS ST_OrdA ON dbo.OrdA (k) WITH FULLSCAN;
        CREATE STATISTICS ST_OrdC ON dbo.OrdC (k) WITH FULLSCAN;
        CREATE STATISTICS ST_OrdD ON dbo.OrdD (k) WITH FULLSCAN;
        GO
        CREATE TABLE dbo.SemiL (Id INT NOT NULL PRIMARY KEY, K INT NOT NULL);
        CREATE TABLE dbo.SemiR (Id INT NOT NULL PRIMARY KEY, K INT NOT NULL);
        INSERT dbo.SemiL SELECT TOP (1000) n, n % 50 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns x CROSS JOIN sys.all_columns y) AS s ORDER BY n;
        INSERT dbo.SemiR SELECT TOP (500) n * 2, n % 50 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns x CROSS JOIN sys.all_columns y) AS s ORDER BY n;
        UPDATE STATISTICS dbo.SemiL WITH FULLSCAN;
        UPDATE STATISTICS dbo.SemiR WITH FULLSCAN;
        GO
        CREATE TABLE dbo.OrdP (id INT NOT NULL PRIMARY KEY);
        CREATE TABLE dbo.OrdCh (id INT NOT NULL PRIMARY KEY, pid INT NOT NULL REFERENCES dbo.OrdP (id));
        CREATE TABLE dbo.OrdL (id INT NOT NULL PRIMARY KEY, chid INT NOT NULL);
        GO
        """;


    private static double FenceEstimate(System.Xml.Linq.XDocument plan) =>
        ShowPlan.EstimatedRows(ShowPlan.Ops(plan, "Table-valued function").First());

    [Fact]
    [Trait("Rule", FindingRuleIds.SecurityPredicateIndexRuleId)]
    public async Task FilterPredicateOnUnindexedColumn_ScansTheTable_IndexedControlSeeks()
    {
        const string setup = "EXEC sp_set_session_context 'tid', 7;";

        var scan = await PlanInSessionAsync(setup, "SELECT Id FROM dbo.RlNoIdx;");
        var seek = await PlanInSessionAsync(setup, "SELECT Id FROM dbo.RlIdx;");

        Assert.DoesNotContain("Index Seek", ShowPlan.PhysicalOpsOnTable(scan, "RlNoIdx"));
        Assert.Contains("Clustered Index Scan", ShowPlan.PhysicalOpsOnTable(scan, "RlNoIdx"));
        Assert.Contains("Index Seek", ShowPlan.PhysicalOpsOnTable(seek, "RlIdx"));
        Assert.Contains("IX_RlIdx_Tenant", ShowPlan.IndexNames(seek));
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.TvfFenceNestedUnderViewOrTvfRuleId)]
    public async Task MultiStatementTvfBehindViews_KeepsTheSameFixedEstimate()
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 130;");
        var small = await PlanInSessionAsync(string.Empty, "SELECT Id FROM dbo.VMsSmall;");
        var big = await PlanInSessionAsync(string.Empty, "SELECT Id FROM dbo.VMsBig;");
        var nested = await PlanInSessionAsync(string.Empty, "SELECT Id FROM dbo.VMsNested;");

        Assert.Equal(100, FenceEstimate(small));
        Assert.Equal(100, FenceEstimate(big));
        Assert.Equal(100, FenceEstimate(nested));
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.TvfFenceNestedUnderViewOrTvfRuleId)]
    public async Task MultiStatementTvfBehindAView_GetsItsRealRowCountAtCompat160ThroughInterleavedExecution()
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 160;");

        var planXml = await CaptureActualPlanAsync("SELECT s.Id FROM dbo.Src s JOIN dbo.VMsBig v ON v.Id = s.Id;");

        Assert.Contains("ContainsInterleavedExecutionCandidates=\"1\"", planXml);
        Assert.Matches("PhysicalOp=\"Table-valued function\"[^>]*EstimateRows=\"5000\"", planXml);
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.TvfFenceNestedUnderViewOrTvfRuleId)]
    public async Task MultiStatementTvfBehindAView_KeepsTheFixedEstimateAtCompat160WhenInterleavedExecutionIsSwitchedOff()
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 160;");
        await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION SET INTERLEAVED_EXECUTION_TVF = OFF;");

        var planXml = await CaptureActualPlanAsync("SELECT s.Id FROM dbo.Src s JOIN dbo.VMsBig v ON v.Id = s.Id;");

        Assert.DoesNotMatch("PhysicalOp=\"Table-valued function\"[^>]*EstimateRows=\"5000\"", planXml);
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.ScalarUdfNestedUnderViewOrTvfRuleId)]
    public async Task ScalarUdfInsideView_ForcesSerialPlanAtCompat140_PlainViewControlCanGoParallel()
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 140;");

        var udf = await PlanInSessionAsync(string.Empty, "SELECT SUM(W) FROM dbo.VSu OPTION (RECOMPILE);");
        var plain = await PlanInSessionAsync(string.Empty, "SELECT SUM(W) FROM dbo.VPlain OPTION (RECOMPILE);");

        Assert.Equal("TSQLUserDefinedFunctionsNotParallelizable", ShowPlan.NonParallelPlanReason(udf));
        Assert.NotEqual("TSQLUserDefinedFunctionsNotParallelizable", ShowPlan.NonParallelPlanReason(plain));
    }

    [Theory]
    [Trait("Rule", FindingRuleIds.ScalarUdfNestedUnderViewOrTvfRuleId)]
    [InlineData(140, "VSu", true)]
    [InlineData(160, "VSu", false)]
    [InlineData(160, "VLoop", true)]
    public async Task ViewWithAUdfColumnKeepsTheQuerySerialOnlyWhileTheFunctionIsNotInlined(int compatibilityLevel, string view, bool forcedSerial)
    {
        await ExecuteAsync($"ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = {compatibilityLevel};");

        var udf = await PlanInSessionAsync(string.Empty, $"SELECT SUM(CAST(Id AS BIGINT)) FROM dbo.{view} OPTION (RECOMPILE);");
        var plain = await PlanInSessionAsync(string.Empty, "SELECT SUM(CAST(Id AS BIGINT)) FROM dbo.VPlain OPTION (RECOMPILE);");

        Assert.Equal(forcedSerial, ShowPlan.NonParallelPlanReason(udf) == "TSQLUserDefinedFunctionsNotParallelizable");
        Assert.NotEqual("TSQLUserDefinedFunctionsNotParallelizable", ShowPlan.NonParallelPlanReason(plain));
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.UnindexedTempTableUsageFilteredInWhereRuleId)]
    public async Task UnindexedTempTableFilter_Scans_IndexedTempTableSeeks()
    {
        const string setup = "SELECT * INTO #t1 FROM dbo.Src; SELECT * INTO #t2 FROM dbo.Src; CREATE INDEX IX_t2 ON #t2(K);";

        var unindexed = await PlanInSessionAsync(setup, "SELECT Id FROM #t1 WHERE K = 42;");
        var indexed = await PlanInSessionAsync(setup, "SELECT Id FROM #t2 WHERE K = 42;");

        Assert.Empty(ShowPlan.IndexNames(unindexed));
        Assert.DoesNotContain("Index Seek", ShowPlan.PhysicalOps(unindexed));
        Assert.Contains("IX_t2", ShowPlan.IndexNames(indexed));
        Assert.Contains("Index Seek", ShowPlan.PhysicalOps(indexed));
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.UnindexedTempTableUsageFilteredInWhereRuleId)]
    [Trait("Rule", FindingRuleIds.UnindexedTempTableUsageJoinOperandRuleId)]
    public async Task UnindexedTempTableFilterCorrelatedToAnOuterRow_BuildsAnIndexSpoolOverAFullScan_ConstantFilterControlJustScans()
    {
        const string setup = "SELECT * INTO #t1 FROM dbo.Src; SELECT * INTO #t2 FROM dbo.Src;";

        var correlated = await PlanInSessionAsync(setup, "SELECT s.Id, x.Id FROM #t2 s CROSS APPLY (SELECT TOP (1) b.Id FROM #t1 b WHERE b.K = s.K ORDER BY b.Id) x;");
        var constant = await PlanInSessionAsync(setup, "SELECT s.Id, x.Id FROM #t2 s CROSS APPLY (SELECT TOP (1) b.Id FROM #t1 b WHERE b.K = 7 ORDER BY b.Id) x;");

        Assert.Contains("Index Spool", ShowPlan.PhysicalOps(correlated));
        Assert.Contains("Table Scan", ShowPlan.PhysicalOpsOnTable(correlated, "#t1"));
        Assert.DoesNotContain("Index Seek", ShowPlan.PhysicalOpsOnTable(correlated, "#t1"));
        Assert.DoesNotContain("Index Spool", ShowPlan.PhysicalOps(constant));
        Assert.Contains("Table Scan", ShowPlan.PhysicalOpsOnTable(constant, "#t1"));
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.UnindexedTempTableUsageFilteredInWhereRuleId)]
    public async Task IndexCreatedByDynamicSqlOnAnOuterTempTable_IsUsedByLaterStatements()
    {
        const string setup = "SELECT * INTO #t1 FROM dbo.Src; EXEC('CREATE INDEX IX_dyn ON #t1(K)');";

        var plan = await PlanInSessionAsync(setup, "SELECT Id FROM #t1 WHERE K = 42;");

        Assert.Contains("IX_dyn", ShowPlan.IndexNames(plan));
        Assert.Contains("Index Seek", ShowPlan.PhysicalOps(plan));
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.FilteredIndexParameterMismatchRuleId)]
    public async Task FilteredIndexIsUsedForLiteralButNotForVariable()
    {
        var literal = await PlanInSessionAsync(string.Empty, "SELECT K FROM dbo.Fp WHERE Status = 1;");
        var variable = await PlanInSessionAsync(string.Empty, "DECLARE @s INT = 1; SELECT K FROM dbo.Fp WHERE Status = @s;");

        Assert.Contains("IX_Fp", ShowPlan.IndexNames(literal));
        Assert.DoesNotContain("IX_Fp", ShowPlan.IndexNames(variable));
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.FilteredIndexParameterMismatchRuleId)]
    public async Task FilteredIndexIsUsedForAVariableWhenTheStatementRecompiles()
    {
        var recompiled = await CaptureActualPlanAsync("DECLARE @s INT = 1; SELECT K FROM dbo.Fp WHERE Status = @s OPTION (RECOMPILE);");
        var plain = await CaptureActualPlanAsync("DECLARE @s INT = 1; SELECT K FROM dbo.Fp WHERE Status = @s;");

        Assert.DoesNotContain("UnmatchedIndexes", recompiled);
        Assert.Contains("<IndexScan", recompiled);
        Assert.Contains("Index=\"[IX_Fp]\"", recompiled);
        Assert.Contains("UnmatchedIndexes", plain);
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.SetOptionAnsiPaddingOffBlocksIndexedFeatureRuleId)]
    public async Task FilteredIndexIsIgnoredUnderAnsiPaddingOff_UsedUnderOn()
    {
        const string probe = "SELECT K FROM dbo.Ansi WHERE S = 'a' AND K = 5;";

        var on = await PlanInSessionAsync("SET ANSI_PADDING ON;", probe);
        var off = await PlanInSessionAsync("SET ANSI_PADDING OFF;", probe);

        Assert.Contains("IX_Ansi", ShowPlan.IndexNames(on));
        Assert.DoesNotContain("IX_Ansi", ShowPlan.IndexNames(off));
    }

    [Theory]
    [InlineData("SELECT a.Id FROM dbo.Src a INNER LOOP JOIN dbo.Big b ON b.Id = a.K;")]
    [InlineData("SELECT a.Id FROM dbo.Src a INNER HASH JOIN dbo.Big b ON b.Id = a.K;")]
    [InlineData("SELECT a.Id FROM dbo.Src a INNER MERGE JOIN dbo.Big b ON b.Id = a.K;")]
    [InlineData("SELECT a.Id FROM dbo.Big b INNER LOOP JOIN dbo.Src a ON b.Id = a.K;")]
    [InlineData("SELECT a.Id FROM dbo.Src a INNER HASH JOIN dbo.Big b ON b.Id = a.K INNER LOOP JOIN dbo.E1 e ON e.Id = a.Id;")]
    [InlineData("SELECT a.Id FROM dbo.Src a LEFT HASH JOIN dbo.Big b ON b.Id = a.K OPTION (HASH JOIN, LOOP JOIN);")]
    public async Task LocalJoinHintPlansTheServersJoinOperators(string statement)
    {
        var catalog = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();
        var parsed = SqlScriptParser.ParseText("test.sql", statement);
        var bound = SqlAlgebrizer.Bind(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0], catalog);
        var result = CascadesEngine.OptimizeRelOp(
            QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog),
            bound.ColRefs,
            CardinalityModelOptions.From(catalog),
            CostModelContext.From(catalog),
            hints: bound.QueryHints,
            catalog: catalog);
        var server = await PlanInSessionAsync(string.Empty, statement);

        Assert.True(result.Plan is not null, result.UnmodeledReason ?? "no plan");
        Assert.Equal(
            ShowPlan.PhysicalOps(server).Where(static op => op is "Nested Loops" or "Hash Match" or "Merge Join"),
            JoinOperators(result.Plan!));
    }

    [Theory]
    [InlineData("SELECT a.id, (SELECT MAX(d.k) FROM dbo.OrdD d WHERE d.k = a.k) FROM dbo.OrdA a JOIN dbo.OrdC c ON c.k = a.k;")]
    [InlineData("SELECT a.id, x.k FROM dbo.OrdA a JOIN dbo.OrdC c ON c.k = a.k OUTER APPLY (SELECT TOP (1) d.k FROM dbo.OrdD d WHERE d.k < a.k ORDER BY d.k) x;")]
    [InlineData("SELECT a.id, x.k FROM dbo.OrdA a JOIN dbo.OrdC c ON c.k = a.k CROSS APPLY (SELECT TOP (1) d.k FROM dbo.OrdD d WHERE d.k < a.k ORDER BY d.k) x;")]
    [InlineData("SELECT ch.id, l.id FROM dbo.OrdCh ch JOIN dbo.OrdL l ON l.chid = ch.id JOIN dbo.OrdP p ON p.id = ch.pid;")]
    [InlineData("SELECT a.id, d.id, c.id FROM dbo.OrdA a JOIN dbo.OrdD d ON d.k = a.k JOIN dbo.OrdC c ON c.k = a.k;")]
    [InlineData("SELECT ch.id, l.id FROM dbo.OrdP p CROSS JOIN dbo.OrdL l JOIN dbo.OrdCh ch ON l.chid = ch.id AND ch.pid = p.id;")]
    public async Task EachJoinOfThePlanReadsTheTablesTheServersJoinReads(string statement)
    {
        var catalog = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();
        var parsed = SqlScriptParser.ParseText("test.sql", statement);
        var bound = SqlAlgebrizer.Bind(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0], catalog);
        var result = CascadesEngine.OptimizeRelOp(
            QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog),
            bound.ColRefs,
            CardinalityModelOptions.From(catalog),
            CostModelContext.From(catalog),
            hints: bound.QueryHints,
            catalog: catalog);
        var server = await PlanInSessionAsync(string.Empty, statement);

        Assert.True(result.Plan is not null, result.UnmodeledReason ?? "no plan");
        Assert.Equal(
            server.Descendants(ShowPlan.Ns + "RelOp")
                .Where(static op => (string?)op.Attribute("PhysicalOp") is "Nested Loops" or "Hash Match" or "Merge Join")
                .Where(static op => ((string?)op.Attribute("LogicalOp"))?.Contains("Join", StringComparison.Ordinal) == true)
                .Select(static op => TableList(op.Descendants(ShowPlan.Ns + "Object")
                    .Select(static table => ((string?)table.Attribute("Table"))!.Trim('[', ']'))))
                .Order(StringComparer.Ordinal),
            JoinTables(result.Plan!).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("SELECT l.Id FROM dbo.SemiL l WHERE l.Id <= 500 AND NOT EXISTS (SELECT 1 FROM dbo.SemiR r WHERE r.Id = l.Id);")]
    [InlineData("SELECT l.Id FROM dbo.SemiL l WHERE l.Id <= 500 AND EXISTS (SELECT 1 FROM dbo.SemiR r WHERE r.Id = l.Id);")]
    [InlineData("SELECT l.Id FROM dbo.SemiL l WHERE NOT EXISTS (SELECT 1 FROM dbo.SemiR r WHERE r.K = l.K);")]
    public async Task SemiJoinsTakeTheSideTheServerTakes(string statement)
    {
        var catalog = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();
        var parsed = SqlScriptParser.ParseText("test.sql", statement);
        var bound = SqlAlgebrizer.Bind(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0], catalog);
        var result = CascadesEngine.OptimizeRelOp(
            QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog),
            bound.ColRefs,
            CardinalityModelOptions.From(catalog),
            CostModelContext.From(catalog),
            hints: bound.QueryHints,
            catalog: catalog);
        var server = await PlanInSessionAsync(string.Empty, statement);

        Assert.True(result.Plan is not null, result.UnmodeledReason ?? "no plan");
        Assert.Equal(
            server.Descendants(ShowPlan.Ns + "RelOp")
                .Where(static op => ((string?)op.Attribute("LogicalOp"))?.Contains("Join", StringComparison.Ordinal) == true)
                .Select(static op => ((string)op.Attribute("LogicalOp")!).Replace(" ", string.Empty, StringComparison.Ordinal))
                .Order(StringComparer.Ordinal),
            JoinKinds(result.Plan!).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(server.Descendants(ShowPlan.Ns + "RelOp"), static op => (string?)op.Attribute("PhysicalOp") == "Compute Scalar");
    }

    [Theory]
    [InlineData("SELECT l.Id FROM dbo.SemiL l WHERE l.Id <= 500 AND NOT EXISTS (SELECT 1 FROM dbo.SemiR r WHERE r.Id = l.Id) OPTION (MERGE JOIN);")]
    [InlineData("SELECT l.Id FROM dbo.SemiL l WHERE l.Id <= 500 AND EXISTS (SELECT 1 FROM dbo.SemiR r WHERE r.Id = l.Id) OPTION (MERGE JOIN);")]
    [InlineData("SELECT l.Id FROM dbo.SemiL l INNER MERGE JOIN dbo.SemiR r ON r.Id = l.Id;")]
    public async Task AMergeJoinPlanCostsWhatTheServersCosts(string statement)
    {
        var catalog = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();
        var parsed = SqlScriptParser.ParseText("test.sql", statement);
        var bound = SqlAlgebrizer.Bind(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0], catalog);
        var result = CascadesEngine.OptimizeRelOp(
            QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog),
            bound.ColRefs,
            CardinalityModelOptions.From(catalog),
            CostModelContext.From(catalog),
            hints: bound.QueryHints,
            catalog: catalog);
        var server = await PlanInSessionAsync(string.Empty, statement);
        var root = server.Descendants(ShowPlan.Ns + "RelOp").First();

        Assert.True(result.Plan is not null, result.UnmodeledReason ?? "no plan");
        var expected = (double)root.Attribute("EstimatedTotalSubtreeCost")!;
        Assert.InRange(result.Plan!.Cost.SubtreeCost, expected - 0.0000001, expected + 0.0000001);
    }

    [Theory]
    [InlineData("SELECT a.id FROM dbo.OrdA a JOIN dbo.OrdD d ON d.k = a.k JOIN dbo.OrdC c ON c.k = a.k OPTION (QUERYTRACEON 9111);", true)]
    [InlineData("SELECT a.Id FROM dbo.E1 a JOIN dbo.E2 b ON a.Id = b.Id JOIN dbo.E3 c ON c.Id = a.Id OPTION (QUERYTRACEON 9111);", true)]
    [InlineData("SELECT a.id FROM dbo.OrdA a JOIN dbo.OrdC c ON c.k = a.k OPTION (QUERYTRACEON 9111);", false)]
    public async Task TraceFlag9111RefusesInnerJoinsOfThreeInputs(string statement, bool refused)
    {
        var catalog = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();
        var parsed = SqlScriptParser.ParseText("test.sql", statement);
        var bound = SqlAlgebrizer.Bind(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0], catalog);
        var result = CascadesEngine.OptimizeRelOp(
            QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog),
            bound.ColRefs,
            CardinalityModelOptions.From(catalog),
            CostModelContext.From(catalog),
            hints: bound.QueryHints,
            catalog: catalog);
        var server = await Record.ExceptionAsync(() => PlanInSessionAsync(string.Empty, statement));

        Assert.Equal(refused, server is Microsoft.Data.SqlClient.SqlException { Number: 8622 });
        Assert.Equal(refused, result.ErrorNumber == 8622);
        Assert.Equal(refused, result.Plan is null);
    }

    private static IEnumerable<string> JoinKinds(PhysicalPlanNode node)
    {
        var below = node.Children.SelectMany(JoinKinds);
        return node.Details.JoinKind is { } kind && node.Kind is PhysicalOperatorKind.NestedLoopsJoin or PhysicalOperatorKind.HashJoin or PhysicalOperatorKind.MergeJoin
            ? below.Prepend(kind == JoinKind.Inner ? "InnerJoin" : $"{kind}Join")
            : below;
    }

    private static string TableList(IEnumerable<string> tables) =>
        string.Join(",", tables.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));

    private static IEnumerable<string> JoinTables(PhysicalPlanNode node)
    {
        var below = node.Children.SelectMany(JoinTables);
        return node.Kind is PhysicalOperatorKind.NestedLoopsJoin or PhysicalOperatorKind.HashJoin or PhysicalOperatorKind.MergeJoin
            ? below.Prepend(TableList(Tables(node)))
            : below;
    }

    private static IEnumerable<string> Tables(PhysicalPlanNode node)
    {
        var below = node.Children.SelectMany(Tables);
        return node.Details.Table is { } table ? below.Prepend(table.Name) : below;
    }

    private static IEnumerable<string> JoinOperators(PhysicalPlanNode node)
    {
        var below = node.Children.SelectMany(JoinOperators);
        return node.Kind switch
        {
            PhysicalOperatorKind.NestedLoopsJoin => below.Prepend("Nested Loops"),
            PhysicalOperatorKind.HashJoin => below.Prepend("Hash Match"),
            PhysicalOperatorKind.MergeJoin => below.Prepend("Merge Join"),
            _ => below,
        };
    }
}
