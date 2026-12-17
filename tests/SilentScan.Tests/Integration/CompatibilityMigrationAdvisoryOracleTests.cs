using System.Xml.Linq;
using SilentScan.Core.Common;
using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting;
using SilentScan.Core.Rules;
using SilentScan.Live;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class CompatibilityMigrationAdvisoryOracleTests : EngineDivergenceOracleTestBase
{
    private async Task SeedDatabaseAsync()
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;");
        await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION SET LEGACY_CARDINALITY_ESTIMATION = ON;");
        await ExecuteAsync("CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY, CreatedAt DATETIME NOT NULL);");
        await ExecuteAsync("""
            INSERT INTO dbo.Orders (Id, CreatedAt)
            SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), '2020-01-01T00:00:00.007'
            FROM sys.all_columns;
            """);
        await ExecuteAsync("""
            CREATE FUNCTION dbo.DoubleIt(@x INT)
            RETURNS INT
            AS
            BEGIN
                RETURN @x * 2;
            END;
            """);
        await ExecuteAsync("""
            CREATE PROCEDURE dbo.HasSilentChange
            AS
            BEGIN
                SELECT CONVERT(INT, '5', NULL) AS A, DATEPART(ms, CreatedAt) AS B
                FROM dbo.Orders;
            END;
            """);
        await ExecuteAsync("""
            CREATE PROCEDURE dbo.HasUnpinnedPerf
            AS
            BEGIN
                DECLARE @t TABLE (Id INT NOT NULL);
                INSERT INTO @t (Id)
                SELECT TOP (100) Id FROM dbo.Orders;
                SELECT COUNT(*), MAX(dbo.DoubleIt(o.Id))
                FROM @t t
                JOIN dbo.Orders o ON o.Id = t.Id;
            END;
            """);
        await ExecuteAsync("""
            CREATE PROCEDURE dbo.HasPinnedPerf
            AS
            BEGIN
                DECLARE @t TABLE (Id INT NOT NULL);
                INSERT INTO @t (Id)
                SELECT TOP (100) Id FROM dbo.Orders;
                SELECT COUNT(*)
                FROM @t t
                JOIN dbo.Orders o ON o.Id = t.Id
                OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_120'));
            END;
            """);
        await ExecuteAsync("""
            CREATE PROCEDURE dbo.HasLegacyCePin
            AS
            BEGIN
                SELECT COUNT(*)
                FROM dbo.Orders
                OPTION (USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'));
            END;
            """);
    }

    private static double TableVariableEstimatedRows(IEnumerable<XElement> relOps) =>
        relOps
            .Where(op => op.Elements().SelectMany(e => e.Elements(ShowPlan.Ns + "Object"))
                .Any(o => string.Equals((string?)o.Attribute("Table"), "[@t]", StringComparison.OrdinalIgnoreCase)))
            .Select(ShowPlan.EstimatedRows)
            .First();

    [Fact]
    public async Task MigrationAdvisory_IdentifiesSilentResultChanges_Resolved_BlockedByPin_AndPinnedStatements()
    {
        await SeedDatabaseAsync();

        Assert.Equal(5, await ScalarAsync<int>("SELECT CONVERT(INT, '5', NULL);"));

        var result = await LiveScanRunner.RunAsync(
            Options.BuildConnectionString(DatabaseName),
            migrationTarget: new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

        var advisory = result.MigrationAdvisory;
        Assert.NotNull(advisory);
        Assert.Equal(120, advisory.CurrentCompatibilityLevel);
        Assert.Equal(170, advisory.TargetCompatibilityLevel);
        Assert.True(advisory.CurrentLegacyCardinalityEstimation);
        Assert.False(advisory.TargetLegacyCardinalityEstimation);

        Assert.Contains(advisory.SilentResultChanges, c =>
            c.RuleId == FindingRuleIds.ConvertNullStyleRuleId && c.SourcePath == "dbo.HasSilentChange");
        Assert.Contains(advisory.SilentResultChanges, c =>
            c.RuleId == FindingRuleIds.DatetimeSubsecondPartRuleId && c.SourcePath == "dbo.HasSilentChange");

        Assert.DoesNotContain(advisory.Resolved, c =>
            c.RuleId is FindingRuleIds.ConvertNullStyleRuleId or FindingRuleIds.DatetimeSubsecondPartRuleId);

        Assert.Contains(advisory.Resolved, c =>
            c.RuleId == FindingRuleIds.QueryAntiPatternTableVariableLowCompatEstimateRuleId
            && c.SourcePath == "dbo.HasUnpinnedPerf");
        Assert.Contains(advisory.Resolved, c =>
            c.RuleId == FindingRuleIds.ScalarUdfProjectionInvocationRuleId
            && c.SourcePath == "dbo.HasUnpinnedPerf");

        Assert.Contains(advisory.BlockedByPin, c =>
            c.RuleId == FindingRuleIds.QueryAntiPatternTableVariableLowCompatEstimateRuleId
            && c.SourcePath == "dbo.HasPinnedPerf");

        Assert.Contains(advisory.PinnedStatements, p =>
            p.SourcePath == "dbo.HasPinnedPerf"
            && p.PinnedLevel == 120
            && p.HintSource == HintSource.Inline
            && p.WillBlockTarget);
        Assert.Contains(advisory.PinnedStatements, p =>
            p.SourcePath == "dbo.HasLegacyCePin"
            && p.PinnedEstimator == CardinalityEstimator.Legacy
            && p.WillBlockTarget);

        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170;");
        await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION SET LEGACY_CARDINALITY_ESTIMATION = OFF;");

        Assert.Null(await ScalarAsync<int?>("SELECT CONVERT(INT, '5', NULL);"));

        var unpinnedOps = await ActualRelOpsAsync("EXEC dbo.HasUnpinnedPerf;", "SELECT COUNT(*)");
        var pinnedOps = await ActualRelOpsAsync("EXEC dbo.HasPinnedPerf;", "SELECT COUNT(*)");
        Assert.Equal(100, TableVariableEstimatedRows(unpinnedOps));
        Assert.Equal(1, TableVariableEstimatedRows(pinnedOps));
    }

    [Fact]
    public async Task MigrationAdvisory_Compat110To170_EffectiveCe_UnprobedSamePlan_AndForceDeferredTvWithScopedOff()
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 110;");
        await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION SET LEGACY_CARDINALITY_ESTIMATION = OFF;");
        await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION SET DEFERRED_COMPILATION_TV = OFF;");
        await ExecuteAsync("""
            CREATE TABLE dbo.ProbeEvents (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                ValA INT NOT NULL,
                ValB INT NOT NULL,
                Payload CHAR(120) NOT NULL DEFAULT ('x')
            );
            """);
        await ExecuteAsync("""
            WITH N AS (
                SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_columns
            )
            INSERT INTO dbo.ProbeEvents (Id, ValA, ValB)
            SELECT n, ((n - 1) % 10) + 1, ((n - 1) % 10) + 1
            FROM N;
            """);
        await ExecuteAsync("UPDATE STATISTICS dbo.ProbeEvents WITH FULLSCAN;");
        await ExecuteAsync("""
            CREATE PROCEDURE dbo.UnprobedRangeProc
            AS
            BEGIN
                SET NOCOUNT ON;
                SELECT Id, Payload
                FROM dbo.ProbeEvents
                WHERE ValA > 1 AND ValB > 1;
            END;
            """);
        await ExecuteAsync("""
            CREATE PROCEDURE dbo.ForceDeferredTvProc
            AS
            BEGIN
                SET NOCOUNT ON;
                DECLARE @t TABLE (Id INT NOT NULL);
                INSERT INTO @t (Id)
                SELECT TOP (100) Id FROM dbo.ProbeEvents;
                SELECT COUNT(*)
                FROM @t t
                JOIN dbo.ProbeEvents o ON o.Id = t.Id
                OPTION (USE HINT('FORCE_DEFERRED_COMPILATION_TV'));
            END;
            """);

        var ops110 = await ActualRelOpsAsync("EXEC dbo.UnprobedRangeProc;", "SELECT Id, Payload");
        var physicalOp110 = (string?)ops110.First().Attribute("PhysicalOp");
        var tvOpsOff = await ActualRelOpsAsync("EXEC dbo.ForceDeferredTvProc;", "SELECT COUNT(*)");
        Assert.Equal(1, TableVariableEstimatedRows(tvOpsOff));

        var resultOff = await LiveScanRunner.RunAsync(
            Options.BuildConnectionString(DatabaseName),
            migrationTarget: new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

        var advisoryOff = resultOff.MigrationAdvisory;
        Assert.NotNull(advisoryOff);
        Assert.Equal(110, advisoryOff.CurrentCompatibilityLevel);
        Assert.Equal(170, advisoryOff.TargetCompatibilityLevel);
        Assert.True(advisoryOff.CurrentLegacyCardinalityEstimation);
        Assert.False(advisoryOff.TargetLegacyCardinalityEstimation);
        Assert.DoesNotContain(advisoryOff.PlanAssessments, a =>
            a.SourcePath == "dbo.UnprobedRangeProc" && a.Verdict == SilentScan.Core.Optimizer.Migration.PlanMigrationVerdict.Regression);
        Assert.Contains(resultOff.Report.Find<QueryAntiPatternFinding>("QueryAntiPatternScanner"), f =>
            f.Kind == QueryAntiPatternFindingKind.TableVariableLowCompatEstimate
            && f.SourcePath == "dbo.ForceDeferredTvProc");

        await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION SET DEFERRED_COMPILATION_TV = ON;");
        await ExecuteAsync("DBCC FREEPROCCACHE;");
        var tvOpsOn = await ActualRelOpsAsync("EXEC dbo.ForceDeferredTvProc;", "SELECT COUNT(*)");
        Assert.Equal(100, TableVariableEstimatedRows(tvOpsOn));

        var resultOn = await LiveScanRunner.RunAsync(
            Options.BuildConnectionString(DatabaseName),
            migrationTarget: new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

        Assert.DoesNotContain(resultOn.Report.Find<QueryAntiPatternFinding>("QueryAntiPatternScanner"), f =>
            f.Kind == QueryAntiPatternFindingKind.TableVariableLowCompatEstimate
            && f.SourcePath == "dbo.ForceDeferredTvProc");

        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170;");
        var ops170 = await ActualRelOpsAsync("EXEC dbo.UnprobedRangeProc;", "SELECT Id, Payload");
        var physicalOp170 = (string?)ops170.First().Attribute("PhysicalOp");
        Assert.Equal(physicalOp110, physicalOp170);
    }

    [Fact]
    public async Task MigrationAdvisory_DynamicSql_DetectsPinnedStatements_AndIncludesStatementsInPlanCoverage()
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;");
        await ExecuteAsync("CREATE TABLE dbo.DynOrders (Id INT NOT NULL PRIMARY KEY, CustomerId INT NOT NULL);");
        await ExecuteAsync("""
            INSERT INTO dbo.DynOrders (Id, CustomerId)
            SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 1
            FROM sys.all_columns;
            """);
        await ExecuteAsync("""
            CREATE PROCEDURE dbo.DynPinnedProc @c INT
            AS
            BEGIN
                SET NOCOUNT ON;
                EXEC sp_executesql
                    N'DECLARE @t TABLE (Id INT NOT NULL);
                      INSERT INTO @t (Id) SELECT TOP (100) Id FROM dbo.DynOrders;
                      SELECT COUNT(*) FROM @t t JOIN dbo.DynOrders o ON o.Id = t.Id
                      OPTION (USE HINT(''QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_120''));',
                    N'@c INT',
                    @c = @c;
            END;
            """);

        var result = await LiveScanRunner.RunAsync(
            Options.BuildConnectionString(DatabaseName),
            migrationTarget: new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

        var advisory = result.MigrationAdvisory;
        Assert.NotNull(advisory);
        Assert.Contains(advisory.PinnedStatements, p =>
            p.SourcePath == "dbo.DynPinnedProc"
            && p.PinnedLevel == 120
            && p.WillBlockTarget);
        Assert.Contains(advisory.BlockedByPin, b =>
            b.RuleId == FindingRuleIds.QueryAntiPatternTableVariableLowCompatEstimateRuleId
            && b.SourcePath == "dbo.DynPinnedProc");
        Assert.NotNull(advisory.PlanCoverage);
        Assert.True(advisory.PlanCoverage!.TotalStatements >= 1);

        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170;");
        var ops = await ActualRelOpsAsync("EXEC dbo.DynPinnedProc @c = 1;", "SELECT COUNT(*)");
        Assert.Equal(1, TableVariableEstimatedRows(ops));
    }

    [Fact]
    public async Task MigrationAdvisory_CompatLevelHintUnderLegacyCe_PreservesLegacyCeOnEngineAndInPlanSimulation()
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 130;");
        await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION SET LEGACY_CARDINALITY_ESTIMATION = ON;");
        await ExecuteAsync("""
            CREATE TABLE dbo.CorrelatedItems (
                Id INT NOT NULL PRIMARY KEY,
                ColA INT NOT NULL,
                ColB INT NOT NULL,
                Payload CHAR(200) NOT NULL DEFAULT ''
            );
            CREATE TABLE dbo.CorrelatedDim (
                Id INT NOT NULL PRIMARY KEY,
                Name CHAR(100) NOT NULL DEFAULT ''
            );
            INSERT INTO dbo.CorrelatedItems (Id, ColA, ColB)
            SELECT TOP (10000)
                ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
                CASE WHEN ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) <= 500 THEN 1 ELSE (ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 20) + 2 END,
                CASE WHEN ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) <= 500 THEN 1 ELSE (ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 20) + 2 END
            FROM sys.all_columns a CROSS JOIN sys.all_columns b;
            INSERT INTO dbo.CorrelatedDim (Id)
            SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL))
            FROM sys.all_columns a CROSS JOIN sys.all_columns b;
            CREATE NONCLUSTERED INDEX IX_CorrelatedItems_ColA ON dbo.CorrelatedItems (ColA);
            CREATE NONCLUSTERED INDEX IX_CorrelatedItems_ColB ON dbo.CorrelatedItems (ColB);
            UPDATE STATISTICS dbo.CorrelatedItems WITH FULLSCAN;
            UPDATE STATISTICS dbo.CorrelatedDim WITH FULLSCAN;
            """);
        await ExecuteAsync("""
            CREATE PROCEDURE dbo.CompatHintUnderLegacyCe
            AS
            BEGIN
                SET NOCOUNT ON;
                SELECT e.Id, d.Name
                FROM dbo.CorrelatedItems e
                INNER JOIN dbo.CorrelatedDim d ON d.Id = e.ColB
                WHERE e.ColA = 1 AND e.ColB <= 1
                OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_150'));
            END;
            """);

        var legacyPlanXml = await CaptureStmtXmlAsync("EXEC dbo.CompatHintUnderLegacyCe;", "FROM dbo.CorrelatedItems");
        Assert.Equal("70", (string?)legacyPlanXml.Attribute("CardinalityEstimationModelVersion"));

        var result = await LiveScanRunner.RunAsync(
            Options.BuildConnectionString(DatabaseName),
            migrationTarget: new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

        var advisory = result.MigrationAdvisory;
        Assert.NotNull(advisory);
        Assert.Contains(advisory.PlanAssessments, a =>
            a.SourcePath == "dbo.CompatHintUnderLegacyCe"
            && a.Verdict != SilentScan.Core.Optimizer.Migration.PlanMigrationVerdict.Unchanged);

        await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION SET LEGACY_CARDINALITY_ESTIMATION = OFF;");
        var defaultPlanXml = await CaptureStmtXmlAsync("EXEC dbo.CompatHintUnderLegacyCe;", "FROM dbo.CorrelatedItems");
        Assert.Equal("150", (string?)defaultPlanXml.Attribute("CardinalityEstimationModelVersion"));
    }

    [Fact]
    public async Task MigrationAdvisory_GlobalTf2312AndQueryTraceOn9481_MatchesEnginePrecedence()
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 160;");
        await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION SET LEGACY_CARDINALITY_ESTIMATION = OFF;");
        await ExecuteAsync("CREATE TABLE dbo.TfItems (Id INT NOT NULL PRIMARY KEY);");
        await ExecuteAsync("""
            INSERT INTO dbo.TfItems (Id)
            SELECT TOP (100) ROW_NUMBER() OVER (ORDER BY (SELECT NULL))
            FROM sys.all_columns;
            """);
        await ExecuteAsync("""
            CREATE PROCEDURE dbo.TfPinnedProc
            AS
            BEGIN
                SELECT COUNT(*) FROM dbo.TfItems OPTION (QUERYTRACEON 9481);
                SELECT COUNT(*) FROM dbo.TfItems OPTION (USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'));
            END;
            """);

        await using (var connection = await OpenConnectionAsync())
        {
            await ExecuteAsync(connection, "DBCC TRACEON(2312) WITH NO_INFOMSGS;");
            await ExecuteAsync(connection, "SET STATISTICS XML ON;");
            var plans = new List<string>();
            await using (var command = new Microsoft.Data.SqlClient.SqlCommand("EXEC dbo.TfPinnedProc;", connection) { CommandTimeout = 120 })
            await using (var reader = await command.ExecuteReaderAsync())
            {
                do
                {
                    while (await reader.ReadAsync())
                    {
                        if (reader.FieldCount == 1 && reader.GetFieldType(0) == typeof(string)
                            && reader.GetString(0).Contains("ShowPlanXML", StringComparison.Ordinal))
                        {
                            plans.Add(reader.GetString(0));
                        }
                    }
                }
                while (await reader.NextResultAsync());
            }
            await ExecuteAsync(connection, "SET STATISTICS XML OFF;");
            await ExecuteAsync(connection, "DBCC TRACEOFF(2312) WITH NO_INFOMSGS;");

            var stmts = plans
                .SelectMany(plan => XDocument.Parse(plan).Descendants().Where(e => e.Name.LocalName is "StmtSimple" or "StmtCond"))
                .Where(s => s.Attribute("StatementText")!.Value.Contains("dbo.TfItems", StringComparison.Ordinal))
                .ToList();
            Assert.Equal(2, stmts.Count);
            Assert.Equal("160", (string?)stmts[0].Attribute("CardinalityEstimationModelVersion"));
            Assert.Equal("70", (string?)stmts[1].Attribute("CardinalityEstimationModelVersion"));
        }

        var parsed = SilentScan.Core.Parsing.SqlScriptParser.ParseText(
            "dbo.TfPinnedProc",
            """
            CREATE PROCEDURE dbo.TfPinnedProc
            AS
            BEGIN
                SELECT COUNT(*) FROM dbo.TfItems OPTION (QUERYTRACEON 9481);
                SELECT COUNT(*) FROM dbo.TfItems OPTION (USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'));
            END;
            """);
        var catalog = SilentScan.Core.Catalog.CatalogBuilder.Build([parsed]);
        catalog.CompatibilityLevel = 160;
        catalog.LegacyCardinalityEstimationEnabled = false;
        catalog.EnabledGlobalTraceFlags = new HashSet<int> { 2312 };

        var pins = PinnedStatementScanner.Scan([parsed], catalog, targetCompatibilityLevel: 160, targetLegacyCardinalityEstimation: false);
        Assert.Contains(pins, p => p.PinDescription.Contains("QUERYTRACEON 9481", StringComparison.Ordinal) && !p.WillBlockTarget);
        Assert.Contains(pins, p => p.PinDescription.Contains("FORCE_LEGACY_CARDINALITY_ESTIMATION", StringComparison.Ordinal) && p.WillBlockTarget);
    }

    [Fact]
    public async Task MigrationAdvisory_Compat110QueryTraceOn2312_RespectsTargetLegacyCeOffAndGlobalTf9481()
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 110;");
        await ExecuteAsync("CREATE TABLE dbo.Compat110Items (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, B INT NOT NULL);");
        await ExecuteAsync("""
            INSERT INTO dbo.Compat110Items (Id, A, B)
            SELECT TOP (2000)
                ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
                CASE WHEN ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) <= 100 THEN 1 ELSE 2 END,
                CASE WHEN ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) <= 100 THEN 1 ELSE 2 END
            FROM sys.all_columns;
            CREATE NONCLUSTERED INDEX IX_Compat110_A ON dbo.Compat110Items (A);
            CREATE NONCLUSTERED INDEX IX_Compat110_B ON dbo.Compat110Items (B);
            UPDATE STATISTICS dbo.Compat110Items WITH FULLSCAN;
            """);
        await ExecuteAsync("""
            CREATE PROCEDURE dbo.Compat110Hint2312
            AS
            BEGIN
                SELECT COUNT(*) FROM dbo.Compat110Items WHERE A = 1 AND B = 1 OPTION (QUERYTRACEON 2312);
            END;
            """);

        var newCeXml = await CaptureStmtXmlAsync("EXEC dbo.Compat110Hint2312;", "FROM dbo.Compat110Items");
        Assert.Equal("120", (string?)newCeXml.Attribute("CardinalityEstimationModelVersion"));

        await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION SET LEGACY_CARDINALITY_ESTIMATION = ON;");
        var conflictXml = await CaptureStmtXmlAsync("EXEC dbo.Compat110Hint2312;", "FROM dbo.Compat110Items");
        Assert.Equal("70", (string?)conflictXml.Attribute("CardinalityEstimationModelVersion"));
    }

    [Fact]
    public async Task PlanRegressionAnalyzer_GlobalTf2312AndQueryTraceOn9481_Compat110To160_ChangesFromLegacyToNewCe()
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 110;");
        await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION SET LEGACY_CARDINALITY_ESTIMATION = OFF;");
        await ExecuteAsync("""
            CREATE TABLE dbo.Tf2312Items (
                Id INT NOT NULL PRIMARY KEY,
                ColA INT NOT NULL,
                ColB INT NOT NULL,
                Payload CHAR(200) NOT NULL DEFAULT ''
            );
            CREATE TABLE dbo.Tf2312Dim (
                Id INT NOT NULL PRIMARY KEY,
                Name CHAR(100) NOT NULL DEFAULT ''
            );
            INSERT INTO dbo.Tf2312Items (Id, ColA, ColB)
            SELECT TOP (2000)
                ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
                CASE WHEN ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) <= 100 THEN 1 ELSE (ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 20) + 2 END,
                CASE WHEN ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) <= 100 THEN 1 ELSE (ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 20) + 2 END
            FROM sys.all_columns;
            INSERT INTO dbo.Tf2312Dim (Id)
            SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL))
            FROM sys.all_columns;
            CREATE NONCLUSTERED INDEX IX_Tf2312_A ON dbo.Tf2312Items (ColA);
            CREATE NONCLUSTERED INDEX IX_Tf2312_B ON dbo.Tf2312Items (ColB);
            UPDATE STATISTICS dbo.Tf2312Items WITH FULLSCAN;
            UPDATE STATISTICS dbo.Tf2312Dim WITH FULLSCAN;
            """);

        const string querySql = """
            SELECT i.Id, d.Name
            FROM dbo.Tf2312Items i
            INNER JOIN dbo.Tf2312Dim d ON d.Id = i.ColB
            WHERE i.ColA = 1 AND i.ColB <= 1
            OPTION (QUERYTRACEON 9481);
            """;

        await using (var connection = await OpenConnectionAsync())
        {
            await ExecuteAsync(connection, "DBCC TRACEON(2312) WITH NO_INFOMSGS;");
            await ExecuteAsync(connection, "SET STATISTICS XML ON;");
            var plans110 = new List<string>();
            await using (var cmd = new Microsoft.Data.SqlClient.SqlCommand(querySql, connection) { CommandTimeout = 120 })
            await using (var reader = await cmd.ExecuteReaderAsync())
            {
                do
                {
                    while (await reader.ReadAsync())
                    {
                        if (reader.FieldCount == 1 && reader.GetFieldType(0) == typeof(string)
                            && reader.GetString(0).Contains("ShowPlanXML", StringComparison.Ordinal))
                        {
                            plans110.Add(reader.GetString(0));
                        }
                    }
                }
                while (await reader.NextResultAsync());
            }
            await ExecuteAsync(connection, "SET STATISTICS XML OFF;");
            var xml110 = plans110
                .SelectMany(p => XDocument.Parse(p).Descendants().Where(e => e.Name.LocalName is "StmtSimple" or "StmtCond"))
                .First(s => s.Attribute("StatementText")!.Value.Contains("dbo.Tf2312Items", StringComparison.Ordinal));
            Assert.Equal("70", (string?)xml110.Attribute("CardinalityEstimationModelVersion"));

            await ExecuteAsync(connection, "ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 160;");
            await ExecuteAsync(connection, "SET STATISTICS XML ON;");
            var plans160 = new List<string>();
            await using (var cmd = new Microsoft.Data.SqlClient.SqlCommand(querySql, connection) { CommandTimeout = 120 })
            await using (var reader = await cmd.ExecuteReaderAsync())
            {
                do
                {
                    while (await reader.ReadAsync())
                    {
                        if (reader.FieldCount == 1 && reader.GetFieldType(0) == typeof(string)
                            && reader.GetString(0).Contains("ShowPlanXML", StringComparison.Ordinal))
                        {
                            plans160.Add(reader.GetString(0));
                        }
                    }
                }
                while (await reader.NextResultAsync());
            }
            await ExecuteAsync(connection, "SET STATISTICS XML OFF;");
            await ExecuteAsync(connection, "DBCC TRACEOFF(2312) WITH NO_INFOMSGS;");
            var xml160 = plans160
                .SelectMany(p => XDocument.Parse(p).Descendants().Where(e => e.Name.LocalName is "StmtSimple" or "StmtCond"))
                .First(s => s.Attribute("StatementText")!.Value.Contains("dbo.Tf2312Items", StringComparison.Ordinal));
            Assert.Equal("160", (string?)xml160.Attribute("CardinalityEstimationModelVersion"));
        }

        var schemaParsed = SilentScan.Core.Parsing.SqlScriptParser.ParseText("schema.sql", """
            CREATE TABLE dbo.Tf2312Items (Id INT NOT NULL PRIMARY KEY, ColA INT NOT NULL, ColB INT NOT NULL, Payload CHAR(200) NOT NULL);
            GO
            CREATE NONCLUSTERED INDEX IX_Tf2312_A ON dbo.Tf2312Items (ColA);
            GO
            CREATE NONCLUSTERED INDEX IX_Tf2312_B ON dbo.Tf2312Items (ColB);
            GO
            CREATE TABLE dbo.Tf2312Dim (Id INT NOT NULL PRIMARY KEY, Name CHAR(100) NOT NULL);
            """);
        var catalog = SilentScan.Core.Catalog.CatalogBuilder.Build([schemaParsed]);
        catalog.CompatibilityLevel = 110;
        catalog.LegacyCardinalityEstimationEnabled = false;
        catalog.EnabledGlobalTraceFlags = new HashSet<int> { 2312 };
        catalog.AddOrReplace(catalog.Find("dbo.Tf2312Items")! with
        {
            RowCount = 10_000,
            DataPageCount = 500,
            Statistics =
            [
                new SilentScan.Core.Catalog.CatalogStatisticsInfo("IX_Tf2312_A", false, false, ["ColA"],
                    Properties: new SilentScan.Core.Catalog.CatalogStatisticsProperties(10_000, 10_000, 1, 10_000, 0),
                    HistogramStepsRaw: [new SilentScan.Core.Catalog.CatalogHistogramStep(1, "1", 0.0, 500.0, 0.0, 0.0)],
                    DensityVectorRaw: [new SilentScan.Core.Catalog.CatalogDensityVectorEntry(["ColA"], 0.05, 4.0)]),
                new SilentScan.Core.Catalog.CatalogStatisticsInfo("IX_Tf2312_B", false, false, ["ColB"],
                    Properties: new SilentScan.Core.Catalog.CatalogStatisticsProperties(10_000, 10_000, 1, 10_000, 0),
                    HistogramStepsRaw: [new SilentScan.Core.Catalog.CatalogHistogramStep(1, "1", 0.0, 500.0, 0.0, 0.0)],
                    DensityVectorRaw: [new SilentScan.Core.Catalog.CatalogDensityVectorEntry(["ColB"], 0.05, 4.0)]),
            ],
        });
        catalog.AddOrReplace(catalog.Find("dbo.Tf2312Dim")! with { RowCount = 5_000, DataPageCount = 50 });

        var queryParsed = SilentScan.Core.Parsing.SqlScriptParser.ParseText("dbo.TestProc", querySql);
        var stmt = ((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)queryParsed.Fragment!).Batches[0].Statements[0];

        var currentOptions = SilentScan.Core.Optimizer.Cardinality.CardinalityModelOptions.From(catalog);
        var targetCatalog = catalog.WithOptimizerEnvironment(
            OptimizerEnvironment.From(catalog).Retarget(160, legacyCardinalityEstimation: false, ignoreStatementPins: false));
        var targetOptions = SilentScan.Core.Optimizer.Cardinality.CardinalityModelOptions.From(targetCatalog);

        var assessment = SilentScan.Core.Optimizer.Migration.PlanRegressionAnalyzer.AnalyzeStatement(
            stmt,
            catalog,
            new SilentScan.Core.Optimizer.Migration.PlanRegressionRequest("dbo.TestProc", currentOptions, targetOptions));

        Assert.NotEqual(SilentScan.Core.Optimizer.Migration.PlanMigrationVerdict.Unchanged, assessment.Verdict);
    }

    [Fact]
    public async Task MigrationAdvisory_FeaturePinsAndConflictingTraceFlags_MatchEngineBehavior()
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;");
        await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION SET LEGACY_CARDINALITY_ESTIMATION = OFF;");
        await ExecuteAsync("CREATE TABLE dbo.FeatureItems (Id INT NOT NULL PRIMARY KEY);");
        await ExecuteAsync("""
            INSERT INTO dbo.FeatureItems (Id)
            SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL))
            FROM sys.all_columns;
            """);
        await ExecuteAsync("""
            CREATE FUNCTION dbo.DoubleFeature(@x INT)
            RETURNS INT
            AS
            BEGIN
                RETURN @x * 2;
            END;
            """);
        await ExecuteAsync("""
            CREATE FUNCTION dbo.GetFeatureRows()
            RETURNS @t TABLE (Id INT NOT NULL)
            AS
            BEGIN
                INSERT INTO @t (Id) SELECT Id FROM dbo.FeatureItems;
                RETURN;
            END;
            """);
        await ExecuteAsync("""
            CREATE PROCEDURE dbo.FeaturePinsProc
            AS
            BEGIN
                SELECT dbo.DoubleFeature(Id) FROM dbo.FeatureItems OPTION (USE HINT('DISABLE_TSQL_SCALAR_UDF_INLINING'));
                SELECT o.Id FROM dbo.FeatureItems o JOIN dbo.GetFeatureRows() g ON g.Id = o.Id OPTION (USE HINT('DISABLE_INTERLEAVED_EXECUTION_TVF'));
            END;
            """);

        var result = await LiveScanRunner.RunAsync(
            Options.BuildConnectionString(DatabaseName),
            migrationTarget: new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

        var advisory = result.MigrationAdvisory;
        Assert.NotNull(advisory);
        Assert.Contains(advisory.BlockedByPin, b =>
            b.RuleId == FindingRuleIds.ScalarUdfProjectionInvocationRuleId
            && b.SourcePath == "dbo.FeaturePinsProc");
        Assert.Contains(advisory.BlockedByPin, b =>
            b.RuleId == FindingRuleIds.CompatibilityPerformanceRuleId(CompatibilityPerformanceKind.MstvfFixedEstimate)
            && b.SourcePath == "dbo.FeaturePinsProc");

        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170;");
        var udfXml = await CaptureStmtXmlAsync("EXEC dbo.FeaturePinsProc;", "DoubleFeature");
        Assert.Contains(udfXml.Descendants(ShowPlan.Ns + "UserDefinedFunction"), e =>
            ((string?)e.Attribute("FunctionName"))?.EndsWith(".[dbo].[DoubleFeature]", StringComparison.OrdinalIgnoreCase) == true);
        var mstvfXml = await CaptureStmtXmlAsync("EXEC dbo.FeaturePinsProc;", "GetFeatureRows");
        var tvfScanOp = mstvfXml.Descendants(ShowPlan.Ns + "RelOp")
            .First(op => string.Equals((string?)op.Attribute("LogicalOp"), "Table-valued function", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(100, ShowPlan.EstimatedRows(tvfScanOp));

        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 110;");
        await ExecuteAsync("""
            CREATE PROCEDURE dbo.Conflict110Proc
            AS
            BEGIN
                SELECT COUNT(*) FROM dbo.FeatureItems OPTION (QUERYTRACEON 2312);
            END;
            """);

        await using (var connection = await OpenConnectionAsync())
        {
            await ExecuteAsync(connection, "DBCC TRACEON(9481) WITH NO_INFOMSGS;");
            await ExecuteAsync(connection, "SET STATISTICS XML ON;");
            string? planXml = null;
            await using (var command = new Microsoft.Data.SqlClient.SqlCommand("EXEC dbo.Conflict110Proc;", connection) { CommandTimeout = 120 })
            await using (var reader = await command.ExecuteReaderAsync())
            {
                do
                {
                    while (await reader.ReadAsync())
                    {
                        if (reader.FieldCount == 1 && reader.GetFieldType(0) == typeof(string)
                            && reader.GetString(0).Contains("ShowPlanXML", StringComparison.Ordinal))
                        {
                            planXml = reader.GetString(0);
                        }
                    }
                }
                while (await reader.NextResultAsync());
            }
            await ExecuteAsync(connection, "SET STATISTICS XML OFF;");
            await ExecuteAsync(connection, "DBCC TRACEOFF(9481) WITH NO_INFOMSGS;");

            Assert.NotNull(planXml);
            var stmtXml = XDocument.Parse(planXml!).Descendants()
                .Where(e => e.Name.LocalName is "StmtSimple" or "StmtCond")
                .First(s => s.Attribute("StatementText")!.Value.Contains("dbo.FeatureItems", StringComparison.Ordinal));
            Assert.Equal("70", (string?)stmtXml.Attribute("CardinalityEstimationModelVersion"));
        }

        var parsed = SilentScan.Core.Parsing.SqlScriptParser.ParseText(
            "dbo.Conflict110Proc",
            "CREATE PROCEDURE dbo.Conflict110Proc AS BEGIN SELECT COUNT(*) FROM dbo.FeatureItems OPTION (QUERYTRACEON 2312); END;");
        var catalog = SilentScan.Core.Catalog.CatalogBuilder.Build([parsed]);
        catalog.CompatibilityLevel = 110;
        catalog.LegacyCardinalityEstimationEnabled = false;
        catalog.EnabledGlobalTraceFlags = new HashSet<int> { 9481 };

        var pins = PinnedStatementScanner.Scan([parsed], catalog, targetCompatibilityLevel: 110, targetLegacyCardinalityEstimation: true);
        var pin = Assert.Single(pins);
        Assert.Equal(CardinalityEstimator.Legacy, pin.PinnedEstimator);
        Assert.False(pin.WillBlockTarget);
    }

    [Fact]
    public async Task MigrationAdvisory_GlobalTf2312WithCompatLevel110Hint_UsesNewCeInEngineAndPlanAnalyzer()
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 160;");
        await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION SET LEGACY_CARDINALITY_ESTIMATION = OFF;");
        await ExecuteAsync("""
            CREATE TABLE dbo.CeHintEvents (
                Id INT NOT NULL PRIMARY KEY,
                CategoryId INT NOT NULL,
                StatusId INT NOT NULL,
                Payload CHAR(100) NOT NULL DEFAULT ''
            );
            CREATE NONCLUSTERED INDEX IX_Cat ON dbo.CeHintEvents (CategoryId);
            CREATE NONCLUSTERED INDEX IX_Stat ON dbo.CeHintEvents (StatusId);
            """);
        await ExecuteAsync("""
            INSERT INTO dbo.CeHintEvents (Id, CategoryId, StatusId)
            SELECT TOP (1000)
                ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
                (ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1) % 10,
                (ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1) % 10
            FROM sys.all_columns;
            UPDATE STATISTICS dbo.CeHintEvents WITH FULLSCAN;
            """);
        await ExecuteAsync("""
            CREATE PROCEDURE dbo.Compat110HintedProc
            AS
            BEGIN
                SELECT COUNT(*)
                FROM dbo.CeHintEvents
                WHERE CategoryId = 1 AND StatusId = 1
                OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_110'));
            END;
            """);

        var xmlWithout2312 = await CaptureStmtXmlAsync("EXEC dbo.Compat110HintedProc;", "dbo.CeHintEvents");
        Assert.Equal("70", (string?)xmlWithout2312.Attribute("CardinalityEstimationModelVersion"));

        await using (var connection = await OpenConnectionAsync())
        {
            await ExecuteAsync(connection, "DBCC TRACEON(2312) WITH NO_INFOMSGS;");
            await ExecuteAsync(connection, "SET STATISTICS XML ON;");
            string? planXml = null;
            await using (var command = new Microsoft.Data.SqlClient.SqlCommand("EXEC dbo.Compat110HintedProc WITH RECOMPILE;", connection) { CommandTimeout = 120 })
            await using (var reader = await command.ExecuteReaderAsync())
            {
                do
                {
                    while (await reader.ReadAsync())
                    {
                        if (reader.FieldCount == 1 && reader.GetFieldType(0) == typeof(string)
                            && reader.GetString(0).Contains("ShowPlanXML", StringComparison.Ordinal))
                        {
                            planXml = reader.GetString(0);
                        }
                    }
                }
                while (await reader.NextResultAsync());
            }
            await ExecuteAsync(connection, "SET STATISTICS XML OFF;");
            await ExecuteAsync(connection, "DBCC TRACEOFF(2312) WITH NO_INFOMSGS;");

            Assert.NotNull(planXml);
            var stmtXml = XDocument.Parse(planXml!).Descendants()
                .Where(e => e.Name.LocalName is "StmtSimple" or "StmtCond")
                .First(s => s.Attribute("StatementText")!.Value.Contains("dbo.CeHintEvents", StringComparison.Ordinal));
            Assert.Equal("120", (string?)stmtXml.Attribute("CardinalityEstimationModelVersion"));
        }

        const string procSql = """
            CREATE TABLE dbo.CeHintEvents (
                Id INT NOT NULL PRIMARY KEY,
                CategoryId INT NOT NULL,
                StatusId INT NOT NULL,
                Payload CHAR(100) NOT NULL DEFAULT '',
                INDEX IX_Cat (CategoryId),
                INDEX IX_Stat (StatusId)
            );
            GO
            CREATE TABLE dbo.CeDim (
                Id INT NOT NULL PRIMARY KEY,
                Label INT NOT NULL
            );
            GO
            CREATE PROCEDURE dbo.Compat110HintedProc
            AS
            BEGIN
                SELECT e.Id, d.Label
                FROM dbo.CeHintEvents e
                INNER JOIN dbo.CeDim d ON d.Id = e.StatusId
                WHERE e.CategoryId = 1 AND e.StatusId <= 1
                OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_110'));
            END;
            """;
        var parsed = SilentScan.Core.Parsing.SqlScriptParser.ParseText("dbo.Compat110HintedProc", procSql);
        Assert.False(parsed.HasErrors);
        var catalog = SilentScan.Core.Catalog.CatalogBuilder.Build([parsed]);
        catalog.CompatibilityLevel = 110;
        catalog.LegacyCardinalityEstimationEnabled = true;
        catalog.EnabledGlobalTraceFlags = new HashSet<int> { 2312 };
        var tbl = catalog.Find("dbo.CeHintEvents")!;
        catalog.AddOrReplace(tbl with
        {
            RowCount = 10_000,
            DataPageCount = 500,
            Indexes =
            [
                new SilentScan.Core.Catalog.CatalogIndex("PK_CeHintEvents", SilentScan.Core.Catalog.CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true, PageCount: 500),
            ],
            Statistics =
            [
                new SilentScan.Core.Catalog.CatalogStatisticsInfo("ST_Cat", false, false, ["CategoryId"],
                    Properties: new SilentScan.Core.Catalog.CatalogStatisticsProperties(10_000, 10_000, 1, 10_000, 0),
                    HistogramStepsRaw: [new SilentScan.Core.Catalog.CatalogHistogramStep(1, "1", 0.0, 500.0, 0.0, 0.0)],
                    DensityVectorRaw: [new SilentScan.Core.Catalog.CatalogDensityVectorEntry(["CategoryId"], 0.05, 4.0)]),
                new SilentScan.Core.Catalog.CatalogStatisticsInfo("ST_Stat", false, false, ["StatusId"],
                    Properties: new SilentScan.Core.Catalog.CatalogStatisticsProperties(10_000, 10_000, 1, 10_000, 0),
                    HistogramStepsRaw: [new SilentScan.Core.Catalog.CatalogHistogramStep(1, "1", 0.0, 500.0, 0.0, 0.0)],
                    DensityVectorRaw: [new SilentScan.Core.Catalog.CatalogDensityVectorEntry(["StatusId"], 0.05, 4.0)]),
            ],
        });
        var dim = catalog.Find("dbo.CeDim")!;
        catalog.AddOrReplace(dim with
        {
            RowCount = 5_000,
            DataPageCount = 50,
            Indexes =
            [
                new SilentScan.Core.Catalog.CatalogIndex("PK_CeDim", SilentScan.Core.Catalog.CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true, PageCount: 50),
            ],
        });

        var currentOptions = SilentScan.Core.Optimizer.Cardinality.CardinalityModelOptions.From(catalog);
        var targetCatalog = catalog.WithOptimizerEnvironment(
            OptimizerEnvironment.From(catalog).Retarget(170, legacyCardinalityEstimation: false, ignoreStatementPins: false));
        var targetOptions = SilentScan.Core.Optimizer.Cardinality.CardinalityModelOptions.From(targetCatalog);

        var batch = SilentScan.Core.Optimizer.Migration.PlanRegressionAnalyzer.AnalyzeScriptsWithCoverage(
            [parsed], catalog, currentOptions, targetOptions);
        var assessment = Assert.Single(batch.Assessments);
        Assert.Equal(SilentScan.Core.Optimizer.Migration.PlanMigrationVerdict.DataDependent, assessment.Verdict);
    }

    private async Task<XElement> CaptureStmtXmlAsync(string batch, string statementTextFragment)
    {
        var plans = new List<string>();
        await using var connection = await OpenConnectionAsync();
        await ExecuteAsync(connection, "SET STATISTICS XML ON;");
        await using (var command = new Microsoft.Data.SqlClient.SqlCommand(batch, connection) { CommandTimeout = 120 })
        await using (var reader = await command.ExecuteReaderAsync())
        {
            do
            {
                while (await reader.ReadAsync())
                {
                    if (reader.FieldCount == 1 && reader.GetFieldType(0) == typeof(string)
                        && reader.GetString(0).Contains("ShowPlanXML", StringComparison.Ordinal))
                    {
                        plans.Add(reader.GetString(0));
                    }
                }
            }
            while (await reader.NextResultAsync());
        }

        await ExecuteAsync(connection, "SET STATISTICS XML OFF;");
        return plans
            .SelectMany(plan => XDocument.Parse(plan).Descendants().Where(e => e.Name.LocalName is "StmtSimple" or "StmtCond"))
            .First(statement => statement.Attribute("StatementText")!.Value.Contains(statementTextFragment, StringComparison.Ordinal));
    }
}
