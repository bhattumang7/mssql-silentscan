using SilentScan.Core.Catalog;
using SilentScan.Core.Common;

namespace SilentScan.Tests.Predicates;

public sealed class StatementOptimizerModelTests
{
    private static DatabaseCatalog Catalog(
        int? level,
        bool? legacyScoped = false,
        bool hotfixScoped = false,
        int[]? globalFlags = null,
        bool flagsUnreadable = false) => new()
        {
            CompatibilityLevel = level,
            LegacyCardinalityEstimationEnabled = legacyScoped,
            QueryOptimizerHotfixesEnabled = hotfixScoped,
            EnabledGlobalTraceFlags = flagsUnreadable ? null : new HashSet<int>(globalFlags ?? []),
        };

    private static StatementOptimizerModel Model(DatabaseCatalog catalog, string options = "") =>
        OptimizerEnvironment.From(catalog).ForStatement(StatementHints.ParseHintText(options)!);

    [Theory]
    [InlineData(150, "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_110'))", 110)]
    [InlineData(100, "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'))", 170)]
    [InlineData(160, "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_125'))", 160)]
    [InlineData(160, "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_90'))", 160)]
    [InlineData(160, "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_150'), MAXDOP 1)", 150)]
    [InlineData(160, "", 160)]
    public void OptimizerLevel_IsTheDatabaseLevelReplacedOnlyByAnHonouredLevelHint(int databaseLevel, string options, int expected) =>
        Assert.Equal(expected, Model(Catalog(databaseLevel), options).OptimizerLevel);

    [Fact]
    public void OptimizerLevel_IgnoresTheHintWhenTheGlobalSwitchTraceFlagIsOn() =>
        Assert.Equal(150, Model(Catalog(150, globalFlags: [11041]), "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'))").OptimizerLevel);

    [Fact]
    public void OptimizerLevel_IsUnknownWhenTheHintSwitchFlagCannotBeReadAndTheHintChangesTheLevel()
    {
        var model = Model(Catalog(150, flagsUnreadable: true), "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'))");

        Assert.Null(model.OptimizerLevel);
        Assert.Equal(Knowledge.Unknown, model.OptimizerLevelAtLeast(170));
        Assert.Equal(170, model.PreOptimizerLevel);
    }

    [Fact]
    public void LanguageLevel_IsTheDatabaseLevelAndNeverFollowsTheHint()
    {
        var model = Model(Catalog(110), "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'), USE HINT('ENABLE_QUERY_OPTIMIZER_HOTFIXES'))");

        Assert.Equal(110, model.LanguageLevel);
        Assert.Equal(Knowledge.No, model.LanguageAtLeast(130));
        Assert.Equal(Knowledge.Yes, model.OptimizerLevelAtLeast(130));
    }

    [Theory]
    [InlineData("OPTION (USE HINT('ENABLE_QUERY_OPTIMIZER_HOTFIXES'))", false, null, Knowledge.Yes)]
    [InlineData("OPTION (QUERYTRACEON 4199)", false, null, Knowledge.Yes)]
    [InlineData("", true, null, Knowledge.Yes)]
    [InlineData("", false, new[] { 4199 }, Knowledge.Yes)]
    [InlineData("", false, new int[0], Knowledge.No)]
    [InlineData("OPTION (QUERYTRACEON 9481)", false, new int[0], Knowledge.No)]
    public void HotfixSwitch_IsTheOrOfTheHintTheTraceFlagAndTheScopedConfiguration(string options, bool scoped, int[]? flags, Knowledge expected) =>
        Assert.Equal(expected, Model(Catalog(130, hotfixScoped: scoped, globalFlags: flags), options).HotfixSwitch);

    [Fact]
    public void HotfixSwitch_IsUnknownWhenTheGlobalTraceFlagsCannotBeRead() =>
        Assert.Equal(Knowledge.Unknown, Model(Catalog(130, flagsUnreadable: true)).HotfixSwitch);

    [Fact]
    public void GatedCheck_IsLiftedByTheHotfixSwitchButTheDirectCheckIsNot()
    {
        var model = Model(Catalog(130, hotfixScoped: true));

        Assert.Equal(Knowledge.Yes, model.GatedAtLeast(160));
        Assert.Equal(Knowledge.No, model.OptimizerLevelAtLeast(160));
        Assert.Equal(Knowledge.No, model.PreOptimizerLevelAtLeast(160));
    }

    [Fact]
    public void GatedCheck_IsUnknownOnlyWhenTheUnreadableFlagCouldChangeTheAnswer()
    {
        var unreadable = Catalog(130, flagsUnreadable: true);

        Assert.Equal(Knowledge.Unknown, Model(unreadable).GatedAtLeast(160));
        Assert.Equal(Knowledge.Yes, Model(unreadable).GatedAtLeast(130));
        Assert.Equal(Knowledge.No, Model(unreadable).OptimizerLevelAtLeast(160));
    }

    public static TheoryData<int, string, bool?, int[], CardinalityEstimator?> EstimatorCases => new()
    {
        { 160, "", false, [], CardinalityEstimator.New },
        { 110, "", false, [], CardinalityEstimator.Legacy },
        { 120, "", false, [], CardinalityEstimator.New },
        { 160, "", true, [], CardinalityEstimator.Legacy },
        { 160, "OPTION (USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'))", false, [], CardinalityEstimator.Legacy },
        { 160, "OPTION (USE HINT('FORCE_DEFAULT_CARDINALITY_ESTIMATION'))", true, [], CardinalityEstimator.New },
        { 110, "OPTION (USE HINT('FORCE_DEFAULT_CARDINALITY_ESTIMATION'))", false, [], CardinalityEstimator.Legacy },
        { 160, "OPTION (USE HINT('FORCE_DEFAULT_CARDINALITY_ESTIMATION'), USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_110'))", false, [], CardinalityEstimator.Legacy },
        { 160, "OPTION (QUERYTRACEON 9481)", false, [], CardinalityEstimator.Legacy },
        { 110, "OPTION (QUERYTRACEON 2312)", false, [], CardinalityEstimator.New },
        { 110, "OPTION (QUERYTRACEON 2312)", true, [], CardinalityEstimator.Legacy },
        { 160, "OPTION (QUERYTRACEON 2312)", true, [], CardinalityEstimator.New },
        { 160, "OPTION (QUERYTRACEON 2312)", false, [9481], CardinalityEstimator.New },
        { 110, "OPTION (QUERYTRACEON 2312)", false, [9481], CardinalityEstimator.Legacy },
        { 160, "", false, [9481], CardinalityEstimator.Legacy },
        { 110, "", false, [2312], CardinalityEstimator.New },
        { 160, "OPTION (USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'))", false, [2312], CardinalityEstimator.Legacy },
        { 110, "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_150'))", false, [], CardinalityEstimator.New },
        { 160, "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_110'))", false, [], CardinalityEstimator.Legacy },
        { 160, "", null, [], null },
    };

    [Theory]
    [MemberData(nameof(EstimatorCases))]
    public void Estimator_FollowsTheEnginePrecedence(int level, string options, bool? legacyScoped, int[] flags, CardinalityEstimator? expected) =>
        Assert.Equal(expected, Model(Catalog(level, legacyScoped, globalFlags: flags), options).Estimator);

    [Fact]
    public void Estimator_IsUnknownWhenTheGlobalFlagsCannotBeReadAndTheyCouldDecideIt()
    {
        Assert.Null(Model(Catalog(160, flagsUnreadable: true)).Estimator);
        Assert.Equal(CardinalityEstimator.Legacy, Model(Catalog(160, flagsUnreadable: true), "OPTION (USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'))").Estimator);
    }

    [Theory]
    [InlineData(160, "", false, 160)]
    [InlineData(110, "", false, 70)]
    [InlineData(120, "", false, 120)]
    [InlineData(150, "", true, 70)]
    [InlineData(170, "", false, 170)]
    [InlineData(160, "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_130'))", false, 130)]
    [InlineData(100, "OPTION (QUERYTRACEON 2312)", false, 120)]
    public void ModelVersion_IsWhatTheShowplanReports(int level, string options, bool legacyScoped, int expected) =>
        Assert.Equal(expected, Model(Catalog(level, legacyScoped, globalFlags: []), options).CardinalityEstimationModelVersion);

    [Fact]
    public void Retarget_EvaluatesTheSameStatementAtAnotherLevelAndEstimator()
    {
        var environment = OptimizerEnvironment.From(Catalog(130, globalFlags: []));
        var hints = StatementHints.ParseHintText("OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_110'), USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'))")!;

        var current = environment.ForStatement(hints);
        var pinned = environment.Retarget(170, legacyCardinalityEstimation: false, ignoreStatementPins: false).ForStatement(hints);
        var unpinned = environment.Retarget(170, legacyCardinalityEstimation: false, ignoreStatementPins: true).ForStatement(hints);
        var unpinnedLegacy = environment.Retarget(170, legacyCardinalityEstimation: true, ignoreStatementPins: true).ForStatement(hints);

        Assert.Equal(110, current.OptimizerLevel);
        Assert.Equal(110, pinned.OptimizerLevel);
        Assert.Equal(CardinalityEstimator.Legacy, pinned.Estimator);
        Assert.Equal(170, unpinned.OptimizerLevel);
        Assert.Equal(CardinalityEstimator.New, unpinned.Estimator);
        Assert.Equal(CardinalityEstimator.Legacy, unpinnedLegacy.Estimator);
        Assert.Equal(170, unpinned.LanguageLevel);
    }

    [Fact]
    public void Retarget_KeepsTheHotfixHintBecauseItIsNotAPin()
    {
        var environment = OptimizerEnvironment.From(Catalog(130, globalFlags: []));
        var hints = StatementHints.ParseHintText("OPTION (USE HINT('ENABLE_QUERY_OPTIMIZER_HOTFIXES'))")!;

        Assert.Equal(Knowledge.Yes, environment.Retarget(140, false, ignoreStatementPins: true).ForStatement(hints).HotfixSwitch);
    }

    [Fact]
    public void QueryStoreHint_ReplacesTheInlineHintsAndThePlanGuide()
    {
        var catalog = Catalog(160, globalFlags: []);
        catalog.PlanGuides.Add(new CatalogPlanGuide("g", "OBJECT", "dbo.P", "SELECT 1", "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_130'))"));
        catalog.QueryStoreHints.Add(new CatalogQueryStoreHint("dbo.P", "select  1", "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_150'))"));
        var inline = StatementHints.ParseHintText("OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_110'))")!;
        var environment = OptimizerEnvironment.From(catalog);

        var viaGuideOnly = environment.ForStatement(inline, "dbo.P", "SELECT   1;");
        var other = environment.ForStatement(inline, "dbo.Q", "SELECT 1");

        Assert.Equal(HintSource.PlanGuide, viaGuideOnly.Source);
        Assert.Equal(130, viaGuideOnly.OptimizerLevel);
        Assert.False(viaGuideOnly.HintsCertain);
        Assert.Equal(HintSource.Inline, other.Source);
        Assert.Equal(110, other.OptimizerLevel);

        catalog.QueryStoreHints.Clear();
        catalog.QueryStoreHints.Add(new CatalogQueryStoreHint("dbo.P", "SELECT 1", "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_150'))"));
        var both = OptimizerEnvironment.From(catalog).ForStatement(inline, "dbo.P", "SELECT 1");

        Assert.Equal(HintSource.QueryStore, both.Source);
        Assert.Equal(150, both.OptimizerLevel);
    }

    [Fact]
    public void HintsAreUncertain_WhenTheModuleHasAGuideThatDoesNotMatchTheStatementText()
    {
        var catalog = Catalog(160, globalFlags: []);
        catalog.PlanGuides.Add(new CatalogPlanGuide("g", "OBJECT", "dbo.P", "SELECT 2", "OPTION (RECOMPILE)"));
        var environment = OptimizerEnvironment.From(catalog);

        Assert.False(environment.ForStatement([], "dbo.P", "SELECT 1").HintsCertain);
        Assert.False(environment.ForStatement([], "dbo.P", null).HintsCertain);
        Assert.True(environment.ForStatement([], "dbo.Other", "SELECT 1").HintsCertain);
    }

    [Fact]
    public void HintsAreUncertain_WhenThePlanGuidesCouldNotBeRead()
    {
        var catalog = Catalog(160, globalFlags: []);
        catalog.PlanGuidesUnreadable = true;

        Assert.False(OptimizerEnvironment.From(catalog).ForStatement([]).HintsCertain);
    }

    [Fact]
    public void QueryTraceOnFlags_ListsTheStatementFlags() =>
        Assert.Equal([2312, 4199], StatementHints.QueryTraceOnFlags(StatementHints.ParseHintText("OPTION (QUERYTRACEON 4199, QUERYTRACEON 2312, MAXDOP 1)")!).Order());
}
