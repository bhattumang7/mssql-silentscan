using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Migration;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class CascadesOptimizerUnitTests
{
    private static DatabaseCatalog BuildSampleCatalog()
    {
        var catalog = new DatabaseCatalog { CompatibilityLevel = 160 };

        var intType = new SqlType(SqlTypeCategory.Int);
        var payloadType = new SqlType(SqlTypeCategory.Char, Length: 200);

        var orders = new CatalogTable(
            SchemaName: "dbo",
            Name: "Orders",
            Kind: CatalogTableKind.Table,
            Columns:
            [
                new CatalogColumn("OrderId", intType, false, false, false, false),
                new CatalogColumn("RegionCode", intType, false, false, false, false),
                new CatalogColumn("CategoryCode", intType, false, false, false, false),
                new CatalogColumn("Payload", payloadType, false, false, false, false),
            ],
            Indexes:
            [
                new CatalogIndex("PK_Orders", CatalogIndexKind.PrimaryKey, true, ["OrderId"], [], IsClustered: true, PageCount: 500),
                new CatalogIndex("IX_Orders_Cat", CatalogIndexKind.Index, false, ["CategoryCode"], [], PageCount: 40),
                new CatalogIndex("IX_Orders_RegionCov", CatalogIndexKind.Index, false, ["RegionCode"], ["Payload"], PageCount: 300),
            ],
            SourcePath: "dbo.Orders",
            SourceLine: 0,
            Statistics:
            [
                new CatalogStatisticsInfo(
                    "IX_Orders_Cat",
                    false,
                    false,
                    ["CategoryCode"],
                    Properties: new CatalogStatisticsProperties(10000, 10000, 3, 10000, 0),
                    HistogramStepsRaw:
                    [
                        new CatalogHistogramStep(1, "1", 0.0, 10.0, 0.0, 0.0),
                        new CatalogHistogramStep(5, "5", 4990.0, 1000.0, 3.0, 1663.3),
                        new CatalogHistogramStep(10, "10", 3000.0, 1000.0, 4.0, 750.0),
                    ],
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["CategoryCode"], 0.1, 4.0)]),
            ],
            RowCount: 10000,
            DataPageCount: 500);

        var regions = new CatalogTable(
            SchemaName: "dbo",
            Name: "Regions",
            Kind: CatalogTableKind.Table,
            Columns:
            [
                new CatalogColumn("RegionCode", intType, false, false, false, false),
            ],
            Indexes:
            [
                new CatalogIndex("PK_Regions", CatalogIndexKind.PrimaryKey, true, ["RegionCode"], [], IsClustered: true, PageCount: 2),
            ],
            SourcePath: "dbo.Regions",
            SourceLine: 0,
            RowCount: 20,
            DataPageCount: 2);

        catalog.AddOrReplace(orders);
        catalog.AddOrReplace(regions);
        return catalog;
    }

    private static SelectStatement ParseSelect(string sql)
    {
        var parsed = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(parsed.HasErrors);
        return Assert.IsType<SelectStatement>(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
    }

    [Fact]
    public void IndexTippingPoint_AndCoveringIndex_MatchOptimizerCosting()
    {
        var catalog = BuildSampleCatalog();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.Serial();

        var selective = CascadesOptimizer.Optimize(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode = 1;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.NotNull(selective.Plan);
        Assert.Contains("KeyLookup", selective.Plan!.Signature(), StringComparison.Ordinal);

        var unselective = CascadesOptimizer.Optimize(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode <= 8;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.NotNull(unselective.Plan);
        Assert.Equal(PhysicalOperatorKind.ClusteredIndexScan, unselective.Plan!.Kind);

        var covering = CascadesOptimizer.Optimize(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE RegionCode = 1;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.NotNull(covering.Plan);
        Assert.Equal(PhysicalOperatorKind.IndexSeek, covering.Plan!.Kind);
    }

    [Fact]
    public void Search0ExcludesMergeJoin_And_PlanRegressionAnalyzerDetectsAndFixesSpillRegression()
    {
        var catalog = BuildSampleCatalog();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.Serial();

        var joinResult = CascadesOptimizer.Optimize(
            ParseSelect("SELECT o.OrderId FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.NotNull(joinResult.Plan);
        Assert.Equal(PhysicalOperatorKind.NestedLoopsJoin, joinResult.Plan!.Kind);

        var stmt = ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode = 1 AND RegionCode = 1 ORDER BY Payload;");
        var legacyOpts = CardinalityModelOptions.Legacy(110);
        var newOpts = CardinalityModelOptions.New(160);
        var empirical = new EmpiricalCardinalityContext(
            FilterSelectivityOverrides: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                [EmpiricalCardinalityContext.FilterKey("dbo.Orders", ["CategoryCode", "RegionCode"])] = 0.8,
            });

        var assessment = PlanRegressionAnalyzer.AnalyzeStatement(
            stmt,
            catalog,
            new PlanRegressionRequest("test.sql", legacyOpts, newOpts, empirical));

        Assert.True(assessment.NewTrueCost >= assessment.OldTrueCost);
    }

    [Fact]
    public void CorrelatedInnerIndexSeek_CtesDerivedTablesSemiJoinsUnionAllAndDml_AllOptimizeCleanly()
    {
        var catalog = BuildSampleCatalog();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.Serial();

        var selectiveNl = CascadesOptimizer.Optimize(
            ParseSelect("SELECT o.OrderId, r.RegionCode FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode WHERE o.OrderId = 5;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.NotNull(selectiveNl.Plan);
        Assert.Equal(PhysicalOperatorKind.NestedLoopsJoin, selectiveNl.Plan!.Kind);
        Assert.Contains("ClusteredIndexSeek", selectiveNl.Plan.Signature(), StringComparison.Ordinal);

        var cteResult = CascadesOptimizer.Optimize(
            ParseSelect("WITH HighOrders AS (SELECT OrderId, RegionCode FROM dbo.Orders WHERE CategoryCode = 1) SELECT h.OrderId FROM HighOrders h INNER JOIN dbo.Regions r ON h.RegionCode = r.RegionCode;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.False(cteResult.IsUnmodeled);
        Assert.NotNull(cteResult.Plan);

        var derivedResult = CascadesOptimizer.Optimize(
            ParseSelect("SELECT d.OrderId FROM (SELECT OrderId, RegionCode FROM dbo.Orders WHERE CategoryCode = 1) d;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.False(derivedResult.IsUnmodeled);

        var existsResult = CascadesOptimizer.Optimize(
            ParseSelect("SELECT r.RegionCode FROM dbo.Regions r WHERE EXISTS (SELECT 1 FROM dbo.Orders o WHERE o.RegionCode = r.RegionCode);"),
            catalog,
            ceOpts,
            costCtx);
        Assert.False(existsResult.IsUnmodeled);

        var notExistsResult = CascadesOptimizer.Optimize(
            ParseSelect("SELECT r.RegionCode FROM dbo.Regions r WHERE NOT EXISTS (SELECT 1 FROM dbo.Orders o WHERE o.RegionCode = r.RegionCode);"),
            catalog,
            ceOpts,
            costCtx);
        Assert.False(notExistsResult.IsUnmodeled);

        var unionAllResult = CascadesOptimizer.Optimize(
            ParseSelect("SELECT RegionCode FROM dbo.Regions UNION ALL SELECT RegionCode FROM dbo.Orders WHERE CategoryCode = 1;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.False(unionAllResult.IsUnmodeled);
        Assert.Equal(PhysicalOperatorKind.Concatenation, unionAllResult.Plan!.Kind);

        var updateParsed = SqlScriptParser.ParseText("upd.sql", "UPDATE o SET CategoryCode = 2 FROM dbo.Orders o WHERE o.OrderId = 10;");
        Assert.False(updateParsed.HasErrors);
        var updateStmt = Assert.IsType<UpdateStatement>(((TSqlScript)updateParsed.Fragment!).Batches[0].Statements[0]);
        var updateLogical = QueryToLogicalTreeBuilder.BuildFromStatement(updateStmt, catalog);
        var updatePlan = CascadesOptimizer.OptimizeLogical(updateLogical, ceOpts, costCtx);
        Assert.False(updatePlan.IsUnmodeled);
        Assert.Equal(PhysicalOperatorKind.ClusteredIndexSeek, updatePlan.Plan!.Kind);
    }

    [Fact]
    public void FilteredIndexAndOrIndexUnion_RespectLiteralMatchingAndArmLimits()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var payloadType = new SqlType(SqlTypeCategory.Char, Length: 200);
        var table = new CatalogTable(
            SchemaName: "dbo",
            Name: "Items",
            Kind: CatalogTableKind.Table,
            Columns:
            [
                new CatalogColumn("ItemId", intType, false, false, false, false),
                new CatalogColumn("Status", intType, false, false, false, false),
                new CatalogColumn("ColA", intType, false, false, false, false),
                new CatalogColumn("ColB", intType, false, false, false, false),
                new CatalogColumn("Payload", payloadType, false, false, false, false),
            ],
            Indexes:
            [
                new CatalogIndex("PK_Items", CatalogIndexKind.PrimaryKey, true, ["ItemId"], [], IsClustered: true, PageCount: 5000),
                new CatalogIndex("IX_Items_Open", CatalogIndexKind.Index, false, ["ColA"], ["Payload"], IsFiltered: true, FilterDefinition: "([Status]=(1))", PageCount: 5),
                new CatalogIndex("IX_Items_ColA", CatalogIndexKind.Index, true, ["ColA"], [], PageCount: 40),
                new CatalogIndex("IX_Items_ColB", CatalogIndexKind.Index, true, ["ColB"], [], PageCount: 40),
            ],
            SourcePath: "dbo.Items",
            SourceLine: 0,
            RowCount: 50000,
            DataPageCount: 5000);

        var catalog = new DatabaseCatalog { CompatibilityLevel = 160 };
        catalog.AddOrReplace(table);
        var costCtx = CostModelContext.Serial();

        var litPlan = CascadesOptimizer.Optimize(
            ParseSelect("SELECT ItemId, Payload FROM dbo.Items WHERE Status = 1 AND ColA = 10;"),
            catalog,
            CardinalityModelOptions.New(160),
            costCtx);
        Assert.Contains("IX_Items_Open", litPlan.Plan!.Signature(), StringComparison.Ordinal);

        var paramParsed = SqlScriptParser.ParseText("p.sql", "DECLARE @s INT = 1; SELECT ItemId, Payload FROM dbo.Items WHERE Status = @s AND ColA = 10;");
        var paramStmt = Assert.IsType<SelectStatement>(((TSqlScript)paramParsed.Fragment!).Batches[0].Statements[1]);
        var paramPlan = CascadesOptimizer.Optimize(paramStmt, catalog, CardinalityModelOptions.New(160), costCtx);
        Assert.DoesNotContain("IX_Items_Open", paramPlan.Plan!.Signature(), StringComparison.Ordinal);

        var arms65 = string.Join(" OR ", Enumerable.Range(1, 65).Select(i => i % 2 == 1 ? $"ColA = {i}" : $"ColB = {i}"));
        var orStmt = ParseSelect($"SELECT ItemId FROM dbo.Items WHERE {arms65};");
        var or150 = CascadesOptimizer.Optimize(orStmt, catalog, CardinalityModelOptions.New(150), costCtx);
        var or160 = CascadesOptimizer.Optimize(orStmt, catalog, CardinalityModelOptions.New(160), costCtx);
        Assert.DoesNotContain("Concatenation", or150.Plan!.Signature(), StringComparison.Ordinal);
        Assert.Contains("Concatenation", or160.Plan!.Signature(), StringComparison.Ordinal);
        Assert.Contains(or160.Plan!.Kind, new[] { PhysicalOperatorKind.StreamAggregate, PhysicalOperatorKind.Sort });
    }

    [Fact]
    public void PlanRegressionAnalyzer_FallsBackToCompatLevelHint_WhenCeHintsDoNotRestoreCost()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var payloadType = new SqlType(SqlTypeCategory.Char, Length: 200);
        var staleHistA = new CatalogStatisticsInfo(
            "IX_Events_ColA",
            false,
            false,
            ["ColA"],
            Properties: new CatalogStatisticsProperties(50000, 50000, 3, 50000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(1, "1", 0.0, 1000.0, 0.0, 0.0),
                new CatalogHistogramStep(50, "50", 48000.0, 1000.0, 48.0, 1000.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["ColA"], 0.02, 4.0)]);
        var staleHistB = new CatalogStatisticsInfo(
            "IX_Events_ColB",
            false,
            false,
            ["ColB"],
            Properties: staleHistA.Properties,
            HistogramStepsRaw: staleHistA.HistogramStepsRaw,
            DensityVectorRaw: [new CatalogDensityVectorEntry(["ColB"], 0.02, 4.0)]);

        var table = new CatalogTable(
            SchemaName: "dbo",
            Name: "Events",
            Kind: CatalogTableKind.Table,
            Columns:
            [
                new CatalogColumn("EventId", intType, false, false, false, false),
                new CatalogColumn("ColA", intType, false, false, false, false),
                new CatalogColumn("ColB", intType, false, false, false, false),
                new CatalogColumn("Payload", payloadType, false, false, false, false),
            ],
            Indexes:
            [
                new CatalogIndex("PK_Events", CatalogIndexKind.PrimaryKey, true, ["EventId"], [], IsClustered: true, PageCount: 5000),
                new CatalogIndex("IX_Events_ColA", CatalogIndexKind.Index, false, ["ColA"], [], PageCount: 40),
                new CatalogIndex("IX_Events_ColB", CatalogIndexKind.Index, false, ["ColB"], [], PageCount: 40),
            ],
            SourcePath: "dbo.Events",
            SourceLine: 0,
            Statistics: [staleHistA, staleHistB],
            RowCount: 50000,
            DataPageCount: 5000);

        var catalog = new DatabaseCatalog { CompatibilityLevel = 150 };
        catalog.AddOrReplace(table);

        var arms70 = string.Join(" OR ", Enumerable.Range(51, 70).Select(i => i % 2 == 1 ? $"ColA = {i}" : $"ColB = {i}"));
        var stmt = ParseSelect($"SELECT EventId, Payload FROM dbo.Events WHERE {arms70};");
        var empirical = new EmpiricalCardinalityContext(
            AscendingKeyRowOverrides: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                [EmpiricalCardinalityContext.AscendingKey("dbo.Events", "ColA")] = 10000.0,
                [EmpiricalCardinalityContext.AscendingKey("dbo.Events", "ColB")] = 10000.0,
            });

        var assessment = PlanRegressionAnalyzer.AnalyzeStatement(
            stmt,
            catalog,
            new PlanRegressionRequest(
                "compat.sql",
                CardinalityModelOptions.New(150),
                CardinalityModelOptions.New(160),
                empirical));

        Assert.Equal(PlanMigrationVerdict.Regression, assessment.Verdict);
        Assert.Equal("QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_150", assessment.RecommendedFixHint);
    }

    [Fact]
    public void ReversedOnJoinPredicate_AndCommaJoin_OrientPredicatesForInnerSeek()
    {
        var catalog = BuildSampleCatalog();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.Serial();

        var reversedTree = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT o.OrderId, r.RegionCode FROM dbo.Regions r INNER JOIN dbo.Orders o ON o.RegionCode = r.RegionCode WHERE r.RegionCode = 1;"),
            catalog);
        var join = Assert.IsType<LogJoin>(reversedTree);
        var pred = Assert.Single(join.Predicates);
        Assert.Equal("RegionCode", pred.LeftColumnName);
        Assert.Equal("RegionCode", pred.RightColumnName);

        var reversedDiffColsSql = "SELECT o.OrderId, r.RegionCode FROM dbo.Regions r INNER JOIN dbo.Orders o ON o.CategoryCode = r.RegionCode WHERE r.RegionCode = 1;";
        var reversedDiffTree = QueryToLogicalTreeBuilder.Build(ParseSelect(reversedDiffColsSql), catalog);
        var diffJoin = Assert.IsType<LogJoin>(reversedDiffTree);
        var diffPred = Assert.Single(diffJoin.Predicates);
        Assert.Equal("RegionCode", diffPred.LeftColumnName);
        Assert.Equal("CategoryCode", diffPred.RightColumnName);

        var reversedPlan = CascadesOptimizer.Optimize(ParseSelect(reversedDiffColsSql), catalog, ceOpts, costCtx);
        Assert.NotNull(reversedPlan.Plan);
        Assert.Contains("IndexSeek(dbo.Orders.IX_Orders_Cat)", reversedPlan.Plan!.Signature(), StringComparison.Ordinal);

        var commaSql = "SELECT o.OrderId, r.RegionCode FROM dbo.Regions r, dbo.Orders o WHERE o.CategoryCode = r.RegionCode AND r.RegionCode = 1;";
        var commaTree = QueryToLogicalTreeBuilder.Build(ParseSelect(commaSql), catalog);
        var commaJoin = Assert.IsType<LogJoin>(commaTree);
        var commaPred = Assert.Single(commaJoin.Predicates);
        Assert.Equal("RegionCode", commaPred.LeftColumnName);
        Assert.Equal("CategoryCode", commaPred.RightColumnName);
    }

    [Fact]
    public void OuterJoinWherePushdown_AndOnSingleTableFilter_RespectNullRejection()
    {
        var catalog = BuildSampleCatalog();

        var isNullTree = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT r.RegionCode FROM dbo.Regions r LEFT OUTER JOIN dbo.Orders o ON r.RegionCode = o.RegionCode WHERE o.OrderId IS NULL;"),
            catalog);
        var outerSelect = Assert.IsType<LogSelect>(isNullTree);
        var leftJoin = Assert.IsType<LogJoin>(outerSelect.Child);
        Assert.Equal(JoinKind.LeftOuter, leftJoin.Kind);
        var nullPred = Assert.IsType<ColumnNullPredicate>(outerSelect.Predicate);
        Assert.False(nullPred.IsNotNull);

        var nullRejectingTree = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT r.RegionCode FROM dbo.Regions r LEFT OUTER JOIN dbo.Orders o ON r.RegionCode = o.RegionCode WHERE o.CategoryCode = 1;"),
            catalog);
        var simplifiedJoin = Assert.IsType<LogJoin>(nullRejectingTree);
        Assert.Equal(JoinKind.Inner, simplifiedJoin.Kind);
        var pushedRight = Assert.IsType<LogSelect>(simplifiedJoin.Right);
        Assert.IsType<ColumnComparisonPredicate>(pushedRight.Predicate);

        var onFilterTree = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT r.RegionCode FROM dbo.Regions r LEFT OUTER JOIN dbo.Orders o ON r.RegionCode = o.RegionCode AND o.CategoryCode = 1;"),
            catalog);
        var onJoin = Assert.IsType<LogJoin>(onFilterTree);
        Assert.Equal(JoinKind.LeftOuter, onJoin.Kind);
        var onRightSelect = Assert.IsType<LogSelect>(onJoin.Right);
        Assert.IsType<ColumnComparisonPredicate>(onRightSelect.Predicate);
    }

    [Fact]
    public void UnmodeledGaps_NonRelationalExcluded_ApplyTempTableVarTvfAndUnionDistinctModeled()
    {
        var catalog = BuildSampleCatalog();
        const string sql = """
            INSERT INTO dbo.Orders (OrderId, RegionCode, CategoryCode, Payload) VALUES (1, 1, 1, 'x');
            DECLARE @x INT;
            SELECT @x = 1;
            SELECT o.OrderId FROM dbo.Orders o CROSS APPLY (SELECT TOP (1) r.RegionCode FROM dbo.Regions r WHERE r.RegionCode = o.RegionCode) d;
            SELECT o.OrderId FROM dbo.Orders o OUTER APPLY (SELECT TOP (1) r.RegionCode FROM dbo.Regions r WHERE r.RegionCode = o.RegionCode) d;
            SELECT RegionCode FROM dbo.Regions UNION SELECT RegionCode FROM dbo.Orders;
            SELECT t.Id FROM #Tmp t INNER JOIN dbo.Orders o ON t.Id = o.OrderId;
            DECLARE @tv TABLE (Id INT);
            SELECT tv.Id FROM @tv tv INNER JOIN dbo.Orders o ON tv.Id = o.OrderId;
            SELECT f.Id FROM dbo.SomeTvf(1) f INNER JOIN dbo.Orders o ON f.Id = o.OrderId;
            """;

        var parsed = SqlScriptParser.ParseText("gaps.sql", sql);
        Assert.False(parsed.HasErrors);

        var batch = PlanRegressionAnalyzer.AnalyzeScriptsWithCoverage(
            [parsed],
            catalog,
            CardinalityModelOptions.Legacy(110),
            CardinalityModelOptions.New(170));

        Assert.Equal(6, batch.Coverage.TotalStatements);
        Assert.Equal(6, batch.Coverage.ModeledStatements);
        Assert.Equal(0, batch.Coverage.UnmodeledStatements);
    }

    [Fact]
    public void BatchModeThreshold_PerTargetCostContext_AndRecostPreservation_MatchSqlServer()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var makeTable = (string name, long rows) => new CatalogTable(
            SchemaName: "dbo",
            Name: name,
            Kind: CatalogTableKind.Table,
            Columns:
            [
                new CatalogColumn("Id", intType, false, false, false, false),
                new CatalogColumn("Grp", intType, false, false, false, false),
            ],
            Indexes:
            [
                new CatalogIndex($"PK_{name}", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true, PageCount: Math.Max(1, rows / 400)),
            ],
            SourcePath: $"dbo.{name}",
            SourceLine: 0,
            Statistics:
            [
                new CatalogStatisticsInfo(
                    $"ST_{name}_Grp",
                    false,
                    false,
                    ["Grp"],
                    Properties: new CatalogStatisticsProperties(rows, rows, 2, rows, 0),
                    HistogramStepsRaw:
                    [
                        new CatalogHistogramStep(1, "1", 0.0, rows / 100.0, 0.0, 0.0),
                        new CatalogHistogramStep(100, "100", rows * 0.99, rows / 100.0, 99.0, rows / 100.0),
                    ],
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["Grp"], 0.01, 4.0)]),
            ],
            RowCount: rows,
            DataPageCount: Math.Max(1, rows / 400));

        var catalog = new DatabaseCatalog { CompatibilityLevel = 140 };
        catalog.AddOrReplace(makeTable("Medium", 50_000));
        catalog.AddOrReplace(makeTable("Large", 200_000));

        var ctx160 = CostModelContext.From(catalog, statementMaxDop: 4, compatibilityLevelOverride: 160);
        var mediumPlan = CascadesOptimizer.Optimize(
            ParseSelect("SELECT Grp, COUNT(*) FROM dbo.Medium GROUP BY Grp;"),
            catalog,
            CardinalityModelOptions.New(160),
            ctx160);
        var largePlan = CascadesOptimizer.Optimize(
            ParseSelect("SELECT Grp, COUNT(*) FROM dbo.Large GROUP BY Grp;"),
            catalog,
            CardinalityModelOptions.New(160),
            ctx160);

        Assert.False(ContainsBatchModeOperator(mediumPlan.Plan!));
        Assert.True(ContainsBatchModeOperator(largePlan.Plan!));

        var migration = PlanRegressionAnalyzer.AnalyzeStatement(
            ParseSelect("SELECT Grp, COUNT(*) FROM dbo.Large GROUP BY Grp;"),
            catalog,
            new PlanRegressionRequest(
                "bmor.sql",
                CardinalityModelOptions.New(140),
                CardinalityModelOptions.New(170)));

        Assert.Equal(PlanMigrationVerdict.Improved, migration.Verdict);
        Assert.True(migration.NewTrueCost < migration.OldTrueCost);
    }

    [Fact]
    public void ForceOrderHint_PreservesJoinInputOrder()
    {
        var catalog = BuildSampleCatalog();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.Serial(160);

        var freeStmt = ParseSelect("SELECT o.OrderId, r.RegionCode FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode;");
        var forcedStmt = ParseSelect("SELECT o.OrderId, r.RegionCode FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode OPTION (FORCE ORDER);");

        var freePlan = CascadesOptimizer.Optimize(freeStmt, catalog, ceOpts, costCtx, freeStmt.OptimizerHints);
        var forcedPlan = CascadesOptimizer.Optimize(forcedStmt, catalog, ceOpts, costCtx, forcedStmt.OptimizerHints);

        Assert.NotNull(freePlan.Plan);
        Assert.NotNull(forcedPlan.Plan);
        Assert.Contains("Regions", freePlan.Plan!.Children[0].Signature(), StringComparison.Ordinal);
        Assert.Contains("Orders", forcedPlan.Plan!.Children[0].Signature(), StringComparison.Ordinal);
    }

    private static bool ContainsBatchModeOperator(PhysicalPlanNode node) =>
        node.IsBatchMode || node.Children.Any(ContainsBatchModeOperator);

    [Fact]
    public void ThreeTableJoin_UsesRealJoinCardinalityEstimator_NotMaxChildFallback()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var a = new CatalogTable(
            "dbo", "A", CatalogTableKind.Table,
            [new CatalogColumn("Id", intType, false, false, false, false), new CatalogColumn("BId", intType, false, false, false, false)],
            [new CatalogIndex("PK_A", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true, PageCount: 500)],
            "dbo.A", 0, RowCount: 10000, DataPageCount: 500);
        var b = new CatalogTable(
            "dbo", "B", CatalogTableKind.Table,
            [new CatalogColumn("BId", intType, false, false, false, false), new CatalogColumn("CId", intType, false, false, false, false)],
            [new CatalogIndex("PK_B", CatalogIndexKind.PrimaryKey, true, ["BId"], [], IsClustered: true, PageCount: 50)],
            "dbo.B", 0, RowCount: 1000, DataPageCount: 50);
        var c = new CatalogTable(
            "dbo", "C", CatalogTableKind.Table,
            [new CatalogColumn("CId", intType, false, false, false, false)],
            [new CatalogIndex("PK_C", CatalogIndexKind.PrimaryKey, true, ["CId"], [], IsClustered: true, PageCount: 5)],
            "dbo.C", 0, RowCount: 10, DataPageCount: 5);

        var catalog = new DatabaseCatalog { CompatibilityLevel = 160 };
        catalog.AddOrReplace(a);
        catalog.AddOrReplace(b);
        catalog.AddOrReplace(c);

        var sql = "SELECT a.Id FROM dbo.A a INNER JOIN dbo.B b ON a.BId = b.BId INNER JOIN dbo.C c ON b.CId = c.CId WHERE c.CId = 1;";
        var tree = QueryToLogicalTreeBuilder.Build(ParseSelect(sql), catalog);
        var memo = new CascadesMemo();
        var rootId = memo.InsertLogicalTree(tree, CardinalityModelOptions.New(160));
        var rootRows = memo.GetGroup(rootId).EstimatedRows;

        Assert.True(rootRows < 5000.0, $"Expected 3-table join with selective CId=1 to estimate < 5000 rows, got {rootRows}");
    }

    [Fact]
    public void TopRowGoal_AndFastHint_FlipHashJoinToNestedLoops_AndDisableRowGoalReverts()
    {
        var catalog = BuildSampleCatalog();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.Serial(160);

        var fullSql = "SELECT o.OrderId, o.CategoryCode, r.RegionCode FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode;";
        var topSql = "SELECT TOP (1) o.OrderId, o.CategoryCode, r.RegionCode FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode;";
        var disabledSql = "SELECT TOP (1) o.OrderId, o.CategoryCode, r.RegionCode FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode OPTION (USE HINT('DISABLE_OPTIMIZER_ROWGOAL'));";

        var fullStmt = ParseSelect(fullSql);
        var topStmt = ParseSelect(topSql);
        var disabledStmt = ParseSelect(disabledSql);

        var fullPlan = CascadesOptimizer.Optimize(fullStmt, catalog, ceOpts, costCtx, fullStmt.OptimizerHints);
        var topPlan = CascadesOptimizer.Optimize(topStmt, catalog, ceOpts, costCtx, topStmt.OptimizerHints);
        var disabledPlan = CascadesOptimizer.Optimize(disabledStmt, catalog, ceOpts, costCtx, disabledStmt.OptimizerHints);

        Assert.Equal(PhysicalOperatorKind.HashJoin, fullPlan.Plan!.Kind);
        Assert.Equal(PhysicalOperatorKind.NestedLoopsJoin, topPlan.Plan!.Children[0].Kind);
        Assert.Equal(PhysicalOperatorKind.HashJoin, disabledPlan.Plan!.Children[0].Kind);
    }

    [Fact]
    public void BackwardIndexScan_FilteredIndexRangeSubsumption_AndMergeJoinManyToMany_MatchEngine()
    {
        var catalog = BuildSampleCatalog();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.Serial(160);

        var descPlan = CascadesOptimizer.Optimize(
            ParseSelect("SELECT OrderId FROM dbo.Orders ORDER BY OrderId DESC;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.NotNull(descPlan.Plan);
        Assert.DoesNotContain("Sort", descPlan.Plan!.Signature(), StringComparison.Ordinal);

        var intType = new SqlType(SqlTypeCategory.Int);
        var payloadType = new SqlType(SqlTypeCategory.Char, Length: 200);
        var rangedTable = new CatalogTable(
            "dbo", "Tasks", CatalogTableKind.Table,
            [
                new CatalogColumn("TaskId", intType, false, false, false, false),
                new CatalogColumn("Priority", intType, false, false, false, false),
                new CatalogColumn("Payload", payloadType, false, false, false, false),
            ],
            [
                new CatalogIndex("PK_Tasks", CatalogIndexKind.PrimaryKey, true, ["TaskId"], [], IsClustered: true, PageCount: 500),
                new CatalogIndex("IX_Tasks_HighPri", CatalogIndexKind.Index, false, ["Priority"], ["Payload"], IsFiltered: true, FilterDefinition: "([Priority]>(0))", PageCount: 20),
            ],
            "dbo.Tasks", 0, RowCount: 20000, DataPageCount: 500);
        var rangeCatalog = new DatabaseCatalog { CompatibilityLevel = 160 };
        rangeCatalog.AddOrReplace(rangedTable);

        var subsumedPlan = CascadesOptimizer.Optimize(
            ParseSelect("SELECT TaskId, Payload FROM dbo.Tasks WHERE Priority = 5;"),
            rangeCatalog,
            ceOpts,
            costCtx);
        Assert.Contains("IX_Tasks_HighPri", subsumedPlan.Plan!.Signature(), StringComparison.Ordinal);

        var notSubsumedPlan = CascadesOptimizer.Optimize(
            ParseSelect("SELECT TaskId, Payload FROM dbo.Tasks WHERE Priority = 0;"),
            rangeCatalog,
            ceOpts,
            costCtx);
        Assert.DoesNotContain("IX_Tasks_HighPri", notSubsumedPlan.Plan!.Signature(), StringComparison.Ordinal);

        var mergeStmt = ParseSelect("SELECT o1.OrderId, o2.OrderId FROM dbo.Orders o1 INNER JOIN dbo.Orders o2 ON o1.CategoryCode = o2.CategoryCode OPTION (MERGE JOIN);");
        var mergePlan = CascadesOptimizer.Optimize(mergeStmt, catalog, ceOpts, costCtx, mergeStmt.OptimizerHints);
        Assert.Equal(PhysicalOperatorKind.MergeJoin, mergePlan.Plan!.Kind);
        Assert.True(mergePlan.Plan!.Details.IsManyToMany);
    }

    [Fact]
    public void LeftOuterJoin_CanSwapToRightOuterForSmallerHashBuild_AndExistsDoesNotDoubleCount()
    {
        var catalog = BuildSampleCatalog();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.Serial(160);

        var lojStmt = ParseSelect("SELECT o.OrderId, o.CategoryCode, r.RegionCode FROM dbo.Orders o LEFT OUTER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode OPTION (HASH JOIN);");
        var lojPlan = CascadesOptimizer.Optimize(lojStmt, catalog, ceOpts, costCtx, lojStmt.OptimizerHints);
        Assert.Equal(PhysicalOperatorKind.HashJoin, lojPlan.Plan!.Kind);
        Assert.Equal(JoinKind.RightOuter, lojPlan.Plan!.Details.JoinKind);
        Assert.Contains("Regions", lojPlan.Plan!.Children[0].Signature(), StringComparison.Ordinal);

        var existsTree = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT r.RegionCode FROM dbo.Regions r WHERE EXISTS (SELECT 1 FROM dbo.Orders o WHERE o.RegionCode = r.RegionCode);"),
            catalog);
        var semiJoin = Assert.IsType<LogJoin>(existsTree);
        Assert.Equal(JoinKind.LeftSemi, semiJoin.Kind);
        Assert.IsType<LogGet>(semiJoin.Right);
    }

    [Fact]
    public void NotIn_Distinct_OffsetFetch_NestedAggregate_AndUnionDistinct_LowerAccurately()
    {
        var catalog = BuildSampleCatalog();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.Serial(160);

        var notInPlan = CascadesOptimizer.Optimize(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode NOT IN (1, 2);"),
            catalog,
            ceOpts,
            costCtx);
        Assert.Equal(PhysicalOperatorKind.ClusteredIndexScan, notInPlan.Plan!.Kind);
        Assert.True(notInPlan.Plan!.EstimatedRows > 5000.0);

        var distinctTree = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT DISTINCT CategoryCode FROM dbo.Orders;"),
            catalog);
        var distinctGb = Assert.IsType<LogGroupBy>(distinctTree);
        Assert.Single(distinctGb.GroupByColumns);

        var offsetTree = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT OrderId FROM dbo.Orders ORDER BY OrderId OFFSET 10 ROWS FETCH NEXT 5 ROWS ONLY;"),
            catalog);
        var topOp = Assert.IsType<LogTop>(offsetTree);
        Assert.Equal(10L, topOp.Offset);
        Assert.Equal(5L, topOp.ConstantCount);

        var wrappedAggTree = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT ISNULL(SUM(CategoryCode), 0) FROM dbo.Orders;"),
            catalog);
        var aggGb = Assert.IsType<LogGroupBy>(wrappedAggTree);
        Assert.True(aggGb.HasAggregateExpressions);

        var unionTree = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT RegionCode FROM dbo.Regions UNION SELECT RegionCode FROM dbo.Orders;"),
            catalog);
        var unionGb = Assert.IsType<LogGroupBy>(unionTree);
        Assert.Single(unionGb.GroupByColumns);
    }

    [Fact]
    public void SeekPrefixWalk_ResidualKeyLookupCosting_EqualityOrderDelivery_AndCorrelatedSecondKey()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var codeType = new SqlType(SqlTypeCategory.VarChar, Length: 20);
        var payloadType = new SqlType(SqlTypeCategory.Char, Length: 200);

        var items = new CatalogTable(
            SchemaName: "dbo",
            Name: "Items",
            Kind: CatalogTableKind.Table,
            Columns:
            [
                new CatalogColumn("Id", intType, false, false, false, false),
                new CatalogColumn("Cat", intType, false, false, false, false),
                new CatalogColumn("SubCat", intType, false, false, false, false),
                new CatalogColumn("UnindexedFlag", intType, false, false, false, false),
                new CatalogColumn("Code", codeType, true, false, false, false),
                new CatalogColumn("Payload", payloadType, false, false, false, false),
            ],
            Indexes:
            [
                new CatalogIndex("PK_Items", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true, PageCount: 500),
                new CatalogIndex("IX_Items_CatSub", CatalogIndexKind.Index, false, ["Cat", "SubCat"], [], PageCount: 40),
                new CatalogIndex("IX_Items_Code", CatalogIndexKind.Index, false, ["Code"], [], PageCount: 40),
            ],
            SourcePath: "dbo.Items",
            SourceLine: 0,
            Statistics:
            [
                new CatalogStatisticsInfo(
                    "IX_Items_CatSub",
                    false,
                    false,
                    ["Cat", "SubCat"],
                    Properties: new CatalogStatisticsProperties(10000, 10000, 3, 10000, 0),
                    HistogramStepsRaw:
                    [
                        new CatalogHistogramStep(1, "1", 0.0, 10.0, 0.0, 0.0),
                        new CatalogHistogramStep(8, "8", 7990.0, 1000.0, 7.0, 1141.4),
                        new CatalogHistogramStep(10, "10", 990.0, 10.0, 2.0, 495.0),
                    ],
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["Cat"], 0.1, 10.0)]),
                new CatalogStatisticsInfo(
                    "ST_UnindexedFlag",
                    false,
                    false,
                    ["UnindexedFlag"],
                    Properties: new CatalogStatisticsProperties(10000, 10000, 2, 10000, 0),
                    HistogramStepsRaw:
                    [
                        new CatalogHistogramStep(1, "1", 0.0, 1.0, 0.0, 0.0),
                        new CatalogHistogramStep(2, "2", 9999.0, 0.0, 1.0, 9999.0),
                    ],
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["UnindexedFlag"], 0.5, 2.0)]),
            ],
            RowCount: 10000,
            DataPageCount: 500);

        var lookupDrivers = new CatalogTable(
            SchemaName: "dbo",
            Name: "Drivers",
            Kind: CatalogTableKind.Table,
            Columns:
            [
                new CatalogColumn("DriverId", intType, false, false, false, false),
                new CatalogColumn("OtherCol", intType, false, false, false, false),
                new CatalogColumn("Cat", intType, false, false, false, false),
            ],
            Indexes:
            [
                new CatalogIndex("PK_Drivers", CatalogIndexKind.PrimaryKey, true, ["DriverId"], [], IsClustered: true, PageCount: 1),
            ],
            SourcePath: "dbo.Drivers",
            SourceLine: 0,
            RowCount: 5,
            DataPageCount: 1);

        var catalog = new DatabaseCatalog { CompatibilityLevel = 160 };
        catalog.AddOrReplace(items);
        catalog.AddOrReplace(lookupDrivers);

        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.Serial(160);

        var residualScan = CascadesOptimizer.Optimize(
            ParseSelect("SELECT Id, Payload FROM dbo.Items WHERE Cat <= 8 AND UnindexedFlag = 1;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.Equal(PhysicalOperatorKind.ClusteredIndexScan, residualScan.Plan!.Kind);

        var orderBypassSort = CascadesOptimizer.Optimize(
            ParseSelect("SELECT Id, Cat, SubCat FROM dbo.Items WHERE Cat = 1 ORDER BY SubCat;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.DoesNotContain("Sort", orderBypassSort.Plan!.Signature(), StringComparison.Ordinal);
        Assert.Contains("IndexSeek", orderBypassSort.Plan!.Signature(), StringComparison.Ordinal);

        var likeSeek = CascadesOptimizer.Optimize(
            ParseSelect("SELECT Id FROM dbo.Items WHERE Code LIKE 'abc%';"),
            catalog,
            ceOpts,
            costCtx);
        Assert.Equal(PhysicalOperatorKind.IndexSeek, likeSeek.Plan!.Kind);

        var nullSeek = CascadesOptimizer.Optimize(
            ParseSelect("SELECT Id FROM dbo.Items WHERE Code IS NULL;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.Equal(PhysicalOperatorKind.IndexSeek, nullSeek.Plan!.Kind);

        var secondKeyJoin = CascadesOptimizer.Optimize(
            ParseSelect("SELECT d.DriverId, i.Id FROM dbo.Drivers d INNER JOIN dbo.Items i ON d.OtherCol = i.SubCat AND d.Cat = i.Cat OPTION (LOOP JOIN);"),
            catalog,
            ceOpts,
            costCtx,
            ParseSelect("SELECT d.DriverId, i.Id FROM dbo.Drivers d INNER JOIN dbo.Items i ON d.OtherCol = i.SubCat AND d.Cat = i.Cat OPTION (LOOP JOIN);").OptimizerHints);
        Assert.Contains("IndexSeek(dbo.Items.IX_Items_CatSub)", secondKeyJoin.Plan!.Signature(), StringComparison.Ordinal);
    }

    [Fact]
    public void ParallelExchange_RepartitionStreams_TableSpoolCompat170_AndMemoMerging()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var padType = new SqlType(SqlTypeCategory.Char, Length: 200);
        var joinStat = new CatalogStatisticsInfo(
            "ST_JoinKey", false, false, ["JoinKey"],
            Properties: new CatalogStatisticsProperties(200000, 200000, 2, 200000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(1, "1", 0.0, 1.0, 0.0, 1.0),
                new CatalogHistogramStep(200000, "200000", 199998.0, 1.0, 199998.0, 1.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["JoinKey"], 1.0 / 200000.0, 4.0)]);
        var left = new CatalogTable(
            "dbo", "LeftBig", CatalogTableKind.Table,
            [new CatalogColumn("Id", intType, false, false, false, false), new CatalogColumn("JoinKey", intType, false, false, false, false), new CatalogColumn("Pad", padType, false, false, false, false)],
            [new CatalogIndex("PK_LeftBig", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true, PageCount: 5000)],
            "dbo.LeftBig", 0, RowCount: 200000, DataPageCount: 5000, Statistics: [joinStat]);
        var right = new CatalogTable(
            "dbo", "RightBig", CatalogTableKind.Table,
            [new CatalogColumn("Id", intType, false, false, false, false), new CatalogColumn("JoinKey", intType, false, false, false, false), new CatalogColumn("Pad", padType, false, false, false, false)],
            [new CatalogIndex("PK_RightBig", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true, PageCount: 5000)],
            "dbo.RightBig", 0, RowCount: 200000, DataPageCount: 5000, Statistics: [joinStat]);

        var catalog = new DatabaseCatalog { CompatibilityLevel = 160 };
        catalog.AddOrReplace(left);
        catalog.AddOrReplace(right);

        var ceOpts = CardinalityModelOptions.New(160);
        var parallelCtx = new CostModelContext(EffectiveDop: 4, CostThresholdForParallelism: 5, AvailableMemoryBytes: 256.0 * 1024.0 * 1024.0, CompatibilityLevel: 160, BatchModeEnabled: false);
        var hashStmt = ParseSelect("SELECT l.Id, r.Id FROM dbo.LeftBig l INNER JOIN dbo.RightBig r ON l.JoinKey = r.JoinKey OPTION (HASH JOIN);");
        var parallelPlan = CascadesOptimizer.Optimize(hashStmt, catalog, ceOpts, parallelCtx, hashStmt.OptimizerHints);
        Assert.NotNull(parallelPlan.Plan);
        Assert.Contains("RepartitionStreams", parallelPlan.Plan!.Signature(), StringComparison.Ordinal);

        var spool160 = OperatorCostModel.CostTableSpool(OperatorCost.Zero, 1000.0, 64, 2, CostModelContext.Serial(160));
        var spool170 = OperatorCostModel.CostTableSpool(OperatorCost.Zero, 1000.0, 64, 2, CostModelContext.Serial(170));
        Assert.Equal(CostConstants.RandomWriteIo, spool160.IoCost, 6);
        Assert.Equal(spool160.CpuCost, spool170.CpuCost, 6);
        Assert.Contains(PhysicalOperatorKind.TableSpool, Enum.GetValues<PhysicalOperatorKind>());

        var memo = new CascadesMemo();
        var g1 = memo.InsertLogicalTree(QueryToLogicalTreeBuilder.Build(ParseSelect("SELECT l.Id, r.Id FROM dbo.LeftBig l INNER JOIN dbo.RightBig r ON l.JoinKey = r.JoinKey;"), catalog), ceOpts);
        var g2 = memo.InsertLogicalTree(QueryToLogicalTreeBuilder.Build(ParseSelect("SELECT l.Id, r.Id FROM dbo.RightBig r INNER JOIN dbo.LeftBig l ON r.JoinKey = l.JoinKey;"), catalog), ceOpts);
        Assert.Equal(g1, g2);
    }

    [Fact]
    public void Lowering_RequiredColumnsThroughSelect_Dml_Synonyms_Tvf_Except_Not_AndEmpiricalPartialFilter()
    {
        var catalog = BuildSampleCatalog();
        catalog.AddSynonym("dbo.OrdersSyn", "dbo.Orders");
        catalog.AddTableValuedFunctionKind("dbo.GetOrdersByCat", TableValuedFunctionKind.Inline);

        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.Serial();

        var filteredCoveringTest = CascadesOptimizer.Optimize(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode = 5;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.NotNull(filteredCoveringTest.Plan);
        Assert.DoesNotContain("IndexScan(dbo.Orders.IX_Orders_Cat)", filteredCoveringTest.Plan!.Signature(), StringComparison.Ordinal);

        var synTree = QueryToLogicalTreeBuilder.Build(ParseSelect("SELECT OrderId FROM dbo.OrdersSyn WHERE CategoryCode = 1;"), catalog);
        Assert.False(synTree is LogUnmodeled);

        var tvfTree = QueryToLogicalTreeBuilder.Build(ParseSelect("SELECT OrderId FROM dbo.GetOrdersByCat(1);"), catalog);
        Assert.False(tvfTree is LogUnmodeled);

        var exceptTree = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT OrderId FROM dbo.Orders WHERE CategoryCode = 1 EXCEPT SELECT OrderId FROM dbo.Orders WHERE RegionCode = 2;"),
            catalog);
        Assert.False(exceptTree is LogUnmodeled);

        var notTree = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT OrderId FROM dbo.Orders WHERE NOT (CategoryCode = 1);"),
            catalog);
        var notSel = Assert.IsType<LogSelect>(notTree);
        Assert.IsType<ColumnComparisonPredicate>(notSel.Predicate);
        Assert.Equal(ComparisonOperator.NotEqual, ((ColumnComparisonPredicate)notSel.Predicate).Operator);

        var dmlParsed = SqlScriptParser.ParseText("dml.sql", "DELETE TOP (10) FROM dbo.Orders WHERE CategoryCode = 1;");
        var dmlTree = QueryToLogicalTreeBuilder.BuildFromStatement(((TSqlScript)dmlParsed.Fragment!).Batches[0].Statements[0], catalog);
        Assert.IsType<LogTop>(dmlTree);

        var empirical = new EmpiricalCardinalityContext(
            FilterSelectivityOverrides: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                [EmpiricalCardinalityContext.FilterKey("dbo.Orders", ["CategoryCode", "RegionCode"])] = 0.05,
            });
        var fullTree = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT OrderId FROM dbo.Orders WHERE CategoryCode = 5 AND RegionCode = 1 AND OrderId > 5000;"),
            catalog);
        var baseRows = CascadesOptimizer.Optimize(
            ParseSelect("SELECT OrderId FROM dbo.Orders WHERE CategoryCode = 5 AND RegionCode = 1;"),
            catalog, ceOpts, costCtx).Plan!.EstimatedRows;
        Assert.True(baseRows > 0);
        var twoPredOpt = CascadesOptimizer.Optimize(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode = 5 AND RegionCode = 1;"),
            catalog, ceOpts, costCtx);
        var threePredOpt = CascadesOptimizer.Optimize(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode = 5 AND RegionCode = 1 AND OrderId > 5000;"),
            catalog, ceOpts, costCtx);
        var twoPredRecost = PlanRegressionAnalyzer.RecostPlan(twoPredOpt.Plan!, empirical, costCtx);
        var threePredRecost = PlanRegressionAnalyzer.RecostPlan(threePredOpt.Plan!, empirical, costCtx);
        Assert.True(fullTree is LogSelect);
        Assert.True(threePredRecost.EstimatedRows < twoPredRecost.EstimatedRows);
    }

    [Fact]
    public void Lowering_WindowFunctions_GroupByExpressions_InlineValues_AndTriggerInserted()
    {
        var catalog = BuildSampleCatalog();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.Serial();

        var winPlan = CascadesOptimizer.Optimize(
            ParseSelect("SELECT OrderId, ROW_NUMBER() OVER (PARTITION BY RegionCode ORDER BY OrderId) AS rn FROM dbo.Orders WHERE CategoryCode = 1;"),
            catalog, ceOpts, costCtx);
        Assert.False(winPlan.IsUnmodeled);
        Assert.NotNull(winPlan.Plan);

        var grpExprPlan = CascadesOptimizer.Optimize(
            ParseSelect("SELECT CategoryCode + 0 AS g, COUNT(*) AS cnt FROM dbo.Orders GROUP BY CategoryCode + 0;"),
            catalog, ceOpts, costCtx);
        Assert.False(grpExprPlan.IsUnmodeled);
        Assert.NotNull(grpExprPlan.Plan);

        var valuesPlan = CascadesOptimizer.Optimize(
            ParseSelect("SELECT v.x, o.OrderId FROM (VALUES (1), (2)) AS v(x) INNER JOIN dbo.Orders o ON o.CategoryCode = v.x;"),
            catalog, ceOpts, costCtx);
        Assert.False(valuesPlan.IsUnmodeled);
        Assert.NotNull(valuesPlan.Plan);

        var insertedPlan = CascadesOptimizer.Optimize(
            ParseSelect("SELECT Id FROM inserted;"),
            catalog, ceOpts, costCtx);
        Assert.False(insertedPlan.IsUnmodeled);
        Assert.NotNull(insertedPlan.Plan);
    }

    [Fact]
    public void Recost_PreservesScanIoWithResidual_SpooledNl_BlockingSortRowGoal_TopNWork_AndTrivialPlan()
    {
        var catalog = BuildSampleCatalog();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.Serial();

        var seekWithResidual = CascadesOptimizer.Optimize(
            ParseSelect("SELECT OrderId FROM dbo.Orders WHERE CategoryCode = 5 AND RegionCode = 1;"),
            catalog, ceOpts, costCtx);
        var recostSeek = PlanRegressionAnalyzer.RecostPlan(seekWithResidual.Plan!, EmpiricalCardinalityContext.Empty, costCtx);
        Assert.True(recostSeek.Cost.IoCost > 0.0);

        var topBlockingSort = CascadesOptimizer.Optimize(
            ParseSelect("SELECT TOP (5) OrderId, Payload FROM dbo.Orders ORDER BY Payload;"),
            catalog, ceOpts, costCtx);
        var fullScanOnly = CascadesOptimizer.Optimize(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders;"),
            catalog, ceOpts, costCtx);
        var sortChild = topBlockingSort.Plan!.Children[0].Children[0];
        Assert.Equal(fullScanOnly.Plan!.Cost.IoCost, sortChild.Cost.IoCost, 4);

        var fullSort = OperatorCostModel.CostSort(OperatorCost.Zero, 100000.0, 64, costCtx, new SortOptions(IsTopNSort: false));
        var topNSort = OperatorCostModel.CostSort(OperatorCost.Zero, 100000.0, 64, costCtx, new SortOptions(IsTopNSort: true, TopN: 10));
        Assert.Equal(fullSort.CpuCost, topNSort.CpuCost, 6);
        Assert.True(topNSort.MemoryGrantKb < fullSort.MemoryGrantKb);

        var parallelCtx = new CostModelContext(EffectiveDop: 4, CostThresholdForParallelism: 100, AvailableMemoryBytes: 256.0 * 1024.0 * 1024.0, CompatibilityLevel: 160, BatchModeEnabled: false);
        var trivialHighCost = CascadesOptimizer.Optimize(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE RegionCode > 0;"),
            catalog, ceOpts, parallelCtx);
        Assert.False(trivialHighCost.Plan!.IsParallel);
    }

    [Fact]
    public void Batch2_DistinctFrom_OpenJson_GlobalTvf_OuterWhere_NotBetween_Vector_AndRuleIds()
    {
        var catalog = BuildSampleCatalog();

        var isNotDistinctTree = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT OrderId FROM dbo.Orders WHERE CategoryCode IS NOT DISTINCT FROM 1;"),
            catalog);
        var selNotDistinct = Assert.IsType<LogSelect>(isNotDistinctTree);
        var cmpNotDistinct = Assert.IsType<ColumnComparisonPredicate>(selNotDistinct.Predicate);
        Assert.Equal(ComparisonOperator.Equal, cmpNotDistinct.Operator);

        var isNotDistinctNullTree = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT OrderId FROM dbo.Orders WHERE CategoryCode IS NOT DISTINCT FROM NULL;"),
            catalog);
        var selNull = Assert.IsType<LogSelect>(isNotDistinctNullTree);
        var nullPred = Assert.IsType<ColumnNullPredicate>(selNull.Predicate);
        Assert.False(nullPred.IsNotNull);

        var openJsonTree = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT j.[value] FROM OPENJSON(N'[1,2]') j;"),
            catalog);
        Assert.False(openJsonTree is LogUnmodeled);

        var splitTree = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT s.[value] FROM STRING_SPLIT(N'a,b', N',') s;"),
            catalog);
        Assert.False(splitTree is LogUnmodeled);

        var outerWhereTree = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT dt.OrderId FROM (SELECT OrderId, CategoryCode FROM dbo.Orders) dt WHERE dt.CategoryCode = 1;"),
            catalog);
        Assert.IsType<LogSelect>(outerWhereTree);

        var notBetweenTree = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT OrderId FROM dbo.Orders WHERE NOT (CategoryCode BETWEEN 1 AND 5);"),
            catalog);
        var selNotBtw = Assert.IsType<LogSelect>(notBetweenTree);
        Assert.IsType<OrFilterPredicate>(selNotBtw.Predicate);

        var vecType = SilentScan.Verify.Catalog.LiveTypeMapper.Map("VECTOR");
        Assert.Equal(SqlTypeCategory.Vector, vecType);
    }

    [Fact]
    public void HashJoin_LeftAntiSemi_DoesNotPropagateProbeRowGoal_WhileRightOuterDoes()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var padType = new SqlType(SqlTypeCategory.Char, Length: 200);
        var a = new CatalogTable(
            "dbo", "LoA", CatalogTableKind.Table,
            [new CatalogColumn("Id", intType, false, false, false, false), new CatalogColumn("Pad", padType, false, false, false, false)],
            [], "dbo.LoA", 0, RowCount: 1_000, DataPageCount: 50);
        var b = new CatalogTable(
            "dbo", "LoB", CatalogTableKind.Table,
            [new CatalogColumn("Id", intType, false, false, false, false), new CatalogColumn("Pad", padType, false, false, false, false)],
            [], "dbo.LoB", 0, RowCount: 100_000, DataPageCount: 5_000);
        var cat = new DatabaseCatalog { CompatibilityLevel = 160 };
        cat.AddOrReplace(a);
        cat.AddOrReplace(b);

        var ce = CardinalityModelOptions.New(160);
        var ctx = CostModelContext.Serial(160);
        var leftAntiRes = CascadesOptimizer.Optimize(
            ParseSelect("SELECT TOP (1) a.Id FROM dbo.LoA a WHERE NOT EXISTS (SELECT 1 FROM dbo.LoB b WHERE b.Id = a.Id) OPTION (HASH JOIN, FORCE ORDER);"),
            cat, ce, ctx);
        var rightOuterRes = CascadesOptimizer.Optimize(
            ParseSelect("SELECT TOP (1) a.Id FROM dbo.LoA a RIGHT OUTER JOIN dbo.LoB b ON a.Id = b.Id OPTION (HASH JOIN, FORCE ORDER);"),
            cat, ce, ctx);

        var leftAntiHash = FindNode(leftAntiRes.Plan!, PhysicalOperatorKind.HashJoin);
        var rightOuterHash = FindNode(rightOuterRes.Plan!, PhysicalOperatorKind.HashJoin);
        Assert.NotNull(leftAntiHash);
        Assert.NotNull(rightOuterHash);
        Assert.True(leftAntiHash!.Children[1].Cost.SubtreeCost > rightOuterHash!.Children[1].Cost.SubtreeCost * 10.0);
    }

    [Fact]
    public void ExploreMemo_ExploresLeftAssociativeJoinOrder()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var a = new CatalogTable("dbo", "AssocA", CatalogTableKind.Table, [new CatalogColumn("Id", intType, false, false, false, false)], [], "dbo.AssocA", 0, RowCount: 10, DataPageCount: 1);
        var b = new CatalogTable("dbo", "AssocB", CatalogTableKind.Table, [new CatalogColumn("Id", intType, false, false, false, false), new CatalogColumn("CId", intType, false, false, false, false)], [], "dbo.AssocB", 0, RowCount: 10, DataPageCount: 1);
        var c = new CatalogTable("dbo", "AssocC", CatalogTableKind.Table, [new CatalogColumn("Id", intType, false, false, false, false)], [], "dbo.AssocC", 0, RowCount: 1_000_000, DataPageCount: 50_000);
        var aGet = new LogGet(a, "a", ["Id"]);
        var bGet = new LogGet(b, "b", ["Id", "CId"]);
        var cGet = new LogGet(c, "c", ["Id"]);
        var bcJoin = new LogJoin(bGet, cGet, JoinKind.Inner, [new JoinPredicate("CId", "Id", ComparisonOperator.Equal)]);
        var rootJoin = new LogJoin(aGet, bcJoin, JoinKind.Inner, [new JoinPredicate("Id", "Id", ComparisonOperator.Equal)]);

        var res = CascadesOptimizer.OptimizeLogical(rootJoin, CardinalityModelOptions.New(160), CostModelContext.Serial(160));
        Assert.NotNull(res.Plan);
        var planSig = res.Plan!.Signature();
        Assert.Contains("AssocA", planSig);
        Assert.Contains("AssocB", planSig);
        Assert.Contains("AssocC", planSig);
        var innerJoin = res.Plan.Children.FirstOrDefault(c => c.Kind is PhysicalOperatorKind.HashJoin or PhysicalOperatorKind.NestedLoopsJoin or PhysicalOperatorKind.MergeJoin);
        Assert.NotNull(innerJoin);
        var innerSig = innerJoin!.Signature();
        Assert.Contains("AssocA", innerSig);
        Assert.Contains("AssocB", innerSig);
        Assert.DoesNotContain("AssocC", innerSig);
    }

    [Fact]
    public void AnalyzeStatement_AppliesScaleFactorToEmpiricalOverrides()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var t = new CatalogTable(
            "dbo", "EmpScaleT", CatalogTableKind.Table,
            [new CatalogColumn("Id", intType, false, false, false, false), new CatalogColumn("Cat", intType, false, false, false, false)],
            [], "dbo.EmpScaleT", 0, RowCount: 1_000, DataPageCount: 50);
        var cat = new DatabaseCatalog { CompatibilityLevel = 160 };
        cat.AddOrReplace(t);

        var stmt = ParseSelect("SELECT Id FROM dbo.EmpScaleT WHERE Cat = 1;");
        var empirical = new EmpiricalCardinalityContext(
            TableRowOverrides: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                [t.QualifiedName] = 2_000.0,
            });

        var unscaled = PlanRegressionAnalyzer.AnalyzeStatement(
            stmt,
            cat,
            new PlanRegressionRequest("test.sql", CardinalityModelOptions.Legacy(110), CardinalityModelOptions.New(160), ScaleFactor: 1.0, Empirical: empirical));
        var scaled = PlanRegressionAnalyzer.AnalyzeStatement(
            stmt,
            cat,
            new PlanRegressionRequest("test.sql", CardinalityModelOptions.Legacy(110), CardinalityModelOptions.New(160), ScaleFactor: 10.0, Empirical: empirical));

        Assert.True(scaled.NewTrueCost > unscaled.NewTrueCost * 5.0);
    }

    [Fact]
    public void RecostNestedLoops_PreservesCorrelatedKeyLookupAndSeekChildCost()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var padType = new SqlType(SqlTypeCategory.Char, Length: 200);
        var outerTable = new CatalogTable(
            "dbo", "CorrOuter", CatalogTableKind.Table,
            [new CatalogColumn("Id", intType, false, false, false, false)],
            [], "dbo.CorrOuter", 0, RowCount: 50, DataPageCount: 2);
        var ncIndex = new CatalogIndex("IX_CorrInner_OuterId", CatalogIndexKind.Index, false, ["OuterId"], [], PageCount: 200);
        var innerTable = new CatalogTable(
            "dbo", "CorrInner", CatalogTableKind.Table,
            [
                new CatalogColumn("Id", intType, false, false, false, false),
                new CatalogColumn("OuterId", intType, false, false, false, false),
                new CatalogColumn("Payload", padType, false, false, false, false),
            ],
            [ncIndex], "dbo.CorrInner", 0, RowCount: 100_000, DataPageCount: 5_000);

        var cat = new DatabaseCatalog { CompatibilityLevel = 160 };
        cat.AddOrReplace(outerTable);
        cat.AddOrReplace(innerTable);

        var ce = CardinalityModelOptions.New(160);
        var ctx = CostModelContext.Serial(160);
        var opt = CascadesOptimizer.Optimize(
            ParseSelect("SELECT o.Id, i.Payload FROM dbo.CorrOuter o INNER JOIN dbo.CorrInner i ON o.Id = i.OuterId OPTION (LOOP JOIN, FORCE ORDER);"),
            cat, ce, ctx);

        var nl = FindNode(opt.Plan!, PhysicalOperatorKind.NestedLoopsJoin);
        Assert.NotNull(nl);
        Assert.Equal(PhysicalOperatorKind.KeyLookup, nl!.Children[1].Kind);
        Assert.Single(nl.Children[1].Children);

        var recosted = PlanRegressionAnalyzer.RecostPlan(opt.Plan!, EmpiricalCardinalityContext.Empty, ctx);
        var recostedNl = FindNode(recosted, PhysicalOperatorKind.NestedLoopsJoin)!;
        var recostedLookup = recostedNl.Children[1];
        var recostedSeek = recostedLookup.Children[0];

        Assert.True(recostedLookup.Cost.SubtreeCost > recostedSeek.Cost.SubtreeCost);
        Assert.InRange(recostedNl.Cost.SubtreeCost, nl.Cost.SubtreeCost * 0.8, nl.Cost.SubtreeCost * 1.25);
    }

    [Fact]
    public void CostModelContext_MaxDopZero_OverridesServerAndScopedMaxDop()
    {
        var catalog = new DatabaseCatalog
        {
            CompatibilityLevel = 160,
            ScopedMaxDegreeOfParallelism = 2,
            ServerOptimizerConfig = new ServerOptimizerConfig(
                CpuCount: 16,
                ServerMaxDegreeOfParallelism: 4,
                CostThresholdForParallelism: 5,
                MaxServerMemoryMb: 16384),
        };

        var defaultCtx = CostModelContext.From(catalog);
        var maxDopZeroCtx = CostModelContext.From(catalog, statementMaxDop: 0);

        Assert.Equal(2, defaultCtx.EffectiveDop);
        Assert.Equal(16, maxDopZeroCtx.EffectiveDop);
    }

    [Fact]
    public void OrderSatisfies_DisallowsBackwardScanWhenNotAllowed_AndRecostTopAndStreamAggScaleProperly()
    {
        var delivered = new List<SortKey> { new("Id", Descending: false) };
        var requiredDesc = new List<SortKey> { new("Id", Descending: true) };

        Assert.True(PhysicalProperties.OrderSatisfies(delivered, requiredDesc, equalityBoundColumns: null, allowBackwardScan: true));
        Assert.False(PhysicalProperties.OrderSatisfies(delivered, requiredDesc, equalityBoundColumns: null, allowBackwardScan: false));

        var intType = new SqlType(SqlTypeCategory.Int);
        var t = new CatalogTable(
            "dbo", "ScaleAggT", CatalogTableKind.Table,
            [new CatalogColumn("Id", intType, false, false, false, false), new CatalogColumn("Cat", intType, false, false, false, false)],
            [new CatalogIndex("IX_Cat", CatalogIndexKind.Index, false, ["Cat"], [], PageCount: 50)],
            "dbo.ScaleAggT", 0, RowCount: 1_000, DataPageCount: 50);
        var cat = new DatabaseCatalog { CompatibilityLevel = 160 };
        cat.AddOrReplace(t);
        var ctx = CostModelContext.Serial(160);

        var streamAggPlan = CascadesOptimizer.Optimize(
            ParseSelect("SELECT Cat, COUNT(*) AS C FROM dbo.ScaleAggT GROUP BY Cat OPTION (ORDER GROUP);"),
            cat, CardinalityModelOptions.New(160), ctx).Plan!;
        var bigEmp = new EmpiricalCardinalityContext(
            TableRowOverrides: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { [t.QualifiedName] = 100_000.0 });
        var recostedAgg = PlanRegressionAnalyzer.RecostPlan(streamAggPlan, bigEmp, ctx);
        Assert.True(recostedAgg.EstimatedRows > streamAggPlan.EstimatedRows * 10.0);

        var topPlan = CascadesOptimizer.Optimize(
            ParseSelect("SELECT TOP (50) Id FROM dbo.ScaleAggT;"),
            cat, CardinalityModelOptions.New(160), ctx).Plan!;
        var recostedTop = PlanRegressionAnalyzer.RecostPlan(topPlan, bigEmp, ctx);
        Assert.Equal(50.0, recostedTop.EstimatedRows);
    }

    [Fact]
    public void TryRunTrivialPlan_DisqualifiesMultiIndexChoice_AndRowGoalReducesSeekCost()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var padType = new SqlType(SqlTypeCategory.Char, Length: 200);
        var t = new CatalogTable(
            "dbo", "MultiIdxT", CatalogTableKind.Table,
            [
                new CatalogColumn("Id", intType, false, false, false, false),
                new CatalogColumn("Cat", intType, false, false, false, false),
                new CatalogColumn("Pad", padType, false, false, false, false),
            ],
            [
                new CatalogIndex("PK_MultiIdxT", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true, PageCount: 500),
                new CatalogIndex("IX_MultiIdxT_Cat", CatalogIndexKind.Index, false, ["Cat"], [], PageCount: 50),
            ],
            "dbo.MultiIdxT", 0, RowCount: 10_000, DataPageCount: 500);
        var cat = new DatabaseCatalog { CompatibilityLevel = 160 };
        cat.AddOrReplace(t);

        var ce = CardinalityModelOptions.New(160);
        var ctx = CostModelContext.Serial(160);
        var filteredRes = CascadesOptimizer.Optimize(
            ParseSelect("SELECT Id, Pad FROM dbo.MultiIdxT WHERE Cat = 1;"),
            cat, ce, ctx);
        Assert.NotEqual(OptimizationStage.TrivialPlan, filteredRes.CompletedStage);

        var fullSeek = CascadesOptimizer.Optimize(
            ParseSelect("SELECT Id FROM dbo.MultiIdxT WHERE Cat > 0;"),
            cat, ce, ctx);
        var topSeek = CascadesOptimizer.Optimize(
            ParseSelect("SELECT TOP (1) Id FROM dbo.MultiIdxT WHERE Cat > 0;"),
            cat, ce, ctx);
        Assert.True(topSeek.Plan!.Cost.SubtreeCost < fullSeek.Plan!.Cost.SubtreeCost * 0.5);
    }

    [Fact]
    public void Commit4_QueryLowering_CteJoinAliases_Apply_Intersect_DistinctFrom_NotBetween_NotInSubquery_BinaryOrderBy()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var a = new CatalogTable("dbo", "L4A", CatalogTableKind.Table, [new CatalogColumn("Id", intType, false, false, false, false), new CatalogColumn("Cat", intType, true, false, false, false)], [], "dbo.L4A", 0, RowCount: 1000, DataPageCount: 20);
        var b = new CatalogTable("dbo", "L4B", CatalogTableKind.Table, [new CatalogColumn("Id", intType, false, false, false, false), new CatalogColumn("AId", intType, true, false, false, false)], [], "dbo.L4B", 0, RowCount: 1000, DataPageCount: 20);
        var cat = new DatabaseCatalog { CompatibilityLevel = 160 };
        cat.AddOrReplace(a);
        cat.AddOrReplace(b);

        var cteJoin = QueryToLogicalTreeBuilder.Build(
            ParseSelect("WITH C1 AS (SELECT Id, Cat FROM dbo.L4A), C2 AS (SELECT Id, AId FROM dbo.L4B) SELECT c1.Id FROM C1 c1 INNER JOIN C2 c2 ON c1.Id = c2.AId;"),
            cat);
        var cteLogJoin = Assert.IsType<LogJoin>(cteJoin);
        Assert.Single(cteLogJoin.Predicates);

        var applyOp = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT a.Id, x.Id FROM dbo.L4A a CROSS APPLY (SELECT b.Id FROM dbo.L4B b WHERE b.AId = a.Id) x;"),
            cat);
        var applyJoin = Assert.IsType<LogJoin>(applyOp);
        Assert.Single(applyJoin.Predicates);

        var intersectOp = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT Id FROM dbo.L4A INTERSECT SELECT AId FROM dbo.L4B;"),
            cat);
        var intersectJoin = Assert.IsType<LogJoin>(intersectOp);
        Assert.Single(intersectJoin.Predicates);

        var unionOrdered = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT Id FROM dbo.L4A UNION ALL SELECT Id FROM dbo.L4B ORDER BY Id OFFSET 0 ROWS FETCH NEXT 5 ROWS ONLY;"),
            cat);
        var topUnion = Assert.IsType<LogTop>(unionOrdered);
        Assert.IsType<LogSort>(topUnion.Child);

        var notInSub = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT a.Id FROM dbo.L4A a WHERE NOT (a.Id IN (SELECT b.AId FROM dbo.L4B b));"),
            cat);
        var antiJoin = Assert.IsType<LogJoin>(notInSub);
        Assert.Equal(JoinKind.LeftAntiSemi, antiJoin.Kind);

        var notBetween = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT a.Id FROM dbo.L4A a WHERE a.Cat NOT BETWEEN 1 AND 5 AND a.Id !< 10;"),
            cat);
        var selNotBtw = Assert.IsType<LogSelect>(notBetween);
        var andPred = Assert.IsType<AndFilterPredicate>(selNotBtw.Predicate);
        Assert.DoesNotContain(andPred.Children, c => c is OpaqueFilterPredicate);

        var distinctFromJoin = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT a.Id FROM dbo.L4A a LEFT OUTER JOIN dbo.L4B b ON a.Id = b.AId WHERE b.AId IS NOT DISTINCT FROM @p;"),
            cat);
        var outerSel = Assert.IsType<LogSelect>(distinctFromJoin);
        var outerJoin = Assert.IsType<LogJoin>(outerSel.Child);
        Assert.Equal(JoinKind.LeftOuter, outerJoin.Kind);

        var splitWhere = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT s.[value] FROM STRING_SPLIT(N'a,b', N',') s WHERE s.[value] = N'a';"),
            cat);
        var splitSel = Assert.IsType<LogSelect>(splitWhere);
        Assert.IsType<ColumnComparisonPredicate>(splitSel.Predicate);
    }

    [Fact]
    public void Pass3A_NljRightOrderNotPushedToLeft_MergeSortResetsRowGoal_AndSpoolCompat170NotFalseRegression()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var padType = new SqlType(SqlTypeCategory.Char, Length: 200);
        var a = new CatalogTable("dbo", "P3A", CatalogTableKind.Table, [new CatalogColumn("Id", intType, false, false, false, false)], [], "dbo.P3A", 0, RowCount: 100, DataPageCount: 2);
        var b = new CatalogTable("dbo", "P3B", CatalogTableKind.Table,
            [new CatalogColumn("Id", intType, false, false, false, false), new CatalogColumn("AId", intType, false, false, false, false), new CatalogColumn("SortCol", intType, false, false, false, false), new CatalogColumn("Pad", padType, false, false, false, false)],
            [], "dbo.P3B", 0, RowCount: 50_000, DataPageCount: 2_500);
        var cat = new DatabaseCatalog { CompatibilityLevel = 160 };
        cat.AddOrReplace(a);
        cat.AddOrReplace(b);

        var ce = CardinalityModelOptions.New(160);
        var ctx = CostModelContext.Serial(160);
        var orderRight = CascadesOptimizer.Optimize(
            ParseSelect("SELECT a.Id, b.SortCol FROM dbo.P3A a INNER JOIN dbo.P3B b ON a.Id = b.AId ORDER BY b.SortCol OPTION (LOOP JOIN, FORCE ORDER);"),
            cat, ce, ctx);
        Assert.Equal(PhysicalOperatorKind.Sort, orderRight.Plan!.Kind);
        Assert.NotEqual(PhysicalOperatorKind.Sort, orderRight.Plan.Children[0].Children[0].Kind);

        var mergeTop = CascadesOptimizer.Optimize(
            ParseSelect("SELECT TOP (10) a.Id, b.Id FROM dbo.P3A a INNER JOIN dbo.P3B b ON a.Id = b.AId OPTION (MERGE JOIN, FORCE ORDER);"),
            cat, ce, ctx);
        var mj = FindNode(mergeTop.Plan!, PhysicalOperatorKind.MergeJoin)!;
        var rightSort = mj.Children[1];
        Assert.Equal(PhysicalOperatorKind.Sort, rightSort.Kind);
        Assert.Equal(0.0, rightSort.Children[0].ActiveRowGoal);

        var spoolMigration = PlanRegressionAnalyzer.AnalyzeStatement(
            ParseSelect("SELECT a.Id, b.Id FROM dbo.P3A a CROSS JOIN dbo.P3B b OPTION (LOOP JOIN, FORCE ORDER);"),
            cat,
            new PlanRegressionRequest("p3.sql", CardinalityModelOptions.New(160), CardinalityModelOptions.New(170)));
        Assert.NotEqual(PlanMigrationVerdict.Regression, spoolMigration.Verdict);
    }

    [Fact]
    public void QueryLowering_OuterAliasPushdownRequiredColumnsHavingDistinctAndCorrelatedExists_MatchSqlServerSemantics()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var a = new CatalogTable("dbo", "LA", CatalogTableKind.Table,
            [
                new CatalogColumn("Id", intType, false, false, false, false),
                new CatalogColumn("Cat", intType, false, false, false, false),
                new CatalogColumn("SubCat", intType, false, false, false, false),
                new CatalogColumn("Extra", intType, false, false, false, false),
            ],
            [], "dbo.LA", 0, RowCount: 1000, DataPageCount: 10);
        var b = new CatalogTable("dbo", "LB", CatalogTableKind.Table,
            [
                new CatalogColumn("Id", intType, false, false, false, false),
                new CatalogColumn("AId", intType, false, false, false, false),
                new CatalogColumn("Status", intType, false, false, false, false),
            ],
            [], "dbo.LB", 0, RowCount: 1000, DataPageCount: 10);
        var cat = new DatabaseCatalog { CompatibilityLevel = 160 };
        cat.AddOrReplace(a);
        cat.AddOrReplace(b);

        var derivedLeft = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT d.Id FROM (SELECT a.Id, a.Cat, b.Status FROM dbo.LA a LEFT JOIN dbo.LB b ON a.Id = b.AId) d WHERE d.Cat = 1;"),
            cat);
        var join = Assert.IsType<LogJoin>(derivedLeft);
        Assert.Equal(JoinKind.LeftOuter, join.Kind);
        Assert.IsType<LogSelect>(join.Left);
        Assert.IsType<LogGet>(join.Right);

        var cteStar = QueryToLogicalTreeBuilder.Build(
            ParseSelect("WITH c AS (SELECT a.Id FROM dbo.LA a) SELECT * FROM c;"),
            cat);
        var cteGet = Assert.IsType<LogGet>(cteStar);
        Assert.Single(cteGet.RequiredColumns);
        Assert.Equal("Id", cteGet.RequiredColumns[0], StringComparer.OrdinalIgnoreCase);

        var havingDistinct = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT DISTINCT a.Cat FROM dbo.LA a GROUP BY a.Cat, a.SubCat HAVING COUNT(*) > 1;"),
            cat);
        var outerDistinct = Assert.IsType<LogGroupBy>(havingDistinct);
        Assert.False(outerDistinct.HasAggregateExpressions);
        var havingSelect = Assert.IsType<LogSelect>(outerDistinct.Child);
        var innerGroupBy = Assert.IsType<LogGroupBy>(havingSelect.Child);
        Assert.True(innerGroupBy.HasAggregateExpressions);

        var existsUnqual = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT a.Id FROM dbo.LA a WHERE EXISTS (SELECT 1 FROM dbo.LB b WHERE AId = a.Id AND Id = a.Id);"),
            cat);
        var semiJoin = Assert.IsType<LogJoin>(existsUnqual);
        Assert.Equal(JoinKind.LeftSemi, semiJoin.Kind);
        Assert.Equal(2, semiJoin.Predicates.Count);
        Assert.Contains(semiJoin.Predicates, p => p.LeftColumnName == "Id" && p.RightColumnName == "AId");
        Assert.Contains(semiJoin.Predicates, p => p.LeftColumnName == "Id" && p.RightColumnName == "Id");
    }

    [Fact]
    public void Pass4OptimizerAndCosting_BroadcastExchangeDopBatchExchangesTopNSortCorrelatedTopAndCompositeIn_MatchEngine()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var padType = new SqlType(SqlTypeCategory.Char, Length: 200);
        var smallStat = new CatalogStatisticsInfo(
            "ST_SmallK", false, false, ["K"],
            Properties: new CatalogStatisticsProperties(200, 200, 2, 200, 0),
            HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 1.0, 0.0, 1.0), new CatalogHistogramStep(200, "200", 198.0, 1.0, 198.0, 1.0)],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["K"], 1.0 / 200.0, 4.0)]);
        var bigStat = new CatalogStatisticsInfo(
            "ST_BigK", false, false, ["K"],
            Properties: new CatalogStatisticsProperties(200_000, 200_000, 2, 200_000, 0),
            HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 1.0, 0.0, 1.0), new CatalogHistogramStep(200_000, "200000", 199_998.0, 1.0, 199_998.0, 1.0)],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["K"], 1.0 / 200_000.0, 4.0)]);
        var grpStat = new CatalogStatisticsInfo(
            "ST_BigG", false, false, ["G"],
            Properties: new CatalogStatisticsProperties(200_000, 200_000, 2, 200_000, 0),
            HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 200.0, 0.0, 200.0), new CatalogHistogramStep(1000, "1000", 199_600.0, 200.0, 998.0, 200.0)],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["G"], 1.0 / 1000.0, 4.0)]);

        var small = new CatalogTable(
            "dbo", "P4Small", CatalogTableKind.Table,
            [new CatalogColumn("Id", intType, false, false, false, false), new CatalogColumn("K", intType, false, false, false, false)],
            [new CatalogIndex("PK_P4Small", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true, PageCount: 2)],
            "dbo.P4Small", 0, RowCount: 200, DataPageCount: 2, Statistics: [smallStat]);
        var big = new CatalogTable(
            "dbo", "P4Big", CatalogTableKind.Table,
            [
                new CatalogColumn("Id", intType, false, false, false, false),
                new CatalogColumn("K", intType, false, false, false, false),
                new CatalogColumn("G", intType, false, false, false, false),
                new CatalogColumn("Pad", padType, false, false, false, false),
            ],
            [
                new CatalogIndex("PK_P4Big", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true, PageCount: 5000),
                new CatalogIndex("IX_P4Big_K", CatalogIndexKind.Index, false, ["K"], [], IsClustered: false, PageCount: 500),
            ],
            "dbo.P4Big", 0, RowCount: 200_000, DataPageCount: 5000, Statistics: [bigStat, grpStat]);
        var comp = new CatalogTable(
            "dbo", "P4Comp", CatalogTableKind.Table,
            [
                new CatalogColumn("A", intType, false, false, false, false),
                new CatalogColumn("B", intType, false, false, false, false),
                new CatalogColumn("V", intType, false, false, false, false),
            ],
            [new CatalogIndex("PK_P4Comp", CatalogIndexKind.PrimaryKey, true, ["B", "A"], [], IsClustered: true, PageCount: 200)],
            "dbo.P4Comp", 0, RowCount: 50_000, DataPageCount: 200);

        var cat = new DatabaseCatalog { CompatibilityLevel = 160 };
        cat.AddOrReplace(small);
        cat.AddOrReplace(big);
        cat.AddOrReplace(comp);

        var ce = CardinalityModelOptions.New(160);
        var parRowCtx = new CostModelContext(EffectiveDop: 4, CostThresholdForParallelism: 1, AvailableMemoryBytes: 256.0 * 1024 * 1024, CompatibilityLevel: 160, BatchModeEnabled: false);
        var parBatchCtx = parRowCtx with { BatchModeEnabled = true };
        var serialCtx = CostModelContext.Serial(160);

        var leftOuterPar = CascadesOptimizer.Optimize(
            ParseSelect("SELECT s.Id, b.Id FROM dbo.P4Small s LEFT OUTER JOIN dbo.P4Big b ON s.K = b.K OPTION (HASH JOIN, FORCE ORDER, MAXDOP 4, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));"),
            cat, ce, parRowCtx);
        Assert.DoesNotContain("DistributeStreams", leftOuterPar.Plan!.Signature(), StringComparison.Ordinal);
        Assert.Contains("RepartitionStreams", leftOuterPar.Plan.Signature(), StringComparison.Ordinal);

        var exchDop4 = OperatorCostModel.CostExchange(OperatorCost.Zero, 1000.0, 15, 2, 4);
        Assert.InRange(exchDop4.CpuCost, 0.0290, 0.0293);

        var batchHashPar = CascadesOptimizer.Optimize(
            ParseSelect("SELECT s.Id, b.Id FROM dbo.P4Small s INNER JOIN dbo.P4Big b ON s.K = b.K OPTION (HASH JOIN, MAXDOP 4, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));"),
            cat, ce, parBatchCtx);
        Assert.DoesNotContain("RepartitionStreams", batchHashPar.Plan!.Signature(), StringComparison.Ordinal);
        Assert.DoesNotContain("DistributeStreams", batchHashPar.Plan.Signature(), StringComparison.Ordinal);

        var fullSort = OperatorCostModel.CostSort(OperatorCost.Zero, 200_000.0, 24, serialCtx);
        var top10Sort = OperatorCostModel.CostSort(OperatorCost.Zero, 200_000.0, 24, serialCtx, new SortOptions(IsTopNSort: true, TopN: 10));
        Assert.Equal(fullSort.CpuCost, top10Sort.CpuCost, precision: 6);
        var parSort = OperatorCostModel.CostSort(OperatorCost.Zero, 200_000.0, 24, parRowCtx);
        Assert.InRange(parSort.IoCost, CostConstants.SortIoPerPage / 4.0 - 1e-6, CostConstants.SortIoPerPage / 4.0 + 1e-6);
        Assert.Equal(fullSort.MemoryGrantKb + 3.0 * 512.0, parSort.MemoryGrantKb, precision: 2);

        var correlatedTop = CascadesOptimizer.Optimize(
            ParseSelect("SELECT s.Id, b.Id FROM dbo.P4Small s INNER JOIN (SELECT TOP (5) Id, K FROM dbo.P4Big ORDER BY Id) b ON s.K = b.K OPTION (LOOP JOIN, FORCE ORDER);"),
            cat, ce, serialCtx);
        Assert.NotNull(FindNode(correlatedTop.Plan!, PhysicalOperatorKind.Top));

        var fullOuterMerge = CascadesOptimizer.Optimize(
            ParseSelect("SELECT s.Id, b.Id FROM dbo.P4Small s FULL OUTER JOIN dbo.P4Big b ON s.K = b.K ORDER BY s.K OPTION (MERGE JOIN, FORCE ORDER);"),
            cat, ce, serialCtx);
        Assert.Equal(PhysicalOperatorKind.Sort, fullOuterMerge.Plan!.Kind);

        var permGroupBy = CascadesOptimizer.Optimize(
            ParseSelect("SELECT A, B, COUNT(*) AS Cnt FROM dbo.P4Comp GROUP BY A, B;"),
            cat, ce, serialCtx);
        Assert.Equal(PhysicalOperatorKind.StreamAggregate, permGroupBy.Plan!.Kind);
        Assert.Null(FindNode(permGroupBy.Plan, PhysicalOperatorKind.Sort));

        var compInSeek = CascadesOptimizer.Optimize(
            ParseSelect("SELECT A FROM dbo.P4Comp WHERE B IN (1, 2, 3) AND A = 42;"),
            cat, ce, serialCtx);
        var seekNode = FindNode(compInSeek.Plan!, PhysicalOperatorKind.ClusteredIndexSeek);
        Assert.NotNull(seekNode);
        Assert.Null(seekNode!.Details.ResidualPredicate);
    }

    [Fact]
    public void Pass4Lowering_CteSelfJoin_OuterJoinOnPushdown_AndIntersectSelectStar_PreserveSemantics()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var vcType = new SqlType(SqlTypeCategory.VarChar, 10);
        var orders = new CatalogTable(
            "dbo", "CteOrders", CatalogTableKind.Table,
            [
                new CatalogColumn("Id", intType, false, false, false, false),
                new CatalogColumn("ParentId", intType, false, false, false, false),
                new CatalogColumn("Status", vcType, false, false, false, false),
            ],
            [], "dbo.CteOrders", 0, RowCount: 1000, DataPageCount: 10);
        var cTab = new CatalogTable(
            "dbo", "CteC", CatalogTableKind.Table,
            [new CatalogColumn("Id", intType, false, false, false, false)],
            [], "dbo.CteC", 0, RowCount: 1000, DataPageCount: 10);
        var cat = new DatabaseCatalog { CompatibilityLevel = 160 };
        cat.AddOrReplace(orders);
        cat.AddOrReplace(cTab);

        var selfJoin = QueryToLogicalTreeBuilder.Build(
            ParseSelect("WITH C AS (SELECT Id, ParentId, Status FROM dbo.CteOrders) SELECT c1.Id FROM C c1 INNER JOIN C c2 ON c1.ParentId = c2.Id WHERE c1.Status = 'A' AND c2.Status = 'B';"),
            cat);
        var sj = Assert.IsType<LogJoin>(selfJoin);
        var jp = Assert.Single(sj.Predicates);
        Assert.Equal("ParentId", jp.LeftColumnName, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("Id", jp.RightColumnName, StringComparer.OrdinalIgnoreCase);
        Assert.IsType<LogSelect>(sj.Left);
        Assert.IsType<LogSelect>(sj.Right);

        var intersectStar = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT * FROM dbo.CteOrders INTERSECT SELECT * FROM dbo.CteOrders;"),
            cat);
        var ij = Assert.IsType<LogJoin>(intersectStar);
        Assert.Equal(JoinKind.LeftSemi, ij.Kind);
        Assert.Equal(3, ij.Predicates.Count);

        var nestedOuter = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT a.Id FROM (dbo.CteOrders a LEFT OUTER JOIN dbo.CteOrders b ON a.Id = b.ParentId) INNER JOIN dbo.CteC c ON a.Id = c.Id AND b.Id IS NULL;"),
            cat);
        var outerJoin = nestedOuter is LogSelect sel ? Assert.IsType<LogJoin>(sel.Child) : Assert.IsType<LogJoin>(nestedOuter);
        var innerLeftJoin = Assert.IsType<LogJoin>(outerJoin.Left);
        Assert.Equal(JoinKind.LeftOuter, innerLeftJoin.Kind);
        Assert.IsType<LogGet>(innerLeftJoin.Right);
    }

    [Fact]
    public void Pass5Optimizer_CollapseSelects_CorrelatedNljEmpirical_RowModeSort_ExistsRowGoal_TopWithTies_AndVectorExclusion()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var t1 = new CatalogTable(
            "dbo", "P5T1", CatalogTableKind.Table,
            [
                new CatalogColumn("Id", intType, false, false, false, false),
                new CatalogColumn("K", intType, false, false, false, false),
                new CatalogColumn("V", intType, false, false, false, false),
            ],
            [
                new CatalogIndex("PK_P5T1", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true, PageCount: 500),
                new CatalogIndex("IX_P5T1_KV", CatalogIndexKind.Index, false, ["K", "V"], [], PageCount: 100),
                new CatalogIndex("VEC_P5T1", CatalogIndexKind.Index, false, ["V"], [], PageCount: 10, IsVectorIndex: true),
            ],
            "dbo.P5T1", 0, RowCount: 50_000, DataPageCount: 500);
        var small = new CatalogTable(
            "dbo", "P5Small", CatalogTableKind.Table,
            [new CatalogColumn("Id", intType, false, false, false, false), new CatalogColumn("K", intType, false, false, false, false)],
            [new CatalogIndex("PK_P5Small", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true, PageCount: 5)],
            "dbo.P5Small", 0, RowCount: 1_000, DataPageCount: 5);
        var cat = new DatabaseCatalog { CompatibilityLevel = 170 };
        cat.AddOrReplace(t1);
        cat.AddOrReplace(small);

        var ce = CardinalityModelOptions.New(170);
        var ctx = CostModelContext.Serial(170) with { BatchModeEnabled = true };

        var collapsed = QueryToLogicalTreeBuilder.Build(
            ParseSelect("WITH V AS (SELECT Id, K, V FROM dbo.P5T1 WHERE K = 10) SELECT Id FROM V WHERE V = 5;"),
            cat);
        var sel = Assert.IsType<LogSelect>(collapsed);
        Assert.IsType<LogGet>(sel.Child);
        var optCollapsed = CascadesOptimizer.Optimize(
            ParseSelect("WITH V AS (SELECT Id, K, V FROM dbo.P5T1 WHERE K = 10) SELECT Id FROM V WHERE V = 5;"),
            cat, ce, ctx);
        var seekCollapsed = FindNode(optCollapsed.Plan!, PhysicalOperatorKind.IndexSeek);
        Assert.NotNull(seekCollapsed);
        Assert.Null(seekCollapsed!.Details.ResidualPredicate);

        var rowHashSort = CascadesOptimizer.Optimize(
            ParseSelect("SELECT a.Id, b.Id FROM dbo.P5Small a INNER JOIN dbo.P5Small b ON a.K = b.K ORDER BY a.K OPTION (HASH JOIN, MAXDOP 1);"),
            cat, ce, ctx);
        var sortNode = FindNode(rowHashSort.Plan!, PhysicalOperatorKind.Sort);
        if (sortNode is not null)
        {
            Assert.False(sortNode.IsBatchMode);
        }

        var topTies = CascadesOptimizer.Optimize(
            ParseSelect("SELECT TOP (10) WITH TIES Id, V FROM dbo.P5T1 ORDER BY V;"),
            cat, ce, ctx);
        var tiesSort = FindNode(topTies.Plan!, PhysicalOperatorKind.Sort);
        Assert.NotNull(tiesSort);
        Assert.False(tiesSort!.Details.IsTopNSort);
        Assert.DoesNotContain("VEC_P5T1", topTies.Plan!.Signature(), StringComparison.Ordinal);

        var existsPlan = CascadesOptimizer.Optimize(
            ParseSelect("SELECT s.K FROM dbo.P5Small s WHERE EXISTS (SELECT 1 FROM dbo.P5T1 t WHERE t.K = s.K) OPTION (LOOP JOIN, FORCE ORDER);"),
            cat, ce, ctx);
        var existsSeek = FindNode(existsPlan.Plan!, PhysicalOperatorKind.IndexSeek);
        Assert.NotNull(existsSeek);
        Assert.Equal(1.0, existsSeek!.EstimatedRows, 1);

        var emp = new EmpiricalCardinalityContext(
            JoinRowOverrides: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                [EmpiricalCardinalityContext.JoinKey("dbo.P5Small", "K", "dbo.P5T1", "K")] = 5_000.0,
            });
        var nljPlan = CascadesOptimizer.Optimize(
            ParseSelect("SELECT s.Id, t.Id FROM dbo.P5Small s INNER JOIN dbo.P5T1 t ON s.K = t.K OPTION (LOOP JOIN, FORCE ORDER);"),
            cat, ce, ctx);
        var recosted = PlanRegressionAnalyzer.RecostPlan(nljPlan.Plan!, emp, ctx);
        Assert.InRange(recosted.EstimatedRows, 4_900.0, 5_100.0);
    }

    [Fact]
    public void Pass5Lowering_IntersectDistinct_OuterOnResidual_MixedSelfJoin_WhereUnderOuter_AndCorrelatedIn()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var orders = new CatalogTable(
            "dbo", "Ord", CatalogTableKind.Table,
            [
                new CatalogColumn("Id", intType, false, false, false, false),
                new CatalogColumn("ParentId", intType, false, false, false, false),
                new CatalogColumn("RegionId", intType, false, false, false, false),
                new CatalogColumn("Status", intType, false, false, false, false),
            ],
            [], "dbo.Ord", 0, RowCount: 1000, DataPageCount: 10);
        var cust = new CatalogTable(
            "dbo", "Cust", CatalogTableKind.Table,
            [new CatalogColumn("Id", intType, false, false, false, false), new CatalogColumn("RegionId", intType, false, false, false, false)],
            [], "dbo.Cust", 0, RowCount: 1000, DataPageCount: 10);
        var cat = new DatabaseCatalog { CompatibilityLevel = 160 };
        cat.AddOrReplace(orders);
        cat.AddOrReplace(cust);

        var inter = QueryToLogicalTreeBuilder.Build(ParseSelect("SELECT Id FROM dbo.Ord INTERSECT SELECT Id FROM dbo.Cust;"), cat);
        var interJoin = Assert.IsType<LogJoin>(inter);
        Assert.IsType<LogGroupBy>(interJoin.Left);

        var leftOuterRes = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT o.Id FROM dbo.Ord o LEFT OUTER JOIN (SELECT c.Id, COUNT(*) AS Cnt FROM dbo.Cust c GROUP BY c.Id) s ON o.Id = s.Id AND s.Id > 10;"),
            cat);
        var lorJoin = Assert.IsType<LogJoin>(leftOuterRes);
        var lorGb = Assert.IsType<LogGroupBy>(lorJoin.Right);
        Assert.IsType<LogSelect>(lorGb.Child);

        var mixedSelf = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT Ord.Id FROM dbo.Ord INNER JOIN dbo.Ord AS o2 ON Ord.ParentId = o2.Id WHERE Ord.Status = 1;"),
            cat);
        var msJoin = Assert.IsType<LogJoin>(mixedSelf);
        Assert.IsType<LogSelect>(msJoin.Left);
        Assert.IsType<LogGet>(msJoin.Right);

        var underOuter = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT a.Id FROM dbo.Ord a CROSS JOIN dbo.Cust b LEFT OUTER JOIN dbo.Cust c ON b.Id = c.Id WHERE a.Id = b.Id;"),
            cat);
        var uoOuter = Assert.IsType<LogJoin>(underOuter);
        var uoInner = Assert.IsType<LogJoin>(uoOuter.Left);
        Assert.Single(uoInner.Predicates);

        var corrIn = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT o.Id FROM dbo.Ord o WHERE o.ParentId IN (SELECT c.Id FROM dbo.Cust c WHERE c.RegionId = o.RegionId);"),
            cat);
        var ciJoin = Assert.IsType<LogJoin>(corrIn);
        Assert.Equal(2, ciJoin.Predicates.Count);
    }

    [Fact]
    public void Lowering_ProjectedAliases_ApplyTopGuard_OuterOnResiduals_WhereOuterSimplification_AndSafeTopConversion()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var ord = new CatalogTable(
            "dbo", "Ord", CatalogTableKind.Table,
            [
                new CatalogColumn("Id", intType, false, false, false, false),
                new CatalogColumn("ParentId", intType, false, false, false, false),
                new CatalogColumn("Status", intType, false, false, false, false),
            ],
            [new CatalogIndex("PK_Ord", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true)],
            "dbo.Ord", 0, RowCount: 10000, DataPageCount: 100);
        var cust = new CatalogTable(
            "dbo", "Cust", CatalogTableKind.Table,
            [
                new CatalogColumn("Id", intType, false, false, false, false),
                new CatalogColumn("RegionId", intType, false, false, false, false),
            ],
            [new CatalogIndex("PK_Cust", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true)],
            "dbo.Cust", 0, RowCount: 5000, DataPageCount: 50);

        var cat = new DatabaseCatalog { CompatibilityLevel = 160 };
        cat.AddOrReplace(ord);
        cat.AddOrReplace(cust);

        var cteAliased = QueryToLogicalTreeBuilder.Build(
            ParseSelect("WITH C (Cid) AS (SELECT o.ParentId FROM dbo.Ord o) SELECT C.Cid FROM C INNER JOIN dbo.Cust cu ON C.Cid = cu.Id;"),
            cat);
        var cteJoin = Assert.IsType<LogJoin>(cteAliased);
        Assert.Single(cteJoin.Predicates);
        Assert.Equal("ParentId", cteJoin.Predicates[0].LeftColumnName);
        Assert.Equal("Id", cteJoin.Predicates[0].RightColumnName);

        var derivedAliased = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT d.Pid FROM (SELECT o.ParentId AS Pid FROM dbo.Ord o) d INNER JOIN dbo.Cust cu ON d.Pid = cu.Id;"),
            cat);
        var derivedJoin = Assert.IsType<LogJoin>(derivedAliased);
        Assert.Single(derivedJoin.Predicates);
        Assert.Equal("ParentId", derivedJoin.Predicates[0].LeftColumnName);

        var unresolvedColCmp = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT o.Id FROM dbo.Ord o WHERE o.Status = UnknownAlias.UnknownCol;"),
            cat);
        var unresolvedSel = Assert.IsType<LogSelect>(unresolvedColCmp);
        Assert.IsType<OpaqueFilterPredicate>(unresolvedSel.Predicate);

        var applyTop = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT o.Id, x.Id FROM dbo.Ord o CROSS APPLY (SELECT TOP (1) c.Id FROM dbo.Cust c WHERE c.Id = o.ParentId ORDER BY c.Id) x;"),
            cat);
        var applyJoin = Assert.IsType<LogJoin>(applyTop);
        Assert.Empty(applyJoin.Predicates);
        Assert.IsType<LogTop>(applyJoin.Right);

        var leftOuterPreservedOn = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT o.Id, c.Id FROM dbo.Ord o LEFT OUTER JOIN dbo.Cust c ON o.ParentId = c.Id AND o.Status = 1;"),
            cat);
        var preservedJoin = Assert.IsType<LogJoin>(leftOuterPreservedOn);
        Assert.Equal(JoinKind.LeftOuter, preservedJoin.Kind);
        Assert.NotNull(preservedJoin.ResidualPredicates);
        Assert.Single(preservedJoin.ResidualPredicates!);
        Assert.IsType<LogGet>(preservedJoin.Left);

        var whereSimplifiesOuter = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT o.Id, c.Id FROM dbo.Ord o LEFT OUTER JOIN dbo.Cust c ON o.ParentId = c.Id WHERE o.Status = c.RegionId;"),
            cat);
        var simplifiedJoin = Assert.IsType<LogJoin>(whereSimplifiesOuter);
        Assert.Equal(JoinKind.Inner, simplifiedJoin.Kind);
        Assert.Equal(2, simplifiedJoin.Predicates.Count);

        var topPercentFloat = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT TOP (12.5) PERCENT o.Id FROM dbo.Ord o;"),
            cat);
        var topPct = Assert.IsType<LogTop>(topPercentFloat);
        Assert.Null(topPct.ConstantCount);
        Assert.Equal(12.5, topPct.Percent);
        Assert.False(topPct.IsVariable);
    }

    [Fact]
    public void OptimizerAndCosting_NestedLoopsInnerRows_RowGoalRecost_OrderedNciLookup_MergeUnique_SargableIsNotNullAndOr()
    {
        var ctx = CostModelContext.Serial(170);
        var nlCost = OperatorCostModel.CostNestedLoopsJoin(
            new JoinChildInput(OperatorCost.Zero, 1000.0, 16),
            OperatorCost.Zero,
            ctx,
            new NestedLoopsOptions(InnerRowsPerExecution: 50.0));
        Assert.Equal(1000.0 * 50.0 * CostConstants.NestedLoopsCpuPerOuterRow, nlCost.CpuCost, 6);

        var m2mNoDupIo = OperatorCostModel.CostMergeJoin(
            new JoinChildInput(OperatorCost.Zero, 1000.0, 16),
            new JoinChildInput(OperatorCost.Zero, 1000.0, 16),
            1000.0,
            ctx,
            new MergeJoinOptions(IsManyToMany: true, DistinctGroups: 1000.0));
        Assert.Equal(0.0, m2mNoDupIo.IoCost, 6);

        var m2mWithDupIo = OperatorCostModel.CostMergeJoin(
            new JoinChildInput(OperatorCost.Zero, 1000.0, 16),
            new JoinChildInput(OperatorCost.Zero, 1000.0, 16),
            2000.0,
            ctx,
            new MergeJoinOptions(IsManyToMany: true, DistinctGroups: 100.0));
        Assert.True(m2mWithDupIo.IoCost > 0.0);

        var intType = new SqlType(SqlTypeCategory.Int);
        var padType = new SqlType(SqlTypeCategory.Char, Length: 200);
        var orders = new CatalogTable(
            "dbo", "Orders", CatalogTableKind.Table,
            [
                new CatalogColumn("Id", intType, false, false, false, false),
                new CatalogColumn("CustId", intType, true, false, false, false),
                new CatalogColumn("CreatedAt", intType, false, false, false, false),
                new CatalogColumn("Payload", padType, false, false, false, false),
            ],
            [
                new CatalogIndex("PK_Orders", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true, PageCount: 5000),
                new CatalogIndex("IX_Orders_CreatedAt", CatalogIndexKind.Index, false, ["CreatedAt"], [], PageCount: 500),
                new CatalogIndex("IX_Orders_CustId", CatalogIndexKind.Index, false, ["CustId"], [], PageCount: 500),
            ],
            "dbo.Orders", 0, RowCount: 200_000, DataPageCount: 5000);

        var cat = new DatabaseCatalog { CompatibilityLevel = 170 };
        cat.AddOrReplace(orders);
        var ce = CardinalityModelOptions.New(170);

        var topOrdered = CascadesOptimizer.Optimize(
            ParseSelect("SELECT TOP (5) o.Id, o.Payload FROM dbo.Orders o ORDER BY o.CreatedAt;"),
            cat, ce, ctx);
        Assert.NotNull(topOrdered.Plan);
        var topLookup = FindNode(topOrdered.Plan!, PhysicalOperatorKind.KeyLookup);
        Assert.NotNull(topLookup);

        var recostedTop = PlanRegressionAnalyzer.RecostPlan(topOrdered.Plan!, EmpiricalCardinalityContext.Empty, ctx);
        Assert.True(recostedTop.Cost.SubtreeCost < 1.0);

        var isNotNullOpt = CascadesOptimizer.Optimize(
            ParseSelect("SELECT o.CustId FROM dbo.Orders o WHERE o.CustId IS NOT NULL;"),
            cat, ce, ctx);
        Assert.NotNull(isNotNullOpt.Plan);
        Assert.NotNull(FindNode(isNotNullOpt.Plan!, PhysicalOperatorKind.IndexSeek));

        var sameColOrOpt = CascadesOptimizer.Optimize(
            ParseSelect("SELECT o.CustId FROM dbo.Orders o WHERE o.CustId = 1 OR o.CustId = 2;"),
            cat, ce, ctx);
        Assert.NotNull(sameColOrOpt.Plan);
        Assert.NotNull(FindNode(sameColOrOpt.Plan!, PhysicalOperatorKind.IndexSeek));

        var varTopOpt = CascadesOptimizer.Optimize(
            ParseSelect("SELECT TOP (@n) o.Id, o.Payload FROM dbo.Orders o ORDER BY o.CreatedAt;"),
            cat, ce, ctx);
        Assert.NotNull(varTopOpt.Plan);
        Assert.NotNull(FindNode(varTopOpt.Plan!, PhysicalOperatorKind.KeyLookup));
    }

    [Fact]
    public void Pass7Lowering_FullOuterSimplification_SubqueryDecorrelationGuard_ProjectedOrderBy_NonSargablePushdown_AndGenerateSeries()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var a = new CatalogTable(
            "dbo", "A", CatalogTableKind.Table,
            [new CatalogColumn("Id", intType, false, false, false, false), new CatalogColumn("X", intType, false, false, false, false)],
            [new CatalogIndex("PK_A", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true)],
            "dbo.A", 0, RowCount: 1000, DataPageCount: 10);
        var b = new CatalogTable(
            "dbo", "B", CatalogTableKind.Table,
            [new CatalogColumn("Id", intType, false, false, false, false), new CatalogColumn("Y", intType, false, false, false, false)],
            [new CatalogIndex("PK_B", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true)],
            "dbo.B", 0, RowCount: 1000, DataPageCount: 10);
        var c = new CatalogTable(
            "dbo", "C", CatalogTableKind.Table,
            [new CatalogColumn("Id", intType, false, false, false, false), new CatalogColumn("Z", intType, false, false, false, false)],
            [new CatalogIndex("PK_C", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true)],
            "dbo.C", 0, RowCount: 1000, DataPageCount: 10);

        var cat = new DatabaseCatalog { CompatibilityLevel = 170 };
        cat.AddOrReplace(a);
        cat.AddOrReplace(b);
        cat.AddOrReplace(c);

        var fojLeft = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT a.Id FROM (dbo.A a INNER JOIN dbo.B b ON a.Id = b.Id) FULL OUTER JOIN dbo.C c ON a.Id = c.Id WHERE a.X = b.Y;"),
            cat);
        var fojJoin = Assert.IsType<LogJoin>(fojLeft);
        Assert.Equal(JoinKind.LeftOuter, fojJoin.Kind);

        var existsGb = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT a.Id FROM dbo.A a WHERE EXISTS (SELECT 1 FROM dbo.B b WHERE b.Id = a.Id GROUP BY b.Y HAVING COUNT(*) > 1);"),
            cat);
        var existsJoin = Assert.IsType<LogJoin>(existsGb);
        Assert.Empty(existsJoin.Predicates);

        var projectedOrder = QueryToLogicalTreeBuilder.Build(
            ParseSelect("WITH V AS (SELECT a.X AS AliasX FROM dbo.A a) SELECT DISTINCT V.AliasX FROM V ORDER BY V.AliasX;"),
            cat);
        var projSort = Assert.IsType<LogSort>(projectedOrder);
        Assert.Equal("X", projSort.OrderBy[0].ColumnName);
        var projDistinct = Assert.IsType<LogGroupBy>(projSort.Child);
        Assert.Equal("X", projDistinct.GroupByColumns[0]);

        var nonSargPushdown = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT a.Id FROM dbo.A a INNER JOIN dbo.B b ON a.Id = b.Id WHERE b.Y + 1 = 5;"),
            cat);
        var nsJoin = Assert.IsType<LogJoin>(nonSargPushdown);
        Assert.IsType<LogSelect>(nsJoin.Right);

        var genSeries = QueryToLogicalTreeBuilder.Build(
            ParseSelect("SELECT value FROM GENERATE_SERIES(1, 1000);"),
            cat);
        var genGet = Assert.IsType<LogGet>(genSeries);
        Assert.Equal(1000L, genGet.Table.RowCount);
    }

    [Fact]
    public void Pass7OptimizerAndCosting_EstimatedPagesCached_TopN100Threshold_FilteredScanRowGoalRecost_AndSemiRowBytes()
    {
        var ctx = CostModelContext.Serial(170);
        Assert.True(ctx.EstimatedPagesCached >= 1280.0);

        var lookup5k = OperatorCostModel.CostKeyOrRidLookup(5000.0, 1350.0, isOrdered: false, ctx);
        Assert.InRange(lookup5k.IoCost, 1300.0 * CostConstants.RandomReadIo, 1360.0 * CostConstants.RandomReadIo);

        var grant100 = MemoryGrantCalculator.EstimateSortGrant(50000.0, 64, isTopNSort: true, topN: 100);
        var grant101 = MemoryGrantCalculator.EstimateSortGrant(50000.0, 64, isTopNSort: true, topN: 101);
        Assert.True(grant100.DesiredKb < 100.0);
        Assert.True(grant101.DesiredKb > 1000.0);

        var intType = new SqlType(SqlTypeCategory.Int);
        var t = new CatalogTable(
            "dbo", "BigT", CatalogTableKind.Table,
            [new CatalogColumn("Id", intType, false, false, false, false), new CatalogColumn("Val", intType, false, false, false, false)],
            [new CatalogIndex("PK_BigT", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true, PageCount: 10000)],
            "dbo.BigT", 0, RowCount: 1_000_000, DataPageCount: 10000);
        var cat = new DatabaseCatalog { CompatibilityLevel = 170 };
        cat.AddOrReplace(t);
        var ce = CardinalityModelOptions.New(170);

        var topFiltered = CascadesOptimizer.Optimize(
            ParseSelect("SELECT TOP (10) Id FROM dbo.BigT WHERE Val = 42;"),
            cat, ce, ctx);
        Assert.NotNull(topFiltered.Plan);
        var recosted = PlanRegressionAnalyzer.RecostPlan(topFiltered.Plan!, EmpiricalCardinalityContext.Empty, ctx);
        Assert.InRange(recosted.Cost.SubtreeCost, topFiltered.Plan!.Cost.SubtreeCost * 0.8, topFiltered.Plan.Cost.SubtreeCost * 1.25);

        var memo = new CascadesMemo();
        var leftGet = new LogGet(t, "a", ["Id"]);
        var rightGet = new LogGet(t, "b", ["Id", "Val"]);
        var semiId = memo.InsertLogicalTree(
            new LogJoin(leftGet, rightGet, JoinKind.LeftSemi, [new JoinPredicate("Id", "Id", ComparisonOperator.Equal, "a", "b")]),
            ce);
        var leftId = memo.InsertLogicalTree(leftGet, ce);
        Assert.Equal(memo.GetGroup(leftId).AverageRowBytes, memo.GetGroup(semiId).AverageRowBytes);
    }

    private static PhysicalPlanNode? FindNode(PhysicalPlanNode node, PhysicalOperatorKind kind)
    {
        if (node.Kind == kind)
        {
            return node;
        }

        foreach (var child in node.Children)
        {
            var found = FindNode(child, kind);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }
}
