using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting;
using SilentScan.Core.Reporting.Readable;
using SilentScan.Core.Rules;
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
            results, catalog, lineage, report, new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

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
            results, catalog, lineage, report, new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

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
            results, catalog, lineage, report, new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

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
            results, catalog, lineage, augmented, new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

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
            results, catalog, lineage, current, new CompatibilityMigrationTarget(160, LegacyCardinalityEstimation: false));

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
            results, catalog, lineage, current, new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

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
            results, catalog, lineage, current, new CompatibilityMigrationTarget(120, LegacyCardinalityEstimation: true));

        Assert.NotEmpty(advisory.SilentResultChanges);
        Assert.DoesNotContain(advisory.Resolved, r => advisory.SilentResultChanges.Any(s =>
            s.RuleId == r.RuleId && s.SourcePath == r.SourcePath && s.Line == r.Line && s.Column == r.Column));
    }
}
