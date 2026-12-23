using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Migration;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting;
using SilentScan.Core.Reporting.Readable;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;
using SilentScan.Live;
using SilentScan.Live.Catalog;
using SilentScan.Verify.Catalog;

namespace SilentScan.Tests.Reporting;

public sealed class CompatibilityMigrationAdvisoryTests
{
    private static (List<SqlParseResult> Results, DatabaseCatalog Catalog, LineageCatalog Lineage, ScanReport Report) AnalyzeSql(
        string sql,
        int compatibilityLevel,
        bool legacyCe = false,
        Action<DatabaseCatalog>? configureCatalog = null)
    {
        var parsed = SqlScriptParser.ParseText("dbo.TestProc", sql);
        Assert.False(parsed.HasErrors, string.Join("; ", parsed.Errors.Select(e => e.Message)));

        var catalog = CatalogBuilder.Build([parsed]);
        catalog.CompatibilityLevel = compatibilityLevel;
        catalog.LegacyCardinalityEstimationEnabled = legacyCe;
        configureCatalog?.Invoke(catalog);

        var lineage = LineageResolver.Resolve(catalog, [parsed]);
        var report = ScanReportBuilder.BuildFromParseResults([parsed], catalog, lineage);
        return ([parsed], catalog, lineage, report);
    }

    [Fact]
    public void PinnedStatementScanner_DetectsInlinePlanGuideAndQueryStorePins()
    {
        const string sql = """
            CREATE PROCEDURE dbo.TestProc
            AS
            BEGIN
                SELECT 1 OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_120'));
                SELECT 2 OPTION (USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'));
                SELECT 3 OPTION (USE HINT('FORCE_DEFAULT_CARDINALITY_ESTIMATION'));
                SELECT 4 OPTION (QUERYTRACEON 9481);
                SELECT 5 OPTION (QUERYTRACEON 2312);
                SELECT 6 OPTION (QUERYTRACEON 9481, QUERYTRACEON 2312);
                SELECT 7;
                SELECT 8;
            END;
            """;

        var parsed = SqlScriptParser.ParseText("dbo.TestProc", sql);
        Assert.False(parsed.HasErrors);
        var catalog = CatalogBuilder.Build([parsed]);
        catalog.CompatibilityLevel = 150;
        catalog.PlanGuides.Add(new CatalogPlanGuide("PG1", "OBJECT", "dbo.TestProc", "SELECT 7", "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_130'))"));
        catalog.QueryStoreHints.Add(new CatalogQueryStoreHint("dbo.TestProc", "SELECT 8", "OPTION (USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'))"));

        var pins = PinnedStatementScanner.Scan([parsed], catalog, targetCompatibilityLevel: 170, targetLegacyCardinalityEstimation: false);

        Assert.Equal(7, pins.Count);
        Assert.Contains(pins, p => p.PinnedLevel == 120 && p.HintSource == HintSource.Inline && p.WillBlockTarget);
        Assert.Contains(pins, p => p.PinnedEstimator == CardinalityEstimator.Legacy && p.HintSource == HintSource.Inline && p.WillBlockTarget);
        Assert.Contains(pins, p => p.PinnedEstimator == CardinalityEstimator.New && p.HintSource == HintSource.Inline && !p.WillBlockTarget);
        Assert.Contains(pins, p => p.PinDescription.Contains("QUERYTRACEON 9481", StringComparison.Ordinal) && p.WillBlockTarget);
        Assert.Contains(pins, p => p.PinDescription.Contains("QUERYTRACEON 2312", StringComparison.Ordinal) && !p.WillBlockTarget);
        Assert.DoesNotContain(pins, p => p.PinDescription.Contains("9481", StringComparison.Ordinal) && p.PinDescription.Contains("2312", StringComparison.Ordinal));
        Assert.Contains(pins, p => p.HintSource == HintSource.PlanGuide && p.PinnedLevel == 130 && p.WillBlockTarget);
        Assert.Contains(pins, p => p.HintSource == HintSource.QueryStore && p.PinnedEstimator == CardinalityEstimator.Legacy && p.WillBlockTarget);
    }

    [Fact]
    public void Analyzer_Moving120To170_SeparatesSilentResultChanges_Resolved_BlockedByPin_AndEnvironmentPins()
    {
        const string sql = """
            CREATE TABLE dbo.Staging (Id INT NOT NULL, CustomerId INT NOT NULL, CreatedAt DATETIME NOT NULL);
            GO
            CREATE TABLE dbo.BigOrders (
                Id INT NOT NULL PRIMARY KEY,
                CustomerId INT NOT NULL,
                CreatedAt DATETIME NOT NULL,
                INDEX IX_Customer (CustomerId)
            );
            GO
            CREATE PROCEDURE dbo.TestProc @c INT
            AS
            BEGIN
                SELECT CONVERT(INT, '5', NULL), DATEPART(ms, CreatedAt)
                FROM dbo.BigOrders
                WHERE CreatedAt = CAST('2020-01-01T00:00:00.003' AS DATETIME2(3));

                DECLARE @t1 TABLE (Id INT NOT NULL);
                SELECT COUNT(*) FROM @t1 t JOIN dbo.BigOrders o ON o.Id = t.Id;

                DECLARE @t2 TABLE (Id INT NOT NULL);
                SELECT COUNT(*) FROM @t2 t JOIN dbo.BigOrders o ON o.Id = t.Id
                OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_120'));

                INSERT INTO dbo.Staging WITH (TABLOCK) (Id, CustomerId, CreatedAt)
                SELECT Id + 1000, CustomerId, CreatedAt FROM dbo.BigOrders;

                SELECT COUNT(*) FROM dbo.BigOrders o JOIN @t1 t ON t.Id = o.Id WHERE o.CustomerId = @c;
            END;
            """;

        var (results, catalog, lineage, report) = AnalyzeSql(sql, compatibilityLevel: 120, legacyCe: true, c =>
        {
            var bigOrders = c.Find("dbo.BigOrders")!;
            c.AddOrReplace(bigOrders with
            {
                RowCount = 200_000,
                Statistics = [new CatalogStatisticsInfo("IX_Customer", false, false, ["CustomerId"], null)],
            });
            c.EnabledGlobalTraceFlags = new HashSet<int> { 4199, 9481 };
            c.DisabledScopedConfigurations.Add("TSQL_SCALAR_UDF_INLINING");
        });

        var advisory = CompatibilityMigrationAnalyzer.Analyze(
            results,
            catalog,
            lineage,
            report,
            new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

        Assert.Contains(advisory.SilentResultChanges, c => c.RuleId == FindingRuleIds.ConvertNullStyleRuleId);
        Assert.Contains(advisory.SilentResultChanges, c => c.RuleId == FindingRuleIds.DatetimeSubsecondPartRuleId);
        Assert.Contains(advisory.SilentResultChanges, c => c.RuleId == FindingRuleIds.DateTimeEqualityRuleId);

        Assert.DoesNotContain(advisory.Resolved, c =>
            c.RuleId is FindingRuleIds.ConvertNullStyleRuleId
                or FindingRuleIds.DatetimeSubsecondPartRuleId
                or FindingRuleIds.DateTimeEqualityRuleId);

        Assert.Contains(advisory.Resolved, c => c.RuleId == FindingRuleIds.QueryAntiPatternTableVariableLowCompatEstimateRuleId);
        Assert.Contains(advisory.Resolved, c => c.RuleId == FindingRuleIds.ForcedSerialInsertBelowParallelInsertLevelRuleId);
        Assert.Contains(advisory.BlockedByPin, c => c.RuleId == FindingRuleIds.QueryAntiPatternTableVariableLowCompatEstimateRuleId);
        Assert.Contains(advisory.Introduced, c => c.RuleId == FindingRuleIds.QueryAntiPatternTableVariablePspSkipRuleId);

        Assert.Equal([4199, 9481], advisory.EnvironmentPins.ActiveGlobalTraceFlags);
        Assert.Equal(["TSQL_SCALAR_UDF_INLINING"], advisory.EnvironmentPins.DisabledScopedConfigurations);
    }

    [Fact]
    public void Analyzer_Moving140To170_HasNoLevel130SilentResultChanges()
    {
        const string sql = """
            CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY);
            GO
            CREATE PROCEDURE dbo.TestProc
            AS
            BEGIN
                DECLARE @t TABLE (Id INT NOT NULL);
                SELECT COUNT(*) FROM @t t JOIN dbo.Orders o ON o.Id = t.Id;
            END;
            """;

        var (results, catalog, lineage, report) = AnalyzeSql(sql, compatibilityLevel: 140);

        var advisory = CompatibilityMigrationAnalyzer.Analyze(
            results,
            catalog,
            lineage,
            report,
            new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

        Assert.Empty(advisory.SilentResultChanges);
        Assert.Contains(advisory.Resolved, c => c.RuleId == FindingRuleIds.QueryAntiPatternTableVariableLowCompatEstimateRuleId);
    }

    [Fact]
    public void ReadableLiveScanWriter_IncludesMigrationAdvisoryOnlyWhenPresent()
    {
        var (_, _, _, report) = AnalyzeSql("CREATE PROCEDURE dbo.TestProc AS BEGIN SELECT 1; END;", compatibilityLevel: 150);
        var summary = new LiveCatalogSummary("SQL_Latin1_General_CP1_CI_AS", 0, 0, 0, 0, []);
        var parity = new LiveLineageParityReport([], [], [], []);
        var tempTable = new TempTableExecShapeReport([], []);
        var execResult = new ExecResultSetsShapeReport([], []);

        var withoutAdvisory = new LiveScanResult(report, summary, 1, parity, [], null, [], [], tempTable, execResult, MigrationAdvisory: null);
        var renderedWithout = ReadableLiveScanWriter.Write(withoutAdvisory, "db", ReadableStyle.Text);
        Assert.DoesNotContain("Compatibility migration advisory", renderedWithout, StringComparison.Ordinal);

        var advisory = new CompatibilityMigrationAdvisory(
            150, 170, false, false, [], [], [], [], [],
            new EnvironmentPinSummary([], [], false, false, false));
        var withAdvisory = withoutAdvisory with { MigrationAdvisory = advisory };
        var renderedWith = ReadableLiveScanWriter.Write(withAdvisory, "db", ReadableStyle.Text);
        Assert.Contains("Compatibility migration advisory", renderedWith, StringComparison.Ordinal);
        Assert.Contains("150 -> 170", renderedWith, StringComparison.Ordinal);
    }

    [Fact]
    public void Analyzer_TracksPlanCoverage_ModeledVsUnmodeledStatements()
    {
        const string sql = """
            CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY, CustomerId INT NOT NULL);
            GO
            CREATE PROCEDURE dbo.MixedProc
            AS
            BEGIN
                SELECT Id, CustomerId FROM dbo.Orders WHERE Id = 1;
                SELECT Id FROM dbo.MissingTable;
            END;
            """;

        var (results, catalog, lineage, report) = AnalyzeSql(sql, compatibilityLevel: 120, configureCatalog: c =>
        {
            var tbl = c.Find("dbo.Orders")!;
            c.AddOrReplace(tbl with { RowCount = 1000, DataPageCount = 50 });
        });

        var advisory = CompatibilityMigrationAnalyzer.Analyze(
            results,
            catalog,
            lineage,
            report,
            new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

        Assert.NotNull(advisory.PlanCoverage);
        Assert.Equal(2, advisory.PlanCoverage!.TotalStatements);
        Assert.Equal(1, advisory.PlanCoverage.ModeledStatements);
        Assert.Equal(1, advisory.PlanCoverage.UnmodeledStatements);
        Assert.Contains(advisory.PlanCoverage.UnmodeledReasons, r => r.Reason.Contains("Unresolved table", StringComparison.OrdinalIgnoreCase) && r.Count == 1);
    }

    [Fact]
    public void Analyzer_ExcludesLiveOnlyScannersFromResolved_AndResolvesRealRuleIds()
    {
        const string sql = """
            CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, Code VARCHAR(10) NOT NULL);
            GO
            CREATE PROCEDURE dbo.P @c NVARCHAR(10)
            AS
            BEGIN
                SELECT Id FROM dbo.T WHERE Code = @c;
            END;
            """;

        var (results, catalog, lineage, baseReport) = AnalyzeSql(sql, compatibilityLevel: 120);
        var augmented = baseReport.WithFindings("IndexDesignScanner",
        [
            new IndexDesignFinding(
                IndexDesignFindingKind.DuplicateIndex,
                "dbo.T",
                "IX_Dup",
                "Duplicate index",
                "dbo.T",
                1),
        ]);

        var advisory = CompatibilityMigrationAnalyzer.Analyze(
            results,
            catalog,
            lineage,
            augmented,
            new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

        Assert.DoesNotContain(advisory.Resolved, r => r.RuleId.Contains("duplicate-index", StringComparison.Ordinal) || r.RuleId == "IndexDesignScanner");
    }

    [Fact]
    public void BoundaryCrossingLevelSemantics_ReportedOnlyInSilentResultChanges_NotDuplicatedInIntroduced()
    {
        const string sql = """
            CREATE TABLE dbo.Evt (Id INT NOT NULL PRIMARY KEY, Dt DATETIME NOT NULL, Dt2 DATETIME2(7) NOT NULL);
            GO
            SELECT Id FROM dbo.Evt WHERE Dt = Dt2;
            """;

        var (results, catalog, lineage, current) = AnalyzeSql(sql, compatibilityLevel: 120);
        var advisory = CompatibilityMigrationAnalyzer.Analyze(
            results,
            catalog,
            lineage,
            current,
            new CompatibilityMigrationTarget(160, LegacyCardinalityEstimation: false));

        Assert.NotEmpty(advisory.SilentResultChanges);
        Assert.DoesNotContain(advisory.Introduced, i => advisory.SilentResultChanges.Any(s =>
            s.RuleId == i.RuleId && s.SourcePath == i.SourcePath && s.Line == i.Line && s.Column == i.Column));
    }

    [Fact]
    public void EnvironmentPins_IncludeAddedGlobalTraceFlags()
    {
        var (results, catalog, lineage, current) = AnalyzeSql(
            "SELECT 1;",
            compatibilityLevel: 160,
            configureCatalog: cat => cat.EnabledGlobalTraceFlags = new HashSet<int> { 139, 2384, 4137, 9489 });

        var advisory = CompatibilityMigrationAnalyzer.Analyze(
            results,
            catalog,
            lineage,
            current,
            new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

        Assert.Contains(139, advisory.EnvironmentPins.ActiveGlobalTraceFlags);
        Assert.Contains(2384, advisory.EnvironmentPins.ActiveGlobalTraceFlags);
        Assert.Contains(4137, advisory.EnvironmentPins.ActiveGlobalTraceFlags);
        Assert.Contains(9489, advisory.EnvironmentPins.ActiveGlobalTraceFlags);
    }

    [Fact]
    public void DowngradeAcross130_DoesNotDoubleReportSilentResultChangeInResolved()
    {
        const string sql = """
            CREATE TABLE dbo.Evt (Id INT NOT NULL PRIMARY KEY, Dt DATETIME NOT NULL, Dt2 DATETIME2(7) NOT NULL);
            GO
            SELECT Id FROM dbo.Evt WHERE Dt = Dt2;
            """;

        var (results, catalog, lineage, current) = AnalyzeSql(sql, compatibilityLevel: 160);
        var advisory = CompatibilityMigrationAnalyzer.Analyze(
            results,
            catalog,
            lineage,
            current,
            new CompatibilityMigrationTarget(120, LegacyCardinalityEstimation: true));

        Assert.NotEmpty(advisory.SilentResultChanges);
        Assert.DoesNotContain(advisory.Resolved, r => advisory.SilentResultChanges.Any(s =>
            s.RuleId == r.RuleId && s.SourcePath == r.SourcePath && s.Line == r.Line && s.Column == r.Column));
    }

    [Fact]
    public void Analyzer_Compat110WithoutScopedLegacyCe_ReportsCurrentLegacyCe_AndGlobalTraceFlag9481KeepsTargetLegacy()
    {
        var (results, catalog, lineage, current) = AnalyzeSql(
            "CREATE PROCEDURE dbo.P AS BEGIN SELECT 1; END;",
            compatibilityLevel: 110,
            legacyCe: false,
            configureCatalog: c => c.EnabledGlobalTraceFlags = new HashSet<int>());

        var advisory110To160 = CompatibilityMigrationAnalyzer.Analyze(
            results,
            catalog,
            lineage,
            current,
            new CompatibilityMigrationTarget(160, LegacyCardinalityEstimation: false));

        Assert.True(advisory110To160.CurrentLegacyCardinalityEstimation);
        Assert.False(advisory110To160.TargetLegacyCardinalityEstimation);

        var summary = new LiveCatalogSummary("SQL_Latin1_General_CP1_CI_AS", 0, 0, 0, 0, []);
        var parity = new LiveLineageParityReport([], [], [], []);
        var tempTable = new TempTableExecShapeReport([], []);
        var execResult = new ExecResultSetsShapeReport([], []);
        var liveResult = new LiveScanResult(current, summary, 1, parity, [], null, [], [], tempTable, execResult, advisory110To160);
        var rendered = ReadableLiveScanWriter.Write(liveResult, "db", ReadableStyle.Text);
        Assert.Contains("cardinality estimator legacy -> default", rendered, StringComparison.Ordinal);

        catalog.EnabledGlobalTraceFlags = new HashSet<int> { 9481 };
        var advisoryWithTf9481 = CompatibilityMigrationAnalyzer.Analyze(
            results,
            catalog,
            lineage,
            current,
            new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

        Assert.True(advisoryWithTf9481.TargetLegacyCardinalityEstimation);
    }

    [Fact]
    public void PlanRegressionAnalyzer_IdenticalPlanShapeWithoutEmpiricalOverrides_IsUnchangedNotRegression()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var table = new CatalogTable(
            SchemaName: "dbo",
            Name: "Events",
            Kind: CatalogTableKind.Table,
            Columns:
            [
                new CatalogColumn("Id", intType, false, false, false, false),
                new CatalogColumn("ColA", intType, false, false, false, false),
                new CatalogColumn("ColB", intType, false, false, false, false),
            ],
            Indexes:
            [
                new CatalogIndex("PK_Events", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true, PageCount: 100),
            ],
            SourcePath: "dbo.Events",
            SourceLine: 0,
            Statistics:
            [
                new CatalogStatisticsInfo("ST_A", false, false, ["ColA"],
                    Properties: new CatalogStatisticsProperties(10_000, 10_000, 1, 10_000, 0),
                    HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 1000.0, 0.0, 0.0)],
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["ColA"], 0.1, 4.0)]),
                new CatalogStatisticsInfo("ST_B", false, false, ["ColB"],
                    Properties: new CatalogStatisticsProperties(10_000, 10_000, 1, 10_000, 0),
                    HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 1000.0, 0.0, 0.0)],
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["ColB"], 0.1, 4.0)]),
            ],
            RowCount: 10_000,
            DataPageCount: 100);

        var catalog = new DatabaseCatalog { CompatibilityLevel = 110 };
        catalog.AddOrReplace(table);

        var parsed = SqlScriptParser.ParseText("dbo.EventsProc", "SELECT Id FROM dbo.Events WHERE ColA = 1 AND ColB = 1;");
        Assert.False(parsed.HasErrors);
        var stmt = ((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];

        var assessment = PlanRegressionAnalyzer.AnalyzeStatement(
            stmt,
            catalog,
            new PlanRegressionRequest(
                "dbo.EventsProc",
                CardinalityModelOptions.Legacy(110),
                CardinalityModelOptions.New(160),
                EmpiricalCardinalityContext.Empty));

        Assert.Equal(assessment.OldPlanSignature, assessment.NewPlanSignature);
        Assert.Equal(PlanMigrationVerdict.Unchanged, assessment.Verdict);
        Assert.Null(assessment.RecommendedFixHint);
    }

    [Fact]
    public void PlanRegressionAnalyzer_RespectsPlanGuides_AndQueryTraceOn9481()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var table = new CatalogTable(
            SchemaName: "dbo",
            Name: "Events",
            Kind: CatalogTableKind.Table,
            Columns:
            [
                new CatalogColumn("Id", intType, false, false, false, false),
                new CatalogColumn("ColA", intType, false, false, false, false),
                new CatalogColumn("ColB", intType, false, false, false, false),
            ],
            Indexes:
            [
                new CatalogIndex("PK_Events", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true, PageCount: 20),
                new CatalogIndex("IX_ColA", CatalogIndexKind.Index, false, ["ColA"], [], IsClustered: false, PageCount: 5),
            ],
            SourcePath: "dbo.Events",
            SourceLine: 0,
            Statistics:
            [
                new CatalogStatisticsInfo("ST_A", false, false, ["ColA"],
                    Properties: new CatalogStatisticsProperties(10_000, 10_000, 1, 10_000, 0),
                    HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 200.0, 0.0, 0.0)],
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["ColA"], 0.02, 4.0)]),
                new CatalogStatisticsInfo("ST_B", false, false, ["ColB"],
                    Properties: new CatalogStatisticsProperties(10_000, 10_000, 1, 10_000, 0),
                    HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 500.0, 0.0, 0.0)],
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["ColB"], 0.05, 4.0)]),
            ],
            RowCount: 10_000,
            DataPageCount: 20);

        var catalog = new DatabaseCatalog { CompatibilityLevel = 110 };
        catalog.AddOrReplace(table);
        catalog.PlanGuides.Add(new CatalogPlanGuide(
            "PG_KeepLegacy",
            "OBJECT",
            "dbo.GuidedProc",
            "SELECT Id, ColB FROM dbo.Events WHERE ColA = 1 AND ColB = 1",
            "OPTION (QUERYTRACEON 9481)"));

        const string sql = """
            CREATE PROCEDURE dbo.GuidedProc
            AS
            BEGIN
                SELECT Id, ColB FROM dbo.Events WHERE ColA = 1 AND ColB = 1;
            END;
            """;
        var parsed = SqlScriptParser.ParseText("dbo.GuidedProc", sql);
        Assert.False(parsed.HasErrors);

        var empirical = new EmpiricalCardinalityContext(
            FilterSelectivityOverrides: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                [EmpiricalCardinalityContext.FilterKey("dbo.Events", ["ColA", "ColB"])] = 0.01,
            });

        var batch = PlanRegressionAnalyzer.AnalyzeScriptsWithCoverage(
            [parsed],
            catalog,
            CardinalityModelOptions.Legacy(110),
            CardinalityModelOptions.New(160),
            empirical);

        Assert.Empty(batch.Assessments);
    }

    [Fact]
    public void PlanRegressionAnalyzer_DifferentPlanShapeWithoutEmpiricalOverrides_IsDataDependentNotRegression()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var table = new CatalogTable(
            SchemaName: "dbo",
            Name: "Events",
            Kind: CatalogTableKind.Table,
            Columns:
            [
                new CatalogColumn("Id", intType, false, false, false, false),
                new CatalogColumn("ColA", intType, false, false, false, false),
                new CatalogColumn("ColB", intType, false, false, false, false),
            ],
            Indexes:
            [
                new CatalogIndex("PK_Events", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true, PageCount: 500),
            ],
            SourcePath: "dbo.Events",
            SourceLine: 0,
            Statistics:
            [
                new CatalogStatisticsInfo("ST_A", false, false, ["ColA"],
                    Properties: new CatalogStatisticsProperties(10_000, 10_000, 2, 10_000, 0),
                    HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 500.0, 0.0, 0.0), new CatalogHistogramStep(2, "2", 0.0, 9_500.0, 0.0, 0.0)],
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["ColA"], 0.05, 4.0)]),
                new CatalogStatisticsInfo("ST_B", false, false, ["ColB"],
                    Properties: new CatalogStatisticsProperties(10_000, 10_000, 2, 10_000, 0),
                    HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 500.0, 0.0, 0.0), new CatalogHistogramStep(2, "2", 0.0, 9_500.0, 0.0, 0.0)],
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["ColB"], 0.05, 4.0)]),
            ],
            RowCount: 10_000,
            DataPageCount: 500);

        var dim = new CatalogTable(
            SchemaName: "dbo",
            Name: "Dim",
            Kind: CatalogTableKind.Table,
            Columns:
            [
                new CatalogColumn("Id", intType, false, false, false, false),
                new CatalogColumn("Name", intType, false, false, false, false),
            ],
            Indexes:
            [
                new CatalogIndex("PK_Dim", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true, PageCount: 50),
            ],
            SourcePath: "dbo.Dim",
            SourceLine: 0,
            Statistics: [],
            RowCount: 5_000,
            DataPageCount: 50);

        var catalog = new DatabaseCatalog { CompatibilityLevel = 110 };
        catalog.AddOrReplace(table);
        catalog.AddOrReplace(dim);

        var parsed = SqlScriptParser.ParseText("dbo.DivergentProc", "SELECT e.Id, d.Name FROM dbo.Events e INNER JOIN dbo.Dim d ON d.Id = e.ColB WHERE e.ColA = 1 AND e.ColB <= 1;");
        Assert.False(parsed.HasErrors);
        var stmt = ((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];

        var assessment = PlanRegressionAnalyzer.AnalyzeStatement(
            stmt,
            catalog,
            new PlanRegressionRequest(
                "dbo.DivergentProc",
                CardinalityModelOptions.Legacy(110),
                CardinalityModelOptions.New(160),
                EmpiricalCardinalityContext.Empty));

        Assert.NotEqual(assessment.OldPlanSignature, assessment.NewPlanSignature);
        Assert.Equal(PlanMigrationVerdict.DataDependent, assessment.Verdict);
        Assert.Null(assessment.RecommendedFixHint);
    }

    [Fact]
    public void Analyzer_DynamicSql_DetectsPinnedStatements_AndIncludesStatementsInPlanCoverage()
    {
        const string sql = """
            CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY, CustomerId INT NOT NULL);
            GO
            CREATE PROCEDURE dbo.DynProc @p INT
            AS
            BEGIN
                EXEC sp_executesql
                    N'SELECT Id FROM dbo.Orders WHERE CustomerId = @c OPTION (USE HINT(''QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_120''));',
                    N'@c INT',
                    @c = @p;
                EXEC sp_executesql
                    N'SELECT Id, CustomerId FROM dbo.Orders WHERE Id = @c;',
                    N'@c INT',
                    @c = @p;
            END;
            """;

        var (results, catalog, lineage, report) = AnalyzeSql(sql, compatibilityLevel: 120, configureCatalog: c =>
        {
            var orders = c.Find("dbo.Orders")!;
            c.AddOrReplace(orders with { RowCount = 10_000, DataPageCount = 100 });
        });

        var advisory = CompatibilityMigrationAnalyzer.Analyze(
            results,
            catalog,
            lineage,
            report,
            new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

        Assert.Contains(advisory.PinnedStatements, p =>
            p.SourcePath == "dbo.TestProc"
            && p.PinnedLevel == 120
            && p.WillBlockTarget);
        Assert.NotNull(advisory.PlanCoverage);
        Assert.Equal(2, advisory.PlanCoverage!.TotalStatements);
        Assert.Equal(2, advisory.PlanCoverage.ModeledStatements);
    }

    [Fact]
    public void Analyzer_UnreadableGlobalTraceFlagsAndScopedLegacyCe_ReportsUnknownInsteadOfFalse()
    {
        const string sql = """
            CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY);
            GO
            CREATE PROCEDURE dbo.TestProc AS SELECT Id FROM dbo.Orders;
            """;

        var (results, catalog, lineage, report) = AnalyzeSql(sql, compatibilityLevel: 150, legacyCe: false, c =>
        {
            c.EnabledGlobalTraceFlags = null;
            c.LegacyCardinalityEstimationEnabled = null;
        });

        var advisory = CompatibilityMigrationAnalyzer.Analyze(
            results,
            catalog,
            lineage,
            report,
            new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: null));

        Assert.Null(advisory.CurrentLegacyCardinalityEstimation);
    }

    [Fact]
    public void PlanRegressionAnalyzer_CompatLevelHintWithLegacyCeScopedOn_PreservesLegacyCeInCurrentEnvironment()
    {
        const string sql = """
            CREATE TABLE dbo.Events (
                Id INT NOT NULL PRIMARY KEY,
                ColA INT NOT NULL,
                ColB INT NOT NULL,
                Payload CHAR(200) NOT NULL
            );
            GO
            CREATE NONCLUSTERED INDEX IX_Events_ColA ON dbo.Events (ColA);
            GO
            CREATE NONCLUSTERED INDEX IX_Events_ColB ON dbo.Events (ColB);
            GO
            CREATE TABLE dbo.Dim (
                Id INT NOT NULL PRIMARY KEY,
                Name CHAR(100) NOT NULL
            );
            """;

        var parsed = SqlScriptParser.ParseText("schema.sql", sql);
        Assert.False(parsed.HasErrors);
        var catalog = CatalogBuilder.Build([parsed]);
        catalog.CompatibilityLevel = 130;
        catalog.LegacyCardinalityEstimationEnabled = true;
        var events = catalog.Find("dbo.Events")!;
        catalog.AddOrReplace(events with
        {
            RowCount = 10_000,
            DataPageCount = 500,
            Statistics =
            [
                new CatalogStatisticsInfo("IX_Events_ColA", false, false, ["ColA"],
                    Properties: new CatalogStatisticsProperties(10_000, 10_000, 1, 10_000, 0),
                    HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 500.0, 0.0, 0.0)],
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["ColA"], 0.05, 4.0)]),
                new CatalogStatisticsInfo("IX_Events_ColB", false, false, ["ColB"],
                    Properties: new CatalogStatisticsProperties(10_000, 10_000, 1, 10_000, 0),
                    HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 500.0, 0.0, 0.0)],
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["ColB"], 0.05, 4.0)]),
            ],
        });
        catalog.AddOrReplace(catalog.Find("dbo.Dim")! with { RowCount = 5_000, DataPageCount = 50 });

        var queryParsed = SqlScriptParser.ParseText("dbo.TestProc", """
            SELECT e.Id, d.Name
            FROM dbo.Events e
            INNER JOIN dbo.Dim d ON d.Id = e.ColB
            WHERE e.ColA = 1 AND e.ColB <= 1
            OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_150'));
            """);
        Assert.False(queryParsed.HasErrors);
        var stmt = ((TSqlScript)queryParsed.Fragment!).Batches[0].Statements[0];

        var currentOptions = CardinalityModelOptions.From(catalog);
        var targetCatalog = catalog.WithOptimizerEnvironment(
            OptimizerEnvironment.From(catalog).Retarget(170, legacyCardinalityEstimation: false, ignoreStatementPins: false));
        var targetOptions = CardinalityModelOptions.From(targetCatalog);

        var assessment = PlanRegressionAnalyzer.AnalyzeStatement(
            stmt,
            catalog,
            new PlanRegressionRequest("dbo.TestProc", currentOptions, targetOptions));

        Assert.NotEqual(PlanMigrationVerdict.Unchanged, assessment.Verdict);
    }

    [Fact]
    public void Analyzer_IncludesMergeStatementsInPlanCoverage()
    {
        const string sql = """
            CREATE TABLE dbo.Target (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL);
            GO
            CREATE TABLE dbo.Source (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL);
            GO
            CREATE PROCEDURE dbo.MergeProc
            AS
            BEGIN
                MERGE INTO dbo.Target AS t
                USING dbo.Source AS s ON t.Id = s.Id
                WHEN MATCHED THEN UPDATE SET t.Val = s.Val;
            END;
            """;

        var (results, catalog, lineage, report) = AnalyzeSql(sql, compatibilityLevel: 120, legacyCe: true, c =>
        {
            c.AddOrReplace(c.Find("dbo.Target")! with { RowCount = 1_000, DataPageCount = 20 });
            c.AddOrReplace(c.Find("dbo.Source")! with { RowCount = 500, DataPageCount = 10 });
        });

        var advisory = CompatibilityMigrationAnalyzer.Analyze(
            results,
            catalog,
            lineage,
            report,
            new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

        Assert.NotNull(advisory.PlanCoverage);
        Assert.Equal(1, advisory.PlanCoverage!.TotalStatements);
    }

    [Fact]
    public void PinnedStatementScanner_DetectsFeedbackAndPreCompilePins()
    {
        const string sql = """
            CREATE PROCEDURE dbo.TestProc
            AS
            BEGIN
                SELECT 1 OPTION (USE HINT('DISABLE_CE_FEEDBACK'));
                SELECT 2 OPTION (USE HINT('DISABLE_DOP_FEEDBACK'));
                SELECT 3 OPTION (USE HINT('DISABLE_BATCH_MODE_MEMORY_GRANT_FEEDBACK'));
                SELECT 4 OPTION (USE HINT('DISABLE_ROW_MODE_MEMORY_GRANT_FEEDBACK'));
                SELECT 5 OPTION (USE HINT('DISABLE_MEMORY_GRANT_FEEDBACK_PERSISTENCE'));
                SELECT 6 OPTION (QUERYTRACEON 11041);
            END;
            """;

        var parsed = SqlScriptParser.ParseText("dbo.TestProc", sql);
        Assert.False(parsed.HasErrors);
        var catalog = CatalogBuilder.Build([parsed]);
        catalog.CompatibilityLevel = 160;

        var pins = PinnedStatementScanner.Scan([parsed], catalog, targetCompatibilityLevel: 170, targetLegacyCardinalityEstimation: false);

        Assert.Equal(6, pins.Count);
        Assert.All(pins, p => Assert.True(p.WillBlockTarget));
    }

    [Fact]
    public void Analyzer_UnknownGlobalTraceFlags_RespectsExplicitLegacyCeTarget()
    {
        const string sql = """
            CREATE PROCEDURE dbo.TestProc
            AS
            BEGIN
                SELECT 1 OPTION (USE HINT('FORCE_DEFAULT_CARDINALITY_ESTIMATION'));
                SELECT 2 OPTION (USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'));
            END;
            """;

        var (results, catalog, lineage, report) = AnalyzeSql(sql, compatibilityLevel: 160, legacyCe: true, c =>
        {
            c.EnabledGlobalTraceFlags = null;
        });

        var advisory = CompatibilityMigrationAnalyzer.Analyze(
            results,
            catalog,
            lineage,
            report,
            new CompatibilityMigrationTarget(160, LegacyCardinalityEstimation: true));

        Assert.True(advisory.TargetLegacyCardinalityEstimation);
        Assert.Contains(advisory.PinnedStatements, p =>
            p.PinDescription.Contains("FORCE_DEFAULT_CARDINALITY_ESTIMATION", StringComparison.Ordinal) && p.WillBlockTarget);
        Assert.Contains(advisory.PinnedStatements, p =>
            p.PinDescription.Contains("FORCE_LEGACY_CARDINALITY_ESTIMATION", StringComparison.Ordinal) && !p.WillBlockTarget);
    }

    [Fact]
    public void PlanRegressionAnalyzer_Compat110QueryTraceOn2312_RespectsTargetLegacyCeOffAndGlobalTf9481()
    {
        const string schemaSql = """
            CREATE TABLE dbo.Items (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, B INT NOT NULL, Payload CHAR(200) NOT NULL);
            GO
            CREATE NONCLUSTERED INDEX IX_A ON dbo.Items (A);
            GO
            CREATE NONCLUSTERED INDEX IX_B ON dbo.Items (B);
            GO
            CREATE TABLE dbo.ItemDim (Id INT NOT NULL PRIMARY KEY, Name CHAR(100) NOT NULL);
            """;

        var schemaParsed = SqlScriptParser.ParseText("schema.sql", schemaSql);
        Assert.False(schemaParsed.HasErrors);
        var catalog = CatalogBuilder.Build([schemaParsed]);
        catalog.CompatibilityLevel = 110;
        catalog.LegacyCardinalityEstimationEnabled = true;
        catalog.EnabledGlobalTraceFlags = new HashSet<int>();
        catalog.AddOrReplace(catalog.Find("dbo.Items")! with
        {
            RowCount = 10_000,
            DataPageCount = 500,
            Statistics =
            [
                new CatalogStatisticsInfo("IX_A", false, false, ["A"],
                    Properties: new CatalogStatisticsProperties(10_000, 10_000, 1, 10_000, 0),
                    HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 500.0, 0.0, 0.0)],
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["A"], 0.05, 4.0)]),
                new CatalogStatisticsInfo("IX_B", false, false, ["B"],
                    Properties: new CatalogStatisticsProperties(10_000, 10_000, 1, 10_000, 0),
                    HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 500.0, 0.0, 0.0)],
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["B"], 0.05, 4.0)]),
            ],
        });
        catalog.AddOrReplace(catalog.Find("dbo.ItemDim")! with { RowCount = 5_000, DataPageCount = 50 });

        var queryParsed = SqlScriptParser.ParseText("dbo.TestProc", """
            SELECT i.Id, d.Name
            FROM dbo.Items i
            INNER JOIN dbo.ItemDim d ON d.Id = i.B
            WHERE i.A = 1 AND i.B <= 1
            OPTION (QUERYTRACEON 2312);
            """);
        Assert.False(queryParsed.HasErrors);
        var select = ((TSqlScript)queryParsed.Fragment!).Batches[0].Statements[0];

        var currentOptions = CardinalityModelOptions.From(catalog);
        var targetCatalog = catalog.WithOptimizerEnvironment(
            OptimizerEnvironment.From(catalog).Retarget(110, legacyCardinalityEstimation: false, ignoreStatementPins: false));
        var targetOptions = CardinalityModelOptions.From(targetCatalog);

        var assessment = PlanRegressionAnalyzer.AnalyzeStatement(
            select,
            catalog,
            new PlanRegressionRequest("dbo.TestProc", currentOptions, targetOptions));

        Assert.NotEqual(PlanMigrationVerdict.Unchanged, assessment.Verdict);

        catalog.LegacyCardinalityEstimationEnabled = false;
        catalog.EnabledGlobalTraceFlags = new HashSet<int> { 9481 };
        var tf9481Current = CardinalityModelOptions.From(catalog);
        var tf9481TargetCatalog = catalog.WithOptimizerEnvironment(
            OptimizerEnvironment.From(catalog).Retarget(110, legacyCardinalityEstimation: false, ignoreStatementPins: false));
        var tf9481Target = CardinalityModelOptions.From(tf9481TargetCatalog);
        var tf9481Assessment = PlanRegressionAnalyzer.AnalyzeStatement(
            select,
            catalog,
            new PlanRegressionRequest("dbo.TestProc", tf9481Current, tf9481Target));
        Assert.Equal(PlanMigrationVerdict.Unchanged, tf9481Assessment.Verdict);
    }

    [Fact]
    public void Analyzer_LegacyToNewCe_SurfacesMstvfEstimateChangeInResolvedAndIntroduced()
    {
        const string sql = """
            CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY);
            GO
            CREATE FUNCTION dbo.GetRows()
            RETURNS @t TABLE (Id INT NOT NULL)
            AS
            BEGIN
                INSERT INTO @t (Id) SELECT Id FROM dbo.Orders;
                RETURN;
            END;
            GO
            CREATE PROCEDURE dbo.TestProc
            AS
            BEGIN
                SELECT o.Id
                FROM dbo.Orders o
                JOIN dbo.GetRows() g ON g.Id = o.Id
                OPTION (USE HINT('DISABLE_INTERLEAVED_EXECUTION_TVF'));
            END;
            """;

        var (results, catalog, lineage, report) = AnalyzeSql(sql, compatibilityLevel: 160, legacyCe: true, c =>
        {
            c.EnabledGlobalTraceFlags = new HashSet<int>();
        });

        var advisory = CompatibilityMigrationAnalyzer.Analyze(
            results,
            catalog,
            lineage,
            report,
            new CompatibilityMigrationTarget(160, LegacyCardinalityEstimation: false));

        Assert.Contains(advisory.Resolved, r =>
            r.RuleId == FindingRuleIds.CompatibilityPerformanceRuleId(CompatibilityPerformanceKind.MstvfFixedEstimate)
            && r.Summary.Contains("1 row", StringComparison.Ordinal));
        Assert.Contains(advisory.Introduced, i =>
            i.RuleId == FindingRuleIds.CompatibilityPerformanceRuleId(CompatibilityPerformanceKind.MstvfFixedEstimate)
            && i.Summary.Contains("100 rows", StringComparison.Ordinal));
    }

    [Fact]
    public void Analyzer_Compat120To140_TableVariableLowCompatEstimate_NotFalselyResolvedAndIntroduced()
    {
        const string sql = """
            CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY);
            GO
            CREATE PROCEDURE dbo.TestProc
            AS
            BEGIN
                DECLARE @t TABLE (Id INT NOT NULL);
                SELECT COUNT(*)
                FROM @t t
                JOIN dbo.Orders o ON o.Id = t.Id;
            END;
            """;

        var (results, catalog, lineage, report) = AnalyzeSql(sql, compatibilityLevel: 120, legacyCe: false);

        var advisory = CompatibilityMigrationAnalyzer.Analyze(
            results,
            catalog,
            lineage,
            report,
            new CompatibilityMigrationTarget(140, LegacyCardinalityEstimation: false));

        Assert.DoesNotContain(advisory.Resolved, r =>
            r.RuleId == FindingRuleIds.QueryAntiPatternTableVariableLowCompatEstimateRuleId);
        Assert.DoesNotContain(advisory.Introduced, i =>
            i.RuleId == FindingRuleIds.QueryAntiPatternTableVariableLowCompatEstimateRuleId);
    }

    [Fact]
    public void Analyzer_UnknownScopedLegacyCe_PreservesUnknownInTargetEnvironment()
    {
        const string sql = """
            CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY);
            GO
            CREATE FUNCTION dbo.GetRows()
            RETURNS @t TABLE (Id INT NOT NULL)
            AS
            BEGIN
                INSERT INTO @t (Id) SELECT Id FROM dbo.Orders;
                RETURN;
            END;
            GO
            CREATE PROCEDURE dbo.TestProc
            AS
            BEGIN
                SELECT o.Id
                FROM dbo.Orders o
                JOIN dbo.GetRows() g ON g.Id = o.Id
                OPTION (USE HINT('DISABLE_INTERLEAVED_EXECUTION_TVF'));
            END;
            """;

        var (results, catalog, lineage, report) = AnalyzeSql(sql, compatibilityLevel: 150, legacyCe: false, c =>
        {
            c.EnabledGlobalTraceFlags = new HashSet<int>();
            c.LegacyCardinalityEstimationEnabled = null;
        });

        var advisory = CompatibilityMigrationAnalyzer.Analyze(
            results,
            catalog,
            lineage,
            report,
            new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: null));

        Assert.DoesNotContain(advisory.Introduced, i =>
            i.RuleId == FindingRuleIds.CompatibilityPerformanceRuleId(CompatibilityPerformanceKind.MstvfFixedEstimate));
    }

    [Fact]
    public void Analyzer_DisableScalarUdfInliningHint_InlineAndPlanGuide_ReportsBlockedByPinAndNotResolved()
    {
        const string sql = """
            CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY);
            GO
            CREATE FUNCTION dbo.DoubleIt(@x INT)
            RETURNS INT
            AS
            BEGIN
                RETURN @x * 2;
            END;
            GO
            CREATE PROCEDURE dbo.TestProc
            AS
            BEGIN
                SELECT dbo.DoubleIt(Id) FROM dbo.Orders OPTION (USE HINT('DISABLE_TSQL_SCALAR_UDF_INLINING'));
                SELECT dbo.DoubleIt(Id) FROM dbo.Orders;
            END;
            """;

        var (results, catalog, lineage, report) = AnalyzeSql(sql, compatibilityLevel: 120, legacyCe: true, c =>
        {
            if (c.TryGetScalarUdfInfo("dbo.DoubleIt", out var info) && info is not null)
            {
                c.AddScalarUdfInfo("dbo.DoubleIt", info with { EngineIsInlineable = true });
            }

            c.PlanGuides.Add(new CatalogPlanGuide(
                "PG_NoInline",
                "OBJECT",
                "dbo.TestProc",
                "SELECT dbo.DoubleIt(Id) FROM dbo.Orders",
                "OPTION (USE HINT('DISABLE_TSQL_SCALAR_UDF_INLINING'))"));
        });

        var advisory = CompatibilityMigrationAnalyzer.Analyze(
            results,
            catalog,
            lineage,
            report,
            new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

        Assert.Equal(2, advisory.BlockedByPin.Count(b => b.RuleId == FindingRuleIds.ScalarUdfProjectionInvocationRuleId));
        Assert.DoesNotContain(advisory.Resolved, r => r.RuleId == FindingRuleIds.ScalarUdfProjectionInvocationRuleId);
    }

    [Fact]
    public void Analyzer_DisableInterleavedExecutionHint_ReportsBlockedByPin()
    {
        const string sql = """
            CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY);
            GO
            CREATE FUNCTION dbo.GetRows()
            RETURNS @t TABLE (Id INT NOT NULL)
            AS
            BEGIN
                INSERT INTO @t (Id) SELECT Id FROM dbo.Orders;
                RETURN;
            END;
            GO
            CREATE PROCEDURE dbo.TestProc
            AS
            BEGIN
                SELECT o.Id FROM dbo.Orders o JOIN dbo.GetRows() g ON g.Id = o.Id
                OPTION (USE HINT('DISABLE_INTERLEAVED_EXECUTION_TVF'));
                SELECT o.Id FROM dbo.Orders o JOIN dbo.GetRows() g ON g.Id = o.Id
                OPTION (QUERYTRACEON 11005);
            END;
            """;

        var (results, catalog, lineage, report) = AnalyzeSql(sql, compatibilityLevel: 120, legacyCe: false);

        var advisory = CompatibilityMigrationAnalyzer.Analyze(
            results,
            catalog,
            lineage,
            report,
            new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

        var mstvfRuleId = FindingRuleIds.CompatibilityPerformanceRuleId(CompatibilityPerformanceKind.MstvfFixedEstimate);
        Assert.Equal(2, advisory.BlockedByPin.Count(b => b.RuleId == mstvfRuleId));
        Assert.DoesNotContain(advisory.Resolved, r => r.RuleId == mstvfRuleId);
    }

    [Fact]
    public void PinnedStatementScanner_GlobalTf9481AndQueryTraceOn2312_AtCompat110_DoesNotBlockLegacyTarget()
    {
        const string sql = """
            CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY);
            GO
            CREATE PROCEDURE dbo.TestProc
            AS
            BEGIN
                SELECT COUNT(*) FROM dbo.Orders OPTION (QUERYTRACEON 2312);
            END;
            """;

        var parsed = SqlScriptParser.ParseText("dbo.TestProc", sql);
        Assert.False(parsed.HasErrors);
        var catalog = CatalogBuilder.Build([parsed]);
        catalog.CompatibilityLevel = 110;
        catalog.LegacyCardinalityEstimationEnabled = false;
        catalog.EnabledGlobalTraceFlags = new HashSet<int> { 9481 };

        var pins = PinnedStatementScanner.Scan([parsed], catalog, targetCompatibilityLevel: 110, targetLegacyCardinalityEstimation: true);
        var pin = Assert.Single(pins);
        Assert.Equal(CardinalityEstimator.Legacy, pin.PinnedEstimator);
        Assert.False(pin.WillBlockTarget);
    }

    [Fact]
    public void Analyzer_DeferredTvAndSessionContextAndOptionalParamPins_ReportBlockedByPin()
    {
        const string sql = """
            CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY, CustomerId INT NOT NULL);
            GO
            CREATE PROCEDURE dbo.TestProc @c INT = NULL
            AS
            BEGIN
                DECLARE @t TABLE (Id INT NOT NULL);
                SELECT COUNT(*) FROM @t t JOIN dbo.Orders o ON o.Id = t.Id
                OPTION (USE HINT('DISABLE_DEFERRED_COMPILATION_TV'));

                SELECT COUNT(*) FROM dbo.Orders WHERE SESSION_CONTEXT(N'k') = 1
                OPTION (QUERYTRACEON 11042);

                SELECT Id FROM dbo.Orders WHERE (@c IS NULL OR CustomerId = @c)
                OPTION (USE HINT('DISABLE_OPTIONAL_PARAMETER_OPTIMIZATION'));
            END;
            """;

        var (results, catalog, lineage, report) = AnalyzeSql(sql, compatibilityLevel: 120, legacyCe: false);

        var advisory = CompatibilityMigrationAnalyzer.Analyze(
            results,
            catalog,
            lineage,
            report,
            new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

        Assert.Contains(advisory.BlockedByPin, b => b.RuleId == FindingRuleIds.QueryAntiPatternTableVariableLowCompatEstimateRuleId);
        Assert.Contains(advisory.BlockedByPin, b => b.RuleId == FindingRuleIds.ForcedSerialRuleId(ForcedSerialFindingKind.NonParallelizableIntrinsic));
        Assert.Contains(advisory.PinnedStatements, p => p.PinDescription.Contains("DISABLE_OPTIONAL_PARAMETER_OPTIMIZATION", StringComparison.Ordinal) && p.WillBlockTarget);
        Assert.Contains(advisory.PinnedStatements, p => p.PinDescription.Contains("QUERYTRACEON 11042", StringComparison.Ordinal) && p.WillBlockTarget);
    }

    [Fact]
    public void Analyzer_UnknownScopedLegacyCeAtCompat160_ReportsUnknownCurrentCe_UnlessGlobalTf2312()
    {
        const string sql = """
            CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY);
            """;

        var parsed = SqlScriptParser.ParseText("dbo.Orders", sql);
        Assert.False(parsed.HasErrors);
        var catalogUnknown = CatalogBuilder.Build([parsed]);
        catalogUnknown.CompatibilityLevel = 160;
        catalogUnknown.LegacyCardinalityEstimationEnabled = null;
        catalogUnknown.EnabledGlobalTraceFlags = new HashSet<int>();
        var lineage = LineageResolver.Resolve(catalogUnknown, [parsed]);
        var reportUnknown = ScanReportBuilder.BuildFromParseResults([parsed], catalogUnknown, lineage);

        var advisoryUnknown = CompatibilityMigrationAnalyzer.Analyze(
            [parsed],
            catalogUnknown,
            lineage,
            reportUnknown,
            new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));
        Assert.Null(advisoryUnknown.CurrentLegacyCardinalityEstimation);

        var catalogTf2312 = CatalogBuilder.Build([parsed]);
        catalogTf2312.CompatibilityLevel = 160;
        catalogTf2312.LegacyCardinalityEstimationEnabled = null;
        catalogTf2312.EnabledGlobalTraceFlags = new HashSet<int> { 2312 };
        var reportTf2312 = ScanReportBuilder.BuildFromParseResults([parsed], catalogTf2312, lineage);

        var advisoryTf2312 = CompatibilityMigrationAnalyzer.Analyze(
            [parsed],
            catalogTf2312,
            lineage,
            reportTf2312,
            new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));
        Assert.False(advisoryTf2312.CurrentLegacyCardinalityEstimation);
    }

    [Fact]
    public void Analyzer_TableVariableStaleEstimateInLoopWithLevelPin_ReportsBlockedByPin()
    {
        const string sql = """
            CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY);
            GO
            CREATE PROCEDURE dbo.LoopPinProc
            AS
            BEGIN
                DECLARE @t TABLE (Id INT NOT NULL);
                DECLARE @i INT = 0;
                WHILE @i < 5
                BEGIN
                    INSERT INTO @t (Id) VALUES (@i);
                    SELECT COUNT(*) FROM @t t JOIN dbo.Orders o ON o.Id = t.Id
                    OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_120'));
                    SET @i += 1;
                END;
            END;
            """;

        var (results, catalog, lineage, report) = AnalyzeSql(sql.Replace("QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_120", "QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_150", StringComparison.Ordinal), compatibilityLevel: 150, legacyCe: false);
        var advisory = CompatibilityMigrationAnalyzer.Analyze(
            results,
            catalog,
            lineage,
            report,
            new CompatibilityMigrationTarget(120, LegacyCardinalityEstimation: false));

        var loopRuleId = FindingRuleIds.QueryAntiPatternRuleId(QueryAntiPatternFindingKind.TableVariableStaleEstimateInLoop);
        Assert.Contains(advisory.BlockedByPin, b => b.RuleId == loopRuleId);
        Assert.DoesNotContain(advisory.Resolved, r => r.RuleId == loopRuleId);
    }

    [Fact]
    public void PinnedStatementScanner_GlobalTf11041_LevelHintDoesNotBlockTarget()
    {
        const string sql = """
            CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY);
            GO
            CREATE PROCEDURE dbo.TestProc
            AS
            BEGIN
                SELECT COUNT(*) FROM dbo.Orders
                OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_120'));
            END;
            """;

        var parsed = SqlScriptParser.ParseText("dbo.TestProc", sql);
        Assert.False(parsed.HasErrors);
        var catalog = CatalogBuilder.Build([parsed]);
        catalog.CompatibilityLevel = 120;
        catalog.LegacyCardinalityEstimationEnabled = false;
        catalog.EnabledGlobalTraceFlags = new HashSet<int> { 11041 };

        var pins = PinnedStatementScanner.Scan([parsed], catalog, targetCompatibilityLevel: 170, targetLegacyCardinalityEstimation: false);
        var pin = Assert.Single(pins);
        Assert.Equal(120, pin.PinnedLevel);
        Assert.False(pin.WillBlockTarget);
    }
}
