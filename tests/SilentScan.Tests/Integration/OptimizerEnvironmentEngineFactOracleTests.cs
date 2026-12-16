using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Tests.Support;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class OptimizerEnvironmentEngineFactOracleTests : OracleTestFixture
{
    private const string Probe = "SELECT COUNT(*) FROM dbo.Events WHERE AccountId = 7";

    private const int RejectedLevelHintErrorNumber = 10715;

    private static readonly int[] DatabaseLevels = [100, 110, 120, 130, 150, 160, 170];

    private static readonly int[] HonouredLevels = [100, 110, 120, 130, 140, 150, 160, 170];

    private static readonly int[] UnhonouredLevels = [90, 105, 125, 135, 145, 180, 99];

    private static readonly (string[] UseHints, int[] TraceFlags)[] HintShapes =
    [
        ([], []),
        (["FORCE_LEGACY_CARDINALITY_ESTIMATION"], []),
        (["FORCE_DEFAULT_CARDINALITY_ESTIMATION"], []),
        (["ENABLE_QUERY_OPTIMIZER_HOTFIXES"], []),
        ([], [9481]),
        ([], [2312]),
        ([], [9481, 2312]),
        ([], [4199]),
        (["QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_100"], []),
        (["QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_110"], []),
        (["QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_120"], []),
        (["QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_130"], []),
        (["QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_140"], []),
        (["QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_150"], []),
        (["QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160"], []),
        (["QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170"], []),
        (["QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_150", "FORCE_LEGACY_CARDINALITY_ESTIMATION"], []),
        (["QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_110", "FORCE_DEFAULT_CARDINALITY_ESTIMATION"], []),
        (["QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170", "FORCE_DEFAULT_CARDINALITY_ESTIMATION"], []),
        (["QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_110"], [2312]),
        (["QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170"], [9481]),
        (["QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_130"], [9481, 2312]),
    ];

    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;

    protected override string Ddl => """
        CREATE TABLE dbo.Events (EventId INT NOT NULL PRIMARY KEY, AccountId INT NOT NULL, Other INT NOT NULL, HappenedAt DATETIME NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
        CREATE INDEX IX_Events_Account ON dbo.Events (AccountId);
        GO
        INSERT INTO dbo.Events (EventId, AccountId, Other, HappenedAt)
        SELECT n, n % 2000 + 1, n % 50, DATEADD(MINUTE, n, '2020-01-01')
        FROM (SELECT TOP (60000) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS INT) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) AS numbers;
        GO
        """;

    private static string OptionClause((string[] UseHints, int[] TraceFlags) shape)
    {
        var parts = new List<string>();
        if (shape.UseHints.Length > 0)
        {
            parts.Add($"USE HINT({string.Join(", ", shape.UseHints.Select(h => $"'{h}'"))})");
        }

        parts.AddRange(shape.TraceFlags.Select(flag => $"QUERYTRACEON {flag.ToString(CultureInfo.InvariantCulture)}"));
        return parts.Count == 0 ? string.Empty : $" OPTION ({string.Join(", ", parts)})";
    }

    private static string? ModelVersionOf(XDocument plan) =>
        plan.Descendants(ShowPlan.Ns + "StmtSimple").Select(s => (string?)s.Attribute("CardinalityEstimationModelVersion")).FirstOrDefault(v => v is not null);

    private async Task SetLevelAsync(int level) =>
        await new DatabaseProvisioner(Options).SetCompatibilityLevelAsync(DatabaseName, level);

    private async Task<DatabaseCatalog> ReadCatalogAsync() =>
        await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();

    [Fact]
    public async Task ModelVersion_MatchesTheShowplanAcrossLevelsEstimatorSettingsAndHints()
    {
        var failures = new List<string>();
        foreach (var legacyScoped in new[] { false, true })
        {
            await new DatabaseProvisioner(Options).SetEstimatorAsync(DatabaseName, legacyScoped);
            foreach (var level in DatabaseLevels)
            {
                await SetLevelAsync(level);
                var catalog = await ReadCatalogAsync();
                Assert.Equal(level, catalog.CompatibilityLevel);
                Assert.Equal(legacyScoped, catalog.LegacyCardinalityEstimationEnabled);
                var environment = OptimizerEnvironment.From(catalog);
                foreach (var shape in HintShapes)
                {
                    var clause = OptionClause(shape);
                    var model = environment.ForStatement(StatementHints.ParseHintText(clause)!);
                    var observed = ModelVersionOf(await PlanInSessionAsync(string.Empty, Probe + clause));
                    if (observed != model.CardinalityEstimationModelVersion?.ToString(CultureInfo.InvariantCulture))
                    {
                        failures.Add($"level {level} legacyScoped {legacyScoped}{clause}: engine {observed}, model {model.CardinalityEstimationModelVersion}");
                    }
                }
            }
        }

        Assert.True(failures.Count == 0, string.Join('\n', failures));
    }

    [Fact]
    public async Task LevelHint_OnlyTheHonouredSetPinsTheLevelAndTheRestIsRejected()
    {
        await SetLevelAsync(160);
        var catalog = await ReadCatalogAsync();
        var environment = OptimizerEnvironment.From(catalog);
        var failures = new List<string>();
        foreach (var hinted in UnhonouredLevels.Concat(HonouredLevels))
        {
            var clause = $" OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{hinted.ToString(CultureInfo.InvariantCulture)}'))";
            var model = environment.ForStatement(StatementHints.ParseHintText(clause)!);
            var honoured = HonouredLevels.Contains(hinted);
            var rejected = await IsRejectedAsync(Probe + clause);
            var expectedLevel = honoured ? Math.Min(hinted, catalog.EngineMajorVersion!.Value * 10) : 160;
            if (rejected == honoured || model.PinsOptimizerLevel != honoured || model.OptimizerLevel != expectedLevel)
            {
                failures.Add($"hint {hinted}: engine rejected {rejected}, model pins {model.PinsOptimizerLevel}, level {model.OptimizerLevel}");
            }
        }

        Assert.True(failures.Count == 0, string.Join('\n', failures));
    }

    [Theory]
    [InlineData(110)]
    [InlineData(130)]
    public async Task LatestLevelHint_IsCappedAtTheLatestLevelOfTheEngine(int databaseLevel)
    {
        await SetLevelAsync(databaseLevel);
        var catalog = await ReadCatalogAsync();
        var clause = " OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'))";
        var model = OptimizerEnvironment.From(catalog).ForStatement(StatementHints.ParseHintText(clause)!);
        var observed = ModelVersionOf(await PlanInSessionAsync(string.Empty, Probe + clause));
        Assert.Equal(observed, model.CardinalityEstimationModelVersion?.ToString(CultureInfo.InvariantCulture));
        Assert.Equal(Math.Min(170, catalog.EngineMajorVersion!.Value * 10), model.OptimizerLevel);
    }

    private async Task<bool> IsRejectedAsync(string probe)
    {
        try
        {
            await PlanInSessionAsync(string.Empty, probe);
            return false;
        }
        catch (SqlException ex) when (ex.Number == RejectedLevelHintErrorNumber)
        {
            return true;
        }
    }

    [Fact]
    public async Task HotfixSwitch_LiftsOnlyTheGatedBehaviourAndNeverTheDirectLevelComparison()
    {
        const string windowProbe = "DECLARE @a INT = 7; SELECT n.EventId FROM (SELECT EventId, AccountId, Other, ROW_NUMBER() OVER (PARTITION BY AccountId ORDER BY HappenedAt) AS Position FROM dbo.Events) AS n WHERE n.AccountId = @a AND n.Position = 1";
        const string sessionContextProbe = "SELECT Other, COUNT_BIG(*) AS Cnt FROM dbo.Events AS a WHERE CAST(SESSION_CONTEXT(N'k') AS INT) IS NULL AND a.EventId IN (SELECT EventId FROM dbo.Events WHERE Other > 0) GROUP BY Other";
        var sources = new (string Name, string Clause, bool Scoped)[]
        {
            ("none", string.Empty, false),
            ("hint", " OPTION (USE HINT('ENABLE_QUERY_OPTIMIZER_HOTFIXES'))", false),
            ("traceflag", " OPTION (QUERYTRACEON 4199)", false),
            ("scoped", string.Empty, true),
            ("other traceflag", " OPTION (QUERYTRACEON 9481)", false),
        };
        var failures = new List<string>();
        try
        {
            foreach (var (name, clause, scoped) in sources)
            {
                await ExecuteAsync($"ALTER DATABASE SCOPED CONFIGURATION SET QUERY_OPTIMIZER_HOTFIXES = {(scoped ? "ON" : "OFF")};");
                await SetLevelAsync(150);
                var gatedModel = OptimizerEnvironment.From(await ReadCatalogAsync()).ForStatement(StatementHints.ParseHintText(clause)!);
                var plan = XDocument.Parse(await CaptureActualPlanAsync(windowProbe + clause));
                var seeks = ShowPlan.SeekedColumns(plan, "Events").Contains("AccountId");
                var gated = gatedModel.GatedAtLeast(160);
                if (gated == Knowledge.Unknown || seeks != (gated == Knowledge.Yes))
                {
                    failures.Add($"{name}: window pushdown seeks {seeks}, model gated {gated}");
                }

                await SetLevelAsync(140);
                var directModel = OptimizerEnvironment.From(await ReadCatalogAsync()).ForStatement(StatementHints.ParseHintText(clause)!);
                var reason = ShowPlan.NonParallelPlanReason(await PlanInSessionAsync(string.Empty, sessionContextProbe + clause));
                var serial = directModel.OptimizerLevelAtLeast(150) == Knowledge.No;
                if (serial != (reason == "NonParallelizableIntrinsicFunction"))
                {
                    failures.Add($"{name}: session context reason '{reason}', model direct {directModel.OptimizerLevelAtLeast(150)}");
                }
            }
        }
        finally
        {
            await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION SET QUERY_OPTIMIZER_HOTFIXES = OFF;");
        }

        Assert.True(failures.Count == 0, string.Join('\n', failures));
    }

    [Fact]
    public async Task QueryStoreHint_ReplacesTheInlineHintsAndTheCatalogReaderSeesIt()
    {
        await SetLevelAsync(160);
        await ExecuteAsync("ALTER DATABASE CURRENT SET QUERY_STORE = ON; ALTER DATABASE CURRENT SET QUERY_STORE (OPERATION_MODE = READ_WRITE, QUERY_CAPTURE_MODE = ALL);");
        const string statement = "SELECT COUNT(*) FROM dbo.Events WHERE AccountId = 7 OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_130'))";
        await ExecuteAsync($"CREATE PROCEDURE dbo.QueryStoreHinted AS BEGIN {statement}; END");
        var inlineCatalog = await ReadCatalogAsync();
        var inlineModel = OptimizerEnvironment.From(inlineCatalog).ForStatement(StatementHints.ParseHintText(" OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_130'))")!, "dbo.QueryStoreHinted", statement);
        var beforeVersion = ModelVersionOf(XDocument.Parse(await CaptureActualPlanAsync("EXEC dbo.QueryStoreHinted")));

        await ExecuteAsync("EXEC sys.sp_query_store_flush_db;");
        var queryId = await ScalarAsync<long>("SELECT TOP (1) q.query_id FROM sys.query_store_query q WHERE q.object_id = OBJECT_ID(N'dbo.QueryStoreHinted');");
        await ExecuteAsync($"EXEC sys.sp_query_store_set_hints @query_id = {queryId.ToString(CultureInfo.InvariantCulture)}, @value = N'OPTION (MAXDOP 1)';");
        var storeCatalog = await ReadCatalogAsync();
        var storeModel = OptimizerEnvironment.From(storeCatalog).ForStatement(StatementHints.ParseHintText(" OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_130'))")!, "dbo.QueryStoreHinted", statement);
        var afterVersion = ModelVersionOf(XDocument.Parse(await CaptureActualPlanAsync("EXEC dbo.QueryStoreHinted")));

        Assert.Equal(HintSource.Inline, inlineModel.Source);
        Assert.Equal(inlineModel.CardinalityEstimationModelVersion?.ToString(CultureInfo.InvariantCulture), beforeVersion);
        Assert.Equal("130", beforeVersion);
        Assert.Single(storeCatalog.QueryStoreHints);
        Assert.Equal(HintSource.QueryStore, storeModel.Source);
        Assert.True(storeModel.HintsCertain);
        Assert.Equal(storeModel.CardinalityEstimationModelVersion?.ToString(CultureInfo.InvariantCulture), afterVersion);
        Assert.Equal("160", afterVersion);
    }

    [Fact]
    public async Task PlanGuide_ReplacesTheInlineHintsAndTheCatalogReaderSeesIt()
    {
        await SetLevelAsync(160);
        const string statement = "SELECT COUNT(*) FROM dbo.Events WHERE AccountId = 7 OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_130'))";
        await ExecuteAsync($"CREATE PROCEDURE dbo.GuideHinted AS BEGIN {statement}; END");
        var inlineHints = StatementHints.ParseHintText(" OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_130'))")!;
        var beforeVersion = ModelVersionOf(XDocument.Parse(await CaptureActualPlanAsync("EXEC dbo.GuideHinted")));

        await ExecuteAsync($"EXEC sys.sp_create_plan_guide @name = N'GuideForHinted', @stmt = N'{statement.Replace("'", "''", StringComparison.Ordinal)}', @type = N'OBJECT', @module_or_batch = N'dbo.GuideHinted', @params = NULL, @hints = N'OPTION (MAXDOP 1)';");
        var catalog = await ReadCatalogAsync();
        var model = OptimizerEnvironment.From(catalog).ForStatement(inlineHints, "dbo.GuideHinted", statement);
        var afterVersion = ModelVersionOf(XDocument.Parse(await CaptureActualPlanAsync("EXEC dbo.GuideHinted")));

        Assert.Equal("130", beforeVersion);
        Assert.Single(catalog.PlanGuides);
        Assert.Equal(HintSource.PlanGuide, model.Source);
        Assert.True(model.HintsCertain);
        Assert.Equal(model.CardinalityEstimationModelVersion?.ToString(CultureInfo.InvariantCulture), afterVersion);
        Assert.Equal("160", afterVersion);
    }

    [Fact]
    public async Task GlobalTraceFlags_TheReaderReportsTheSetTheEngineReports()
    {
        var catalog = await ReadCatalogAsync();
        var engine = await RowsAsync("DBCC TRACESTATUS(-1) WITH NO_INFOMSGS;");

        Assert.NotNull(catalog.EnabledGlobalTraceFlags);
        Assert.Equal(
            engine.Where(row => Convert.ToInt32(row[2], CultureInfo.InvariantCulture) == 1).Select(row => Convert.ToInt32(row[0], CultureInfo.InvariantCulture)).Order(),
            catalog.EnabledGlobalTraceFlags!.Order());
    }

    [Fact]
    public async Task TemplatePlanGuide_DoesNotReplaceInlineHints_MatchesSqlServer()
    {
        await SetLevelAsync(160);
        const string statement = "SELECT COUNT(*) FROM dbo.Events WHERE AccountId = 7 OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_130'))";
        var inlineHints = StatementHints.ParseHintText(" OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_130'))")!;

        await ExecuteAsync(
            """
            DECLARE @stmt NVARCHAR(MAX), @params NVARCHAR(MAX);
            EXEC sys.sp_get_query_template
                @querytext = N'SELECT COUNT(*) FROM dbo.Events WHERE AccountId = 7 OPTION (USE HINT(''QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_130''))',
                @templatetext = @stmt OUTPUT,
                @parameters = @params OUTPUT;
            EXEC sys.sp_create_plan_guide
                @name = N'TemplateGuideForEvents',
                @stmt = @stmt,
                @type = N'TEMPLATE',
                @module_or_batch = NULL,
                @params = @params,
                @hints = N'OPTION (PARAMETERIZATION FORCED)';
            """);

        var afterVersion = ModelVersionOf(XDocument.Parse(await CaptureActualPlanAsync(statement)));
        Assert.Equal("130", afterVersion);

        var catalog = await ReadCatalogAsync();
        catalog.PlanGuides.Add(new SilentScan.Core.Catalog.CatalogPlanGuide(
            "TemplateGuideForEventsDirect",
            "TEMPLATE",
            null,
            statement,
            "OPTION (PARAMETERIZATION FORCED)"));

        var model = OptimizerEnvironment.From(catalog).ForStatement(inlineHints, null, statement);
        Assert.Equal(HintSource.Inline, model.Source);
        Assert.Equal("130", model.CardinalityEstimationModelVersion?.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task UsePlanXmlGuide_AndTokenStreamMatchWithComments_MatchSqlServer()
    {
        await SetLevelAsync(160);
        const string procStmt = "SELECT /* c */ COUNT(*) FROM dbo.Events WHERE AccountId = 7 OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_130'))";
        await ExecuteAsync($"CREATE PROCEDURE dbo.GuideTokenProc AS BEGIN {procStmt}; END");
        var inlineHints = StatementHints.ParseHintText(" OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_130'))")!;

        var planXml = await CaptureActualPlanAsync("EXEC dbo.GuideTokenProc");
        await ExecuteAsync($"EXEC sys.sp_create_plan_guide @name = N'TokenGuide', @stmt = N'{procStmt.Replace("'", "''", StringComparison.Ordinal)}', @type = N'OBJECT', @module_or_batch = N'dbo.GuideTokenProc', @params = NULL, @hints = N'OPTION (MAXDOP 1)';");

        var afterVersion = ModelVersionOf(XDocument.Parse(await CaptureActualPlanAsync("EXEC dbo.GuideTokenProc")));
        Assert.Equal("160", afterVersion);

        var catalog = await ReadCatalogAsync();
        catalog.PlanGuides.Clear();
        catalog.PlanGuides.Add(new SilentScan.Core.Catalog.CatalogPlanGuide(
            "TokenGuideNormalized",
            "OBJECT",
            "dbo.GuideTokenProc",
            "SELECT COUNT ( * ) FROM dbo.Events WHERE AccountId = 7 OPTION ( USE HINT ( 'QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_130' ) )",
            "OPTION (MAXDOP 1)"));

        var tokenModel = OptimizerEnvironment.From(catalog).ForStatement(inlineHints, "dbo.GuideTokenProc", procStmt);
        Assert.Equal(HintSource.PlanGuide, tokenModel.Source);
        Assert.True(tokenModel.HintsCertain);
        Assert.Equal("160", tokenModel.CardinalityEstimationModelVersion?.ToString(CultureInfo.InvariantCulture));

        catalog.PlanGuides.Clear();
        catalog.PlanGuides.Add(new SilentScan.Core.Catalog.CatalogPlanGuide(
            "UsePlanGuide",
            "OBJECT",
            "dbo.GuideTokenProc",
            procStmt,
            planXml));

        var xmlModel = OptimizerEnvironment.From(catalog).ForStatement(inlineHints, "dbo.GuideTokenProc", procStmt);
        Assert.Equal(HintSource.PlanGuide, xmlModel.Source);
        Assert.True(xmlModel.HintsCertain);
        Assert.Contains(xmlModel.EffectiveHints, h => h.HintKind == Microsoft.SqlServer.TransactSql.ScriptDom.OptimizerHintKind.UsePlan);
    }
}
