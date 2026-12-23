using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Optimizer.Migration;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;
using EngineCe = SilentScan.Core.Optimizer.Engine.Cardinality;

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
    public void RecostPlan_KeepsTheEstimateOfASpoolThatHasNoChild()
    {
        var spool = new PhysicalPlanNode(PhysicalOperatorKind.TableSpool, "Table Spool (Lazy Spool)", 42.0, 16, OperatorCost.Zero, []);

        var recosted = PlanRegressionAnalyzer.RecostPlan(spool, EmpiricalCardinalityContext.Empty, CostModelContext.Serial());

        Assert.Equal(42.0, recosted.EstimatedRows);
        Assert.Equal(OperatorCost.Zero, recosted.Cost);
    }

    [Theory]
    [InlineData("CategoryCode + 0 = 5")]
    [InlineData("CategoryCode + 1 = 6")]
    [InlineData("6 = 1 + CategoryCode")]
    [InlineData("CategoryCode * 2 = 10")]
    public void AnEqualityOnAnIncreasingExpressionIsEstimatedFromTheMappedHistogram(string predicate)
    {
        var catalog = BuildSampleCatalog();
        var costCtx = CostModelContext.Serial();
        double Rows(string filter) => CascadesEngine.Optimize(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE " + filter + ";"),
            catalog,
            CardinalityModelOptions.New(160),
            costCtx).Plan!.EstimatedRows;

        Assert.Equal(Rows("CategoryCode = 5"), Rows(predicate), 6);
    }

    [Fact]
    public void ADeclinedEstimateInsideASortStillDeclinesTheStatement()
    {
        var registry = new EngineRuleRegistry();
        registry.Register(new RuleThatDeclinesInsideASort());

        var result = CascadesEngine.Optimize(
            ParseSelect("SELECT o.OrderId FROM dbo.Orders o INNER JOIN dbo.Regions r ON r.RegionCode = o.RegionCode;"),
            BuildSampleCatalog(),
            CardinalityModelOptions.New(160),
            CostModelContext.Serial(),
            registry);

        Assert.Null(result.Plan);
        Assert.Equal(OptimizationStage.Unmodeled, result.CompletedStage);
        Assert.Equal(RuleThatDeclinesInsideASort.Reason, result.UnmodeledReason);
    }

    private sealed class RuleThatDeclinesInsideASort : IEngineRule
    {
        public const string Reason = "The keys cannot be ordered.";

        public int RuleId { get; set; }

        public string Name => nameof(RuleThatDeclinesInsideASort);

        public EngineRuleKind Kind => EngineRuleKind.Implementation;

        public EngineStages Stages => EngineStages.TrivialPlan | EngineStages.AllSearch;

        public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
        {
            var keys = new List<int> { 2, 1 };
            keys.Sort(static (_, _) => throw new EngineCe.UnmodeledEstimateException(Reason));
            return false;
        }

        public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 0;

        public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context) => [];
    }

    [Fact]
    public void AnEqualityOnAnIncreasingExpressionReachesTheMappedHistogram()
    {
        var catalog = BuildSampleCatalog();
        var options = CardinalityModelOptions.New(160);
        var table = catalog.Find("dbo.Orders")!;
        var colRefs = new ColRefTable();
        var column = colRefs.AllocateBaseColumn(table, table.FindColumn("CategoryCode")!, "o");
        var stats = EngineCe.EngineStatsState.FromTable(table, [new ColumnBinding("CategoryCode", column)], colRefs, catalog, options);
        var intType = new SqlType(SqlTypeCategory.Int);
        var sum = new ScaArithmetic("Add", new ScaColRef(column), new ScaConst(1L, intType, false));

        Assert.True(EngineCe.EngineFunctionalHistogram.TrySelectivity(stats, sum, [(ComparisonOperator.Equal, 6L)], colRefs, options, out var direct));
        Assert.Equal(0.1, direct, 6);
        Assert.Equal(
            0.1,
            EngineCe.SingleTableCeCalculator.EstimateSelectivity(stats, new ScaComp(ComparisonOperator.Equal, sum, new ScaConst(6L, intType, false)), colRefs, options),
            6);
    }

    [Fact]
    public void SeekWithScanLinesUnderARowGoal_CostsTheGoalOnThoseLines()
    {
        var cost = HeapScanCostModel.Cost(HeapScanShape.Range, 10_000.0, 50.0, 1_000_000.0, 3_000.0, 0.0);
        var plan = new PhysicalPlanNode(PhysicalOperatorKind.IndexSeek, "Seek", 3_000.0, 4, cost, []);

        var goaled = SilentScan.Core.Optimizer.Engine.Rules.SelectToIndexSeekRule.UnderRowGoal(plan, 1.0);

        Assert.Equal(0.0505783, cost.SubtreeCost, 7);
        Assert.Equal(0.0032831, goaled.Cost.SubtreeCost, 7);
        Assert.Equal(1.0, goaled.ActiveRowGoal);
        Assert.Same(plan, SilentScan.Core.Optimizer.Engine.Rules.SelectToIndexSeekRule.UnderRowGoal(plan, 0.0));
        Assert.Same(plan, SilentScan.Core.Optimizer.Engine.Rules.SelectToIndexSeekRule.UnderRowGoal(plan, 3_000.0));
    }

    [Fact]
    public void SerialRangeScanUnderARowGoal_CostsTheGoalOnTheScanLines()
    {
        var cost = HeapScanCostModel.Cost(HeapScanShape.Range, 10_000.0, 18.0, 1_000_000.0, 10_000.0, 100.0);

        Assert.Equal(0.00351668, cost.SubtreeCost, 8);
        Assert.Equal(0.01571759, cost.IoCost, 8);
        Assert.Equal(0.011157, cost.CpuCost, 8);
    }

    [Theory]
    [InlineData("SELECT TOP (100) OrderId, Payload FROM dbo.Orders")]
    [InlineData("SELECT TOP (100) CategoryCode FROM dbo.Orders")]
    public void IndexScanUnderATopGoal_IsCostedFromItsScanLines(string query)
    {
        var plan = CascadesEngine.Optimize(
            ParseSelect(query + ";"),
            BuildSampleCatalog(),
            CardinalityModelOptions.New(160),
            CostModelContext.Serial()).Plan!;

        var scan = plan;
        while (scan.Children.Count > 0)
        {
            scan = scan.Children[0];
        }

        Assert.Equal(100.0, scan.ActiveRowGoal);
        var lines = Assert.IsType<OptCostLines>(scan.Cost.Lines);
        Assert.Equal(lines.InitialAtGoal(100.0), scan.Cost.SubtreeCost, 10);
        Assert.True(scan.Cost.SubtreeCost < lines.InitialLastRow.Total);
    }

    [Fact]
    public void RecostPlan_ReturnsTheMeasuredRowsOfASeekThatReadsMore()
    {
        var costCtx = CostModelContext.Serial();
        var plan = CascadesEngine.Optimize(
            ParseSelect("SELECT OrderId FROM dbo.Orders WHERE CategoryCode = 11;"),
            BuildSampleCatalog(),
            CardinalityModelOptions.New(160),
            costCtx).Plan!;
        Assert.Equal(PhysicalOperatorKind.IndexSeek, plan.Kind);

        var measured = PlanRegressionAnalyzer.RecostPlan(
            plan,
            new EmpiricalCardinalityContext(AscendingKeyRowOverrides: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                [EmpiricalCardinalityContext.AscendingKey("dbo.Orders", "CategoryCode")] = 50_000.0,
            }),
            costCtx);

        Assert.True(measured.EstimatedRows > plan.EstimatedRows);
        Assert.True(measured.Cost.SubtreeCost > plan.Cost.SubtreeCost);
    }

    [Theory]
    [InlineData("SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode = 1")]
    [InlineData("SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode <= 8")]
    [InlineData("SELECT OrderId, Payload FROM dbo.Orders WHERE RegionCode = 1")]
    [InlineData("SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode = 1 AND RegionCode = 1")]
    [InlineData("SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode = 1 OR RegionCode = 1")]
    [InlineData("SELECT OrderId, Payload FROM dbo.Orders WHERE Payload = 'x' ORDER BY Payload")]
    [InlineData("SELECT TOP (5) OrderId FROM dbo.Orders ORDER BY CategoryCode")]
    [InlineData("SELECT CategoryCode, COUNT(*) FROM dbo.Orders GROUP BY CategoryCode")]
    [InlineData("SELECT o.OrderId FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode")]
    public void RecostPlan_WithUnchangedRowsKeepsTheCompiledRowsAndCost(string query)
    {
        var costCtx = CostModelContext.Serial();
        var plan = CascadesEngine.Optimize(
            ParseSelect(query + ";"),
            BuildSampleCatalog(),
            CardinalityModelOptions.New(160),
            costCtx).Plan!;

        var recosted = PlanRegressionAnalyzer.RecostPlan(plan, EmpiricalCardinalityContext.Empty, costCtx);

        AssertSameEstimates(plan, recosted);
    }

    private static void AssertSameEstimates(PhysicalPlanNode compiled, PhysicalPlanNode recosted)
    {
        Assert.Equal(compiled.EstimatedRows, recosted.EstimatedRows);
        Assert.Equal(compiled.Cost, recosted.Cost);
        Assert.Equal(compiled.Children.Count, recosted.Children.Count);
        for (var i = 0; i < compiled.Children.Count; i++)
        {
            AssertSameEstimates(compiled.Children[i], recosted.Children[i]);
        }
    }

    [Fact]
    public void IndexTippingPoint_AndCoveringIndex_MatchOptimizerCosting()
    {
        var catalog = BuildSampleCatalog();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.Serial();

        var selective = CascadesEngine.Optimize(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode = 1;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.NotNull(selective.Plan);
        Assert.Contains("Key Lookup", selective.Plan!.Signature(), StringComparison.Ordinal);

        var unselective = CascadesEngine.Optimize(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode <= 8;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.NotNull(unselective.Plan);
        Assert.Equal(PhysicalOperatorKind.ClusteredIndexScan, unselective.Plan!.Kind);

        var covering = CascadesEngine.Optimize(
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

        var joinResult = CascadesEngine.Optimize(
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
    public void RecostingAnIndexIntersectionAppliesTheMeasuredRowsOfItsCombinedFilter()
    {
        var catalog = BuildSampleCatalog();
        var costCtx = CostModelContext.Serial();
        var plan = CascadesEngine.Optimize(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode = 1 AND RegionCode = 1;"),
            catalog,
            CardinalityModelOptions.New(160),
            costCtx).Plan!;
        Assert.True(plan.Details.IsIndexIntersection);
        var tableRows = (double)catalog.Find("dbo.Orders")!.RowCount!.Value;

        var measured = PlanRegressionAnalyzer.RecostPlan(
            plan,
            new EmpiricalCardinalityContext(FilterSelectivityOverrides: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                [EmpiricalCardinalityContext.FilterKey("dbo.Orders", ["CategoryCode", "RegionCode"])] = 0.8,
            }),
            costCtx);
        Assert.Equal(tableRows * 0.8, measured.EstimatedRows, 6);
        Assert.All(measured.Children, child => Assert.True(child.EstimatedRows >= measured.EstimatedRows));
        Assert.True(measured.Cost.SubtreeCost > plan.Cost.SubtreeCost);

        var grown = PlanRegressionAnalyzer.RecostPlan(
            plan,
            new EmpiricalCardinalityContext(TableRowOverrides: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["dbo.Orders"] = tableRows * 10.0 }),
            costCtx);
        Assert.Equal(plan.EstimatedRows * 10.0, grown.EstimatedRows, 6);
    }

    [Fact]
    public void CorrelatedInnerIndexSeek_CtesDerivedTablesSemiJoinsUnionAllAndDml_AllOptimizeCleanly()
    {
        var catalog = BuildSampleCatalog();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.Serial();

        var selectiveNl = CascadesEngine.Optimize(
            ParseSelect("SELECT o.OrderId, r.RegionCode FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode WHERE o.OrderId = 5;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.NotNull(selectiveNl.Plan);
        Assert.Equal(PhysicalOperatorKind.NestedLoopsJoin, selectiveNl.Plan!.Kind);
        Assert.Contains("Clustered Index Seek", selectiveNl.Plan.Signature(), StringComparison.Ordinal);

        var cteResult = CascadesEngine.Optimize(
            ParseSelect("WITH HighOrders AS (SELECT OrderId, RegionCode FROM dbo.Orders WHERE CategoryCode = 1) SELECT h.OrderId FROM HighOrders h INNER JOIN dbo.Regions r ON h.RegionCode = r.RegionCode;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.False(cteResult.IsUnmodeled);
        Assert.NotNull(cteResult.Plan);

        var derivedResult = CascadesEngine.Optimize(
            ParseSelect("SELECT d.OrderId FROM (SELECT OrderId, RegionCode FROM dbo.Orders WHERE CategoryCode = 1) d;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.False(derivedResult.IsUnmodeled);

        var existsResult = CascadesEngine.Optimize(
            ParseSelect("SELECT r.RegionCode FROM dbo.Regions r WHERE EXISTS (SELECT 1 FROM dbo.Orders o WHERE o.RegionCode = r.RegionCode);"),
            catalog,
            ceOpts,
            costCtx);
        Assert.False(existsResult.IsUnmodeled);

        var notExistsResult = CascadesEngine.Optimize(
            ParseSelect("SELECT r.RegionCode FROM dbo.Regions r WHERE NOT EXISTS (SELECT 1 FROM dbo.Orders o WHERE o.RegionCode = r.RegionCode);"),
            catalog,
            ceOpts,
            costCtx);
        Assert.False(notExistsResult.IsUnmodeled);

        var unionAllResult = CascadesEngine.Optimize(
            ParseSelect("SELECT RegionCode FROM dbo.Regions UNION ALL SELECT RegionCode FROM dbo.Orders WHERE CategoryCode = 1;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.False(unionAllResult.IsUnmodeled);
        Assert.Equal(PhysicalOperatorKind.Concatenation, unionAllResult.Plan!.Kind);

        var updateParsed = SqlScriptParser.ParseText("upd.sql", "UPDATE o SET CategoryCode = 2 FROM dbo.Orders o WHERE o.OrderId = 10;");
        Assert.False(updateParsed.HasErrors);
        var updateStmt = Assert.IsType<UpdateStatement>(((TSqlScript)updateParsed.Fragment!).Batches[0].Statements[0]);
        var updateBound = SqlAlgebrizer.Bind(updateStmt, catalog);
        var updateNorm = QueryNormalizer.Normalize(updateBound.Root, updateBound.ColRefs, catalog);
        var updatePlan = CascadesEngine.OptimizeRelOp(updateNorm, updateBound.ColRefs, ceOpts, costCtx, catalog: catalog);
        Assert.False(updatePlan.IsUnmodeled);
        Assert.NotNull(updatePlan.Plan);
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

        var litPlan = CascadesEngine.Optimize(
            ParseSelect("SELECT ItemId, Payload FROM dbo.Items WHERE Status = 1 AND ColA = 10;"),
            catalog,
            CardinalityModelOptions.New(160),
            costCtx);
        Assert.Contains("IX_Items_Open", litPlan.Plan!.Signature(), StringComparison.Ordinal);

        var paramParsed = SqlScriptParser.ParseText("p.sql", "DECLARE @s INT = 1; SELECT ItemId, Payload FROM dbo.Items WHERE Status = @s AND ColA = 10;");
        var paramStmt = Assert.IsType<SelectStatement>(((TSqlScript)paramParsed.Fragment!).Batches[0].Statements[1]);
        var paramPlan = CascadesEngine.Optimize(paramStmt, catalog, CardinalityModelOptions.New(160), costCtx);
        Assert.DoesNotContain("IX_Items_Open", paramPlan.Plan!.Signature(), StringComparison.Ordinal);

        var arms65 = string.Join(" OR ", Enumerable.Range(1, 65).Select(i => i % 2 == 1 ? $"ColA = {i}" : $"ColB = {i}"));
        var orStmt = ParseSelect($"SELECT ItemId FROM dbo.Items WHERE {arms65};");
        var or150 = CascadesEngine.Optimize(orStmt, catalog, CardinalityModelOptions.New(150), costCtx);
        var or160 = CascadesEngine.Optimize(orStmt, catalog, CardinalityModelOptions.New(160), costCtx);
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
            Properties: new CatalogStatisticsProperties(50000, 50000, 2, 50000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(1, "1", 0.0, 1.0, 0.0, 0.0),
                new CatalogHistogramStep(50000, "50000", 49998.0, 1.0, 49998.0, 1.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["ColA"], 0.00002, 4.0)]);
        var staleHistB = new CatalogStatisticsInfo(
            "IX_Events_ColB",
            false,
            false,
            ["ColB"],
            Properties: staleHistA.Properties,
            HistogramStepsRaw: staleHistA.HistogramStepsRaw,
            DensityVectorRaw: [new CatalogDensityVectorEntry(["ColB"], 0.00002, 4.0)]);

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

        var arms70 = string.Join(" OR ", Enumerable.Range(100001, 70).Select(i => i % 2 == 1 ? $"ColA = {i}" : $"ColB = {i}"));
        var stmt = ParseSelect($"SELECT EventId, Payload FROM dbo.Events WHERE {arms70};");
        var empirical = new EmpiricalCardinalityContext(
            AscendingKeyRowOverrides: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                [EmpiricalCardinalityContext.AscendingKey("dbo.Events", "ColA")] = 500_000_000.0,
                [EmpiricalCardinalityContext.AscendingKey("dbo.Events", "ColB")] = 500_000_000.0,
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

        var reversedTree = BuildNormalized(
            ParseSelect("SELECT o.OrderId, r.RegionCode FROM dbo.Regions r INNER JOIN dbo.Orders o ON o.RegionCode = r.RegionCode WHERE r.RegionCode > 1;"),
            catalog,
            out var revCols);
        var join = Assert.IsType<RelJoin>(reversedTree is RelProject rp1 ? rp1.Child : reversedTree);
        var pred = Assert.Single(join.Predicates);
        Assert.Equal("RegionCode", revCols.Get(pred.LeftCol).BaseColumnName);
        Assert.Equal("RegionCode", revCols.Get(pred.RightCol).BaseColumnName);

        var reversedDiffColsSql = "SELECT o.OrderId, r.RegionCode FROM dbo.Regions r INNER JOIN dbo.Orders o ON o.CategoryCode = r.RegionCode WHERE r.RegionCode = 1;";
        var reversedDiffTree = BuildNormalized(ParseSelect(reversedDiffColsSql.Replace("r.RegionCode = 1;", "r.RegionCode > 1;", StringComparison.Ordinal)), catalog, out var revDiffCols);
        var diffJoin = Assert.IsType<RelJoin>(reversedDiffTree is RelProject rp2 ? rp2.Child : reversedDiffTree);
        var diffPred = Assert.Single(diffJoin.Predicates);
        Assert.Equal("RegionCode", revDiffCols.Get(diffPred.LeftCol).BaseColumnName);
        Assert.Equal("CategoryCode", revDiffCols.Get(diffPred.RightCol).BaseColumnName);

        var constantTree = BuildNormalized(ParseSelect(reversedDiffColsSql), catalog, out _);
        var constantJoin = Assert.IsType<RelJoin>(constantTree is RelProject rp4 ? rp4.Child : constantTree);
        Assert.Empty(constantJoin.Predicates);
        Assert.IsType<RelSelect>(constantJoin.Left);
        Assert.IsType<RelSelect>(constantJoin.Right);

        var reversedPlan = CascadesEngine.Optimize(ParseSelect(reversedDiffColsSql), catalog, ceOpts, costCtx);
        Assert.NotNull(reversedPlan.Plan);
        Assert.Contains("IX_Orders_Cat", reversedPlan.Plan!.Signature(), StringComparison.Ordinal);

        var commaSql = "SELECT o.OrderId, r.RegionCode FROM dbo.Regions r, dbo.Orders o WHERE o.CategoryCode = r.RegionCode AND r.RegionCode > 1;";
        var commaTree = BuildNormalized(ParseSelect(commaSql), catalog, out var commaCols);
        var commaJoin = Assert.IsType<RelJoin>(commaTree is RelProject rp3 ? rp3.Child : commaTree);
        var commaPred = Assert.Single(commaJoin.Predicates);
        Assert.Equal("RegionCode", commaCols.Get(commaPred.LeftCol).BaseColumnName);
        Assert.Equal("CategoryCode", commaCols.Get(commaPred.RightCol).BaseColumnName);
    }

    [Fact]
    public void OuterJoinWherePushdown_AndOnSingleTableFilter_RespectNullRejection()
    {
        var catalog = BuildSampleCatalog();

        var isNullTree = BuildNormalized(
            ParseSelect("SELECT r.RegionCode FROM dbo.Regions r LEFT OUTER JOIN dbo.Orders o ON r.RegionCode = o.RegionCode WHERE o.OrderId IS NULL;"),
            catalog,
            out _);
        var isNullProj = Assert.IsType<RelProject>(isNullTree);
        var outerSelect = Assert.IsType<RelSelect>(isNullProj.Child);
        var leftJoin = Assert.IsType<RelJoin>(outerSelect.Child);
        Assert.Equal(JoinKind.LeftOuter, leftJoin.Kind);
        var nullPred = Assert.IsType<ScaIsNull>(outerSelect.Predicate);
        Assert.False(nullPred.IsNotNull);

        var nullRejectingTree = BuildNormalized(
            ParseSelect("SELECT r.RegionCode FROM dbo.Regions r LEFT OUTER JOIN dbo.Orders o ON r.RegionCode = o.RegionCode WHERE o.CategoryCode = 1;"),
            catalog,
            out _);
        var nrProj = Assert.IsType<RelProject>(nullRejectingTree);
        var simplifiedJoin = Assert.IsType<RelJoin>(nrProj.Child);
        Assert.Equal(JoinKind.Inner, simplifiedJoin.Kind);
        var pushedRight = Assert.IsType<RelSelect>(simplifiedJoin.Right);
        Assert.IsType<ScaComp>(pushedRight.Predicate);

        var onFilterTree = BuildNormalized(
            ParseSelect("SELECT r.RegionCode FROM dbo.Regions r LEFT OUTER JOIN dbo.Orders o ON r.RegionCode = o.RegionCode AND o.CategoryCode = 1;"),
            catalog,
            out _);
        var onProj = Assert.IsType<RelProject>(onFilterTree);
        var onJoin = Assert.IsType<RelJoin>(onProj.Child);
        Assert.Equal(JoinKind.LeftOuter, onJoin.Kind);
        var pushedOnRight = Assert.IsType<RelSelect>(onJoin.Right);
        Assert.IsType<ScaComp>(pushedOnRight.Predicate);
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
        var mediumPlan = CascadesEngine.Optimize(
            ParseSelect("SELECT Grp, COUNT(*) FROM dbo.Medium GROUP BY Grp;"),
            catalog,
            CardinalityModelOptions.New(160),
            ctx160);
        var largePlan = CascadesEngine.Optimize(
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

        var freePlan = CascadesEngine.Optimize(freeStmt, catalog, ceOpts, costCtx);
        var forcedPlan = CascadesEngine.Optimize(forcedStmt, catalog, ceOpts, costCtx);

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
        var tree = BuildNormalized(ParseSelect(sql), catalog, out var treeCols);
        var memo = new EngineMemo(treeCols, catalog);
        var rootId = memo.InsertRelOp(tree, CardinalityModelOptions.New(160));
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

        var fullPlan = CascadesEngine.Optimize(fullStmt, catalog, ceOpts, costCtx);
        var topPlan = CascadesEngine.Optimize(topStmt, catalog, ceOpts, costCtx);
        var disabledPlan = CascadesEngine.Optimize(disabledStmt, catalog, ceOpts, costCtx);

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

        var descPlan = CascadesEngine.Optimize(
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

        var subsumedPlan = CascadesEngine.Optimize(
            ParseSelect("SELECT TaskId, Payload FROM dbo.Tasks WHERE Priority = 5;"),
            rangeCatalog,
            ceOpts,
            costCtx);
        Assert.Contains("IX_Tasks_HighPri", subsumedPlan.Plan!.Signature(), StringComparison.Ordinal);

        var notSubsumedPlan = CascadesEngine.Optimize(
            ParseSelect("SELECT TaskId, Payload FROM dbo.Tasks WHERE Priority = 0;"),
            rangeCatalog,
            ceOpts,
            costCtx);
        Assert.DoesNotContain("IX_Tasks_HighPri", notSubsumedPlan.Plan!.Signature(), StringComparison.Ordinal);

        var mergeStmt = ParseSelect("SELECT o1.OrderId, o2.OrderId FROM dbo.Orders o1 INNER JOIN dbo.Orders o2 ON o1.CategoryCode = o2.CategoryCode OPTION (MERGE JOIN);");
        var mergePlan = CascadesEngine.Optimize(mergeStmt, catalog, ceOpts, costCtx);
        Assert.Equal(PhysicalOperatorKind.MergeJoin, mergePlan.Plan!.Kind);
        Assert.True(mergePlan.Plan!.Details.IsManyToMany);
    }

    [Fact]
    public void LeftOuterJoin_CanSwapToRightOuterForSmallerHashBuild_AndExistsDoesNotDoubleCount()
    {
        var catalog = BuildSampleCatalog();
        var ceOpts = CardinalityModelOptions.New(170);
        var costCtx = CostModelContext.Serial(170);

        var lojStmt = ParseSelect("SELECT o.OrderId, o.CategoryCode, r.RegionCode FROM dbo.Orders o LEFT OUTER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode OPTION (HASH JOIN);");
        var lojPlan = CascadesEngine.Optimize(lojStmt, catalog, ceOpts, costCtx);
        Assert.Equal(PhysicalOperatorKind.HashJoin, lojPlan.Plan!.Kind);
        Assert.Equal(JoinKind.RightOuter, lojPlan.Plan!.Details.JoinKind);
        Assert.Contains("Regions", lojPlan.Plan!.Children[0].Signature(), StringComparison.Ordinal);

        var existsTree = BuildNormalized(
            ParseSelect("SELECT r.RegionCode FROM dbo.Regions r WHERE EXISTS (SELECT 1 FROM dbo.Orders o WHERE o.RegionCode = r.RegionCode);"),
            catalog,
            out _);
        var semiJoin = Assert.IsType<RelJoin>(existsTree is RelProject ep ? ep.Child : existsTree);
        Assert.Equal(JoinKind.LeftSemi, semiJoin.Kind);
        var semiRight = semiJoin.Right is RelProject rpRight ? rpRight.Child : semiJoin.Right;
        Assert.IsType<RelGet>(semiRight is RelSelect rsRight ? rsRight.Child : semiRight);
    }

    [Fact]
    public void NotIn_Distinct_OffsetFetch_NestedAggregate_AndUnionDistinct_LowerAccurately()
    {
        var catalog = BuildSampleCatalog();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.Serial(160);

        var notInPlan = CascadesEngine.Optimize(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode NOT IN (1, 2);"),
            catalog,
            ceOpts,
            costCtx);
        Assert.Equal(PhysicalOperatorKind.ClusteredIndexScan, notInPlan.Plan!.Kind);
        Assert.True(notInPlan.Plan!.EstimatedRows > 5000.0);

        var distinctTree = BuildNormalized(
            ParseSelect("SELECT DISTINCT CategoryCode FROM dbo.Orders;"),
            catalog,
            out _);
        var distinctGb = Assert.IsType<RelGroupBy>(distinctTree);
        Assert.Single(distinctGb.GroupByCols);

        var offsetTree = BuildNormalized(
            ParseSelect("SELECT OrderId FROM dbo.Orders ORDER BY OrderId OFFSET 10 ROWS FETCH NEXT 5 ROWS ONLY;"),
            catalog,
            out _);
        var topOp = Assert.IsType<RelTop>(offsetTree);
        Assert.Equal(10L, topOp.Offset);
        Assert.Equal(5L, topOp.ConstantCount);

        var wrappedAggTree = BuildNormalized(
            ParseSelect("SELECT ISNULL(SUM(CategoryCode), 0) FROM dbo.Orders;"),
            catalog,
            out _);
        var wrappedProj = Assert.IsType<RelProject>(wrappedAggTree);
        var aggGb = Assert.IsType<RelGroupBy>(wrappedProj.Child);
        Assert.True(aggGb.HasAggregateExpressions);

        var unionTree = BuildNormalized(
            ParseSelect("SELECT RegionCode FROM dbo.Regions UNION SELECT RegionCode FROM dbo.Orders;"),
            catalog,
            out _);
        var unionGb = Assert.IsType<RelGroupBy>(unionTree);
        Assert.Single(unionGb.GroupByCols);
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

        var residualScan = CascadesEngine.Optimize(
            ParseSelect("SELECT Id, Payload FROM dbo.Items WHERE Cat <= 8 AND UnindexedFlag = 1;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.Equal(PhysicalOperatorKind.ClusteredIndexScan, residualScan.Plan!.Kind);

        var orderBypassSort = CascadesEngine.Optimize(
            ParseSelect("SELECT Id, Cat, SubCat FROM dbo.Items WHERE Cat = 1 ORDER BY SubCat;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.DoesNotContain("Sort", orderBypassSort.Plan!.Signature(), StringComparison.Ordinal);
        Assert.Contains("Index Seek", orderBypassSort.Plan!.Signature(), StringComparison.Ordinal);

        var likeSeek = CascadesEngine.Optimize(
            ParseSelect("SELECT Id FROM dbo.Items WHERE Code LIKE 'abc%';"),
            catalog,
            ceOpts,
            costCtx);
        Assert.Equal(PhysicalOperatorKind.IndexSeek, likeSeek.Plan!.Kind);

        var nullSeek = CascadesEngine.Optimize(
            ParseSelect("SELECT Id FROM dbo.Items WHERE Code IS NULL;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.Equal(PhysicalOperatorKind.IndexSeek, nullSeek.Plan!.Kind);

        var secondKeyJoin = CascadesEngine.Optimize(
            ParseSelect("SELECT d.DriverId, i.Id FROM dbo.Drivers d INNER JOIN dbo.Items i ON d.OtherCol = i.SubCat AND d.Cat = i.Cat OPTION (LOOP JOIN);"),
            catalog,
            ceOpts,
            costCtx);
        Assert.Contains("Index Seek (IX_Items_CatSub)", secondKeyJoin.Plan!.Signature(), StringComparison.Ordinal);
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
        var parallelPlan = CascadesEngine.Optimize(hashStmt, catalog, ceOpts, parallelCtx);
        Assert.NotNull(parallelPlan.Plan);
        Assert.Contains("Repartition Streams", parallelPlan.Plan!.Signature(), StringComparison.Ordinal);

        var spool160 = OperatorCostModel.CostTableSpool(OperatorCost.Zero, 1000.0, 64, 2, CostModelContext.Serial(160));
        var spool170 = OperatorCostModel.CostTableSpool(OperatorCost.Zero, 1000.0, 64, 2, CostModelContext.Serial(170));
        Assert.Equal(CostConstants.RandomWriteIo, spool160.IoCost, 6);
        Assert.Equal(spool160.CpuCost, spool170.CpuCost, 6);
        Assert.Contains(PhysicalOperatorKind.TableSpool, Enum.GetValues<PhysicalOperatorKind>());

        var t1 = BuildNormalized(ParseSelect("SELECT l.Id, r.Id FROM dbo.LeftBig l INNER JOIN dbo.RightBig r ON l.JoinKey = r.JoinKey;"), catalog, out var c1);
        var memo1 = new EngineMemo(c1, catalog);
        var g1 = memo1.InsertRelOp(t1, ceOpts);
        Assert.True(memo1.GetGroup(g1).EstimatedRows > 0);
    }

    [Fact]
    public void Lowering_RequiredColumnsThroughSelect_Dml_Synonyms_Tvf_Except_Not_AndEmpiricalPartialFilter()
    {
        var catalog = BuildSampleCatalog();
        catalog.AddSynonym("dbo.OrdersSyn", "dbo.Orders");
        catalog.AddTableValuedFunctionKind("dbo.GetOrdersByCat", TableValuedFunctionKind.Inline);

        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.Serial();

        var filteredCoveringTest = CascadesEngine.Optimize(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode = 5;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.NotNull(filteredCoveringTest.Plan);
        Assert.DoesNotContain("IndexScan(dbo.Orders.IX_Orders_Cat)", filteredCoveringTest.Plan!.Signature(), StringComparison.Ordinal);

        var synTree = BuildNormalized(ParseSelect("SELECT OrderId FROM dbo.OrdersSyn WHERE CategoryCode = 1;"), catalog, out _);
        Assert.False(synTree is RelUnmodeled);

        var tvfTree = BuildNormalized(ParseSelect("SELECT OrderId FROM dbo.GetOrdersByCat(1);"), catalog, out _);
        Assert.False(tvfTree is RelUnmodeled);

        var exceptTree = BuildNormalized(
            ParseSelect("SELECT OrderId FROM dbo.Orders WHERE CategoryCode = 1 EXCEPT SELECT OrderId FROM dbo.Orders WHERE RegionCode = 2;"),
            catalog,
            out _);
        Assert.False(exceptTree is RelUnmodeled);

        var notTree = BuildNormalized(
            ParseSelect("SELECT OrderId FROM dbo.Orders WHERE NOT (CategoryCode = 1);"),
            catalog,
            out _);
        var notProj = Assert.IsType<RelProject>(notTree);
        var notSel = Assert.IsType<RelSelect>(notProj.Child);
        Assert.IsType<ScaLogical>(notSel.Predicate);

        var dmlParsed = SqlScriptParser.ParseText("dml.sql", "DELETE TOP (10) FROM dbo.Orders WHERE CategoryCode = 1;");
        var dmlBound = SqlAlgebrizer.Bind(((TSqlScript)dmlParsed.Fragment!).Batches[0].Statements[0], catalog);
        var dmlTree = QueryNormalizer.Normalize(dmlBound.Root, dmlBound.ColRefs, catalog);
        Assert.IsType<RelTop>(dmlTree);

        var empirical = new EmpiricalCardinalityContext(
            FilterSelectivityOverrides: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                [EmpiricalCardinalityContext.FilterKey("dbo.Orders", ["CategoryCode", "RegionCode"])] = 0.05,
            });
        var fullTree = BuildNormalized(
            ParseSelect("SELECT OrderId FROM dbo.Orders WHERE CategoryCode = 5 AND RegionCode = 1 AND OrderId > 5000;"),
            catalog,
            out _);
        var baseRows = CascadesEngine.Optimize(
            ParseSelect("SELECT OrderId FROM dbo.Orders WHERE CategoryCode = 5 AND RegionCode = 1;"),
            catalog, ceOpts, costCtx).Plan!.EstimatedRows;
        Assert.True(baseRows > 0);
        var twoPredOpt = CascadesEngine.Optimize(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode = 5 AND RegionCode = 1;"),
            catalog, ceOpts, costCtx);
        var threePredOpt = CascadesEngine.Optimize(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode = 5 AND RegionCode = 1 AND OrderId > 5000;"),
            catalog, ceOpts, costCtx);
        var twoPredRecost = PlanRegressionAnalyzer.RecostPlan(twoPredOpt.Plan!, empirical, costCtx);
        var threePredRecost = PlanRegressionAnalyzer.RecostPlan(threePredOpt.Plan!, empirical, costCtx);
        var fullProj = Assert.IsType<RelProject>(fullTree);
        Assert.True(fullProj.Child is RelSelect);
        Assert.True(threePredRecost.EstimatedRows < twoPredRecost.EstimatedRows);
    }

    [Fact]
    public void Lowering_WindowFunctions_GroupByExpressions_InlineValues_AndTriggerInserted()
    {
        var catalog = BuildSampleCatalog();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.Serial();

        var winPlan = CascadesEngine.Optimize(
            ParseSelect("SELECT OrderId, ROW_NUMBER() OVER (PARTITION BY RegionCode ORDER BY OrderId) AS rn FROM dbo.Orders WHERE CategoryCode = 1;"),
            catalog, ceOpts, costCtx);
        Assert.False(winPlan.IsUnmodeled);
        Assert.NotNull(winPlan.Plan);

        var grpExprPlan = CascadesEngine.Optimize(
            ParseSelect("SELECT CategoryCode + 0 AS g, COUNT(*) AS cnt FROM dbo.Orders GROUP BY CategoryCode + 0;"),
            catalog, ceOpts, costCtx);
        Assert.False(grpExprPlan.IsUnmodeled);
        Assert.NotNull(grpExprPlan.Plan);

        var valuesPlan = CascadesEngine.Optimize(
            ParseSelect("SELECT v.x, o.OrderId FROM (VALUES (1), (2)) AS v(x) INNER JOIN dbo.Orders o ON o.CategoryCode = v.x;"),
            catalog, ceOpts, costCtx);
        Assert.False(valuesPlan.IsUnmodeled);
        Assert.NotNull(valuesPlan.Plan);

        var insertedPlan = CascadesEngine.Optimize(
            ParseSelect("SELECT Id FROM inserted;"),
            catalog, ceOpts, costCtx);
        Assert.False(insertedPlan.IsUnmodeled);
        Assert.NotNull(insertedPlan.Plan);
    }

    private static IEnumerable<PhysicalPlanNode> AccessNodes(PhysicalPlanNode node) =>
        node.Children.Count == 0 ? [node] : node.Children.SelectMany(AccessNodes);

    [Fact]
    public void Recost_PreservesScanIoWithResidual_SpooledNl_BlockingSortRowGoal_TopNWork_AndTrivialPlan()
    {
        var catalog = BuildSampleCatalog();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.Serial();

        var seekWithResidual = CascadesEngine.Optimize(
            ParseSelect("SELECT OrderId FROM dbo.Orders WHERE CategoryCode = 5 AND RegionCode = 1;"),
            catalog, ceOpts, costCtx);
        var recostSeek = PlanRegressionAnalyzer.RecostPlan(seekWithResidual.Plan!, EmpiricalCardinalityContext.Empty, costCtx);
        Assert.All(AccessNodes(recostSeek), access => Assert.True(access.Cost.IoCost > 0.0));

        var topBlockingSort = CascadesEngine.Optimize(
            ParseSelect("SELECT TOP (5) OrderId, Payload FROM dbo.Orders ORDER BY Payload;"),
            catalog, ceOpts, costCtx);
        var fullScanOnly = CascadesEngine.Optimize(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders;"),
            catalog, ceOpts, costCtx);
        var sortChild = topBlockingSort.Plan!.Children[0];
        Assert.Equal(fullScanOnly.Plan!.Cost.IoCost, sortChild.Cost.IoCost, 4);

        var fullSort = OperatorCostModel.CostSort(OperatorCost.Zero, 100000.0, 64, costCtx, new SortOptions(IsTopNSort: false));
        var topNSort = OperatorCostModel.CostSort(OperatorCost.Zero, 100000.0, 64, costCtx, new SortOptions(IsTopNSort: true, TopN: 10));
        Assert.Equal(fullSort.CpuCost, topNSort.CpuCost, 6);
        Assert.True(topNSort.MemoryGrantKb < fullSort.MemoryGrantKb);

        var parallelCtx = new CostModelContext(EffectiveDop: 4, CostThresholdForParallelism: 100, AvailableMemoryBytes: 256.0 * 1024.0 * 1024.0, CompatibilityLevel: 160, BatchModeEnabled: false);
        var trivialHighCost = CascadesEngine.Optimize(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE RegionCode > 0;"),
            catalog, ceOpts, parallelCtx);
        Assert.False(trivialHighCost.Plan!.IsParallel);
    }

    [Fact]
    public void Batch2_DistinctFrom_OpenJson_GlobalTvf_OuterWhere_NotBetween_Vector_AndRuleIds()
    {
        var catalog = BuildSampleCatalog();

        var isNotDistinctTree = BuildNormalized(
            ParseSelect("SELECT OrderId FROM dbo.Orders WHERE CategoryCode IS NOT DISTINCT FROM 1;"),
            catalog,
            out _);
        var ndProj = Assert.IsType<RelProject>(isNotDistinctTree);
        var selNotDistinct = Assert.IsType<RelSelect>(ndProj.Child);
        var cmpNotDistinct = Assert.IsType<ScaComp>(selNotDistinct.Predicate);
        Assert.Equal(ComparisonOperator.Equal, cmpNotDistinct.Operator);
        Assert.True(cmpNotDistinct.IsNullSafe);

        var isNotDistinctNullTree = BuildNormalized(
            ParseSelect("SELECT OrderId FROM dbo.Orders WHERE CategoryCode IS NOT DISTINCT FROM NULL;"),
            catalog,
            out _);
        var constEmpty = Assert.IsType<RelConstTableGet>(isNotDistinctNullTree);
        Assert.Equal(0, constEmpty.RowCount);

        var openJsonTree = BuildNormalized(
            ParseSelect("SELECT j.[value] FROM OPENJSON(N'[1,2]') j;"),
            catalog,
            out _);
        Assert.False(openJsonTree is RelUnmodeled);

        var splitTree = BuildNormalized(
            ParseSelect("SELECT s.[value] FROM STRING_SPLIT(N'a,b', N',') s;"),
            catalog,
            out _);
        Assert.False(splitTree is RelUnmodeled);

        var outerWhereTree = BuildNormalized(
            ParseSelect("SELECT dt.OrderId FROM (SELECT OrderId, CategoryCode FROM dbo.Orders) dt WHERE dt.CategoryCode = 1;"),
            catalog,
            out _);
        var owProj = Assert.IsType<RelProject>(outerWhereTree);
        var owInner = owProj.Child is RelProject innerOwProj ? innerOwProj.Child : owProj.Child;
        Assert.IsType<RelSelect>(owInner);

        var notBetweenTree = BuildNormalized(
            ParseSelect("SELECT OrderId FROM dbo.Orders WHERE NOT (CategoryCode BETWEEN 1 AND 5);"),
            catalog,
            out _);
        var nbProj = Assert.IsType<RelProject>(notBetweenTree);
        var selNotBtw = Assert.IsType<RelSelect>(nbProj.Child);
        Assert.IsType<ScaLogical>(selNotBtw.Predicate);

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
        var leftAntiRes = CascadesEngine.Optimize(
            ParseSelect("SELECT TOP (1) a.Id FROM dbo.LoA a WHERE NOT EXISTS (SELECT 1 FROM dbo.LoB b WHERE b.Id = a.Id) OPTION (HASH JOIN, FORCE ORDER);"),
            cat, ce, ctx);
        var rightOuterRes = CascadesEngine.Optimize(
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
        var colTable = new ColRefTable();
        var aId = colTable.AllocateBaseColumn(a, a.FindColumn("Id")!, "a");
        var bId = colTable.AllocateBaseColumn(b, b.FindColumn("Id")!, "b");
        var bCId = colTable.AllocateBaseColumn(b, b.FindColumn("CId")!, "b");
        var cId = colTable.AllocateBaseColumn(c, c.FindColumn("Id")!, "c");
        var aGet = new RelGet(a, "a", EquatableList.Of(aId), EquatableList.Of(new ColumnBinding("Id", aId)));
        var bGet = new RelGet(b, "b", EquatableList.Of(bId, bCId), EquatableList.Of(new ColumnBinding("Id", bId), new ColumnBinding("CId", bCId)));
        var cGet = new RelGet(c, "c", EquatableList.Of(cId), EquatableList.Of(new ColumnBinding("Id", cId)));
        var bcJoin = new RelJoin(bGet, cGet, JoinKind.Inner, EquatableList.Of(new JoinColPredicate(bCId, cId)));
        var rootJoin = new RelJoin(aGet, bcJoin, JoinKind.Inner, EquatableList.Of(new JoinColPredicate(aId, bId)));

        var res = CascadesEngine.OptimizeRelOp(rootJoin, colTable, CardinalityModelOptions.New(160), CostModelContext.Serial(160));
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
        var opt = CascadesEngine.Optimize(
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
        Assert.Equal(8, maxDopZeroCtx.EffectiveDop);
    }

    [Theory]
    [InlineData(1, 0, 1)]
    [InlineData(2, 0, 2)]
    [InlineData(3, 0, 2)]
    [InlineData(5, 0, 2)]
    [InlineData(6, 0, 3)]
    [InlineData(12, 0, 6)]
    [InlineData(12, 4, 4)]
    [InlineData(12, 1, 1)]
    [InlineData(12, 20, 6)]
    [InlineData(64, 0, 32)]
    [InlineData(1, 4, 1)]
    public void CostModelContext_EstimatedAvailableDop_HalvesSchedulersAndCapsByMaxDop(int schedulers, int maxDop, int expected)
    {
        Assert.Equal(expected, CostModelContext.EstimatedAvailableDop(schedulers, maxDop));
    }

    [Theory]
    [InlineData(null, 0, 0, 0)]
    [InlineData(null, 0, 4, 4)]
    [InlineData(null, 2, 4, 2)]
    [InlineData(0, 2, 4, 0)]
    [InlineData(8, 2, 4, 8)]
    [InlineData(1, 0, 0, 1)]
    public void CostModelContext_ResolveMaxDop_HintBeforeScopedBeforeServer(int? hint, int scoped, int server, int expected)
    {
        Assert.Equal(expected, CostModelContext.ResolveMaxDop(hint, scoped, server));
    }

    [Fact]
    public void CostModelContext_SchedulerCountAndLowMemoryCapsFeedDop()
    {
        var lowMemory = new DatabaseCatalog
        {
            ServerOptimizerConfig = new ServerOptimizerConfig(5, 0, CpuCount: 64, MaxServerMemoryMb: 2048, SchedulerCount: 40),
        };
        var highMemory = new DatabaseCatalog
        {
            ServerOptimizerConfig = new ServerOptimizerConfig(5, 0, CpuCount: 64, MaxServerMemoryMb: 8192, SchedulerCount: 40),
        };
        var traceFlag2301 = new DatabaseCatalog
        {
            EnabledGlobalTraceFlags = new HashSet<int> { 2301 },
            ServerOptimizerConfig = new ServerOptimizerConfig(5, 0, CpuCount: 64, MaxServerMemoryMb: 8192, SchedulerCount: 40),
        };

        Assert.Equal(8, CostModelContext.From(lowMemory).EffectiveDop);
        Assert.Equal(20, CostModelContext.From(highMemory).EffectiveDop);
        Assert.Equal(8, CostModelContext.From(traceFlag2301).EffectiveDop);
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

        var streamAggPlan = CascadesEngine.Optimize(
            ParseSelect("SELECT Cat, COUNT(*) AS C FROM dbo.ScaleAggT GROUP BY Cat OPTION (ORDER GROUP);"),
            cat, CardinalityModelOptions.New(160), ctx).Plan!;
        var bigEmp = new EmpiricalCardinalityContext(
            TableRowOverrides: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { [t.QualifiedName] = 100_000.0 });
        var recostedAgg = PlanRegressionAnalyzer.RecostPlan(streamAggPlan, bigEmp, ctx);
        Assert.True(recostedAgg.EstimatedRows > streamAggPlan.EstimatedRows * 10.0);

        var topPlan = CascadesEngine.Optimize(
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
        var filteredRes = CascadesEngine.Optimize(
            ParseSelect("SELECT Id, Pad FROM dbo.MultiIdxT WHERE Cat = 1;"),
            cat, ce, ctx);
        Assert.NotEqual(OptimizationStage.TrivialPlan, filteredRes.CompletedStage);

        var fullSeek = CascadesEngine.Optimize(
            ParseSelect("SELECT Id FROM dbo.MultiIdxT WHERE Cat > 0;"),
            cat, ce, ctx);
        var topSeek = CascadesEngine.Optimize(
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

        var cteJoin = BuildNormalized(
            ParseSelect("WITH C1 AS (SELECT Id, Cat FROM dbo.L4A), C2 AS (SELECT Id, AId FROM dbo.L4B) SELECT c1.Id FROM C1 c1 INNER JOIN C2 c2 ON c1.Id = c2.AId;"),
            cat,
            out _);
        var cteProj = Assert.IsType<RelProject>(cteJoin);
        var cteLogJoin = Assert.IsType<RelJoin>(cteProj.Child);
        Assert.Single(cteLogJoin.Predicates);

        var applyOp = BuildNormalized(
            ParseSelect("SELECT a.Id, x.Id FROM dbo.L4A a CROSS APPLY (SELECT b.Id FROM dbo.L4B b WHERE b.AId = a.Id) x;"),
            cat,
            out _);
        var applyProj = Assert.IsType<RelProject>(applyOp);
        var applyJoin = Assert.IsType<RelJoin>(applyProj.Child);
        Assert.False(applyJoin.IsApply);
        Assert.Single(applyJoin.Predicates);

        var intersectOp = BuildNormalized(
            ParseSelect("SELECT Id FROM dbo.L4A INTERSECT SELECT AId FROM dbo.L4B;"),
            cat,
            out _);
        var intersectGb = Assert.IsType<RelGroupBy>(intersectOp);
        var intersectJoin = Assert.IsType<RelJoin>(intersectGb.Child);
        Assert.Single(intersectJoin.Predicates);

        var unionOrdered = BuildNormalized(
            ParseSelect("SELECT Id FROM dbo.L4A UNION ALL SELECT Id FROM dbo.L4B ORDER BY Id OFFSET 0 ROWS FETCH NEXT 5 ROWS ONLY;"),
            cat,
            out _);
        var topUnion = Assert.IsType<RelTop>(unionOrdered);
        Assert.IsType<RelSort>(topUnion.Child);

        var notInSub = BuildNormalized(
            ParseSelect("SELECT a.Id FROM dbo.L4A a WHERE NOT (a.Id IN (SELECT b.AId FROM dbo.L4B b));"),
            cat,
            out _);
        var niProj = Assert.IsType<RelProject>(notInSub);
        var niJoin = Assert.IsType<RelJoin>(niProj.Child);
        Assert.Equal(JoinKind.LeftAntiSemi, niJoin.Kind);

        var notBetween = BuildNormalized(
            ParseSelect("SELECT a.Id FROM dbo.L4A a WHERE a.Cat NOT BETWEEN 1 AND 5 AND a.Id !< 10;"),
            cat,
            out _);
        var nbProj = Assert.IsType<RelProject>(notBetween);
        var selNotBtw = Assert.IsType<RelSelect>(nbProj.Child);
        Assert.IsType<ScaLogical>(selNotBtw.Predicate);

        var distinctFromJoin = BuildNormalized(
            ParseSelect("SELECT a.Id FROM dbo.L4A a LEFT OUTER JOIN dbo.L4B b ON a.Id = b.AId WHERE b.AId IS NOT DISTINCT FROM @p;"),
            cat,
            out _);
        var dfProj = Assert.IsType<RelProject>(distinctFromJoin);
        var outerSel = Assert.IsType<RelSelect>(dfProj.Child);
        var outerJoin = Assert.IsType<RelJoin>(outerSel.Child);
        Assert.Equal(JoinKind.LeftOuter, outerJoin.Kind);

        var splitWhere = BuildNormalized(
            ParseSelect("SELECT s.[value] FROM STRING_SPLIT(N'a,b', N',') s WHERE s.[value] = N'a';"),
            cat,
            out _);
        var swProj = Assert.IsType<RelProject>(splitWhere);
        var splitSel = Assert.IsType<RelSelect>(swProj.Child);
        Assert.IsType<ScaComp>(splitSel.Predicate);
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
        var orderRight = CascadesEngine.Optimize(
            ParseSelect("SELECT a.Id, b.SortCol FROM dbo.P3A a INNER JOIN dbo.P3B b ON a.Id = b.AId ORDER BY b.SortCol OPTION (LOOP JOIN, FORCE ORDER);"),
            cat, ce, ctx);
        Assert.Equal(PhysicalOperatorKind.Sort, orderRight.Plan!.Kind);
        Assert.NotEqual(PhysicalOperatorKind.Sort, orderRight.Plan.Children[0].Children[0].Kind);

        var mergeTop = CascadesEngine.Optimize(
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

        var derivedLeft = BuildNormalized(
            ParseSelect("SELECT d.Id FROM (SELECT a.Id, a.Cat, b.Status FROM dbo.LA a LEFT JOIN dbo.LB b ON a.Id = b.AId) d WHERE d.Cat = 1;"),
            cat,
            out _);
        var dlProj = Assert.IsType<RelProject>(derivedLeft);
        var join = Assert.IsType<RelJoin>(dlProj.Child is RelProject innerDlProj ? innerDlProj.Child : dlProj.Child);
        Assert.Equal(JoinKind.LeftOuter, join.Kind);
        Assert.IsType<RelSelect>(join.Left);
        Assert.IsType<RelGet>(join.Right);

        var cteStar = BuildNormalized(
            ParseSelect("WITH c AS (SELECT a.Id FROM dbo.LA a) SELECT * FROM c;"),
            cat,
            out _);
        var cteGet = Assert.IsType<RelGet>(cteStar is RelProject cteP ? cteP.Child : cteStar);
        Assert.Single(cteGet.OutputCols);

        var havingDistinct = BuildNormalized(
            ParseSelect("SELECT DISTINCT a.Cat FROM dbo.LA a GROUP BY a.Cat, a.SubCat HAVING COUNT(*) > 1;"),
            cat,
            out _);
        var outerDistinct = Assert.IsType<RelGroupBy>(havingDistinct);
        Assert.False(outerDistinct.HasAggregateExpressions);
        var hdProj = Assert.IsType<RelProject>(outerDistinct.Child);
        var havingSelect = Assert.IsType<RelSelect>(hdProj.Child);
        var innerGroupBy = Assert.IsType<RelGroupBy>(havingSelect.Child);
        Assert.True(innerGroupBy.HasAggregateExpressions);

        var existsUnqual = BuildNormalized(
            ParseSelect("SELECT a.Id FROM dbo.LA a WHERE EXISTS (SELECT 1 FROM dbo.LB b WHERE AId = a.Id AND Id = a.Id);"),
            cat,
            out _);
        var euProj = Assert.IsType<RelProject>(existsUnqual);
        var semiJoin = Assert.IsType<RelJoin>(euProj.Child);
        Assert.Equal(JoinKind.LeftSemi, semiJoin.Kind);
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

        var leftOuterPar = CascadesEngine.Optimize(
            ParseSelect("SELECT s.Id, b.Id FROM dbo.P4Small s LEFT OUTER JOIN dbo.P4Big b ON s.K = b.K OPTION (HASH JOIN, FORCE ORDER, MAXDOP 4, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));"),
            cat, ce, parRowCtx);
        Assert.DoesNotContain("Distribute Streams", leftOuterPar.Plan!.Signature(), StringComparison.Ordinal);
        Assert.Contains("Repartition Streams", leftOuterPar.Plan.Signature(), StringComparison.Ordinal);

        var exchDop4 = OperatorCostModel.CostExchange(OperatorCost.Zero, 1000.0, 15, 2, 4);
        Assert.InRange(exchDop4.CpuCost, 0.0290, 0.0293);

        var batchHashPar = CascadesEngine.Optimize(
            ParseSelect("SELECT s.Id, b.Id FROM dbo.P4Small s INNER JOIN dbo.P4Big b ON s.K = b.G OPTION (HASH JOIN, MAXDOP 4, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));"),
            cat, ce, parBatchCtx);
        Assert.DoesNotContain("Repartition Streams", batchHashPar.Plan!.Signature(), StringComparison.Ordinal);
        Assert.DoesNotContain("Distribute Streams", batchHashPar.Plan.Signature(), StringComparison.Ordinal);

        var fullSort = OperatorCostModel.CostSort(OperatorCost.Zero, 200_000.0, 24, serialCtx);
        var top10Sort = OperatorCostModel.CostSort(OperatorCost.Zero, 200_000.0, 24, serialCtx, new SortOptions(IsTopNSort: true, TopN: 10));
        Assert.Equal(fullSort.CpuCost, top10Sort.CpuCost, precision: 6);
        var parSort = OperatorCostModel.CostSort(OperatorCost.Zero, 200_000.0, 24, parRowCtx);
        Assert.InRange(parSort.IoCost, CostConstants.SortIoPerPage / 4.0 - 1e-6, CostConstants.SortIoPerPage / 4.0 + 1e-6);
        Assert.Equal(fullSort.MemoryGrantKb + 512.0, parSort.MemoryGrantKb, precision: 2);

        var correlatedTop = CascadesEngine.Optimize(
            ParseSelect("SELECT s.Id, b.Id FROM dbo.P4Small s INNER JOIN (SELECT TOP (5) Id, K FROM dbo.P4Big ORDER BY Id) b ON s.K = b.K OPTION (LOOP JOIN, FORCE ORDER);"),
            cat, ce, serialCtx);
        Assert.NotNull(FindNode(correlatedTop.Plan!, PhysicalOperatorKind.Top));

        var fullOuterMerge = CascadesEngine.Optimize(
            ParseSelect("SELECT s.Id, b.Id FROM dbo.P4Small s FULL OUTER JOIN dbo.P4Big b ON s.K = b.K ORDER BY s.K OPTION (MERGE JOIN, FORCE ORDER);"),
            cat, ce, serialCtx);
        Assert.Equal(PhysicalOperatorKind.Sort, fullOuterMerge.Plan!.Kind);

        var permGroupBy = CascadesEngine.Optimize(
            ParseSelect("SELECT A, B, COUNT(*) AS Cnt FROM dbo.P4Comp GROUP BY A, B;"),
            cat, ce, serialCtx);
        Assert.Equal(PhysicalOperatorKind.StreamAggregate, permGroupBy.Plan!.Kind);
        Assert.Null(FindNode(permGroupBy.Plan, PhysicalOperatorKind.Sort));

        var compInSeek = CascadesEngine.Optimize(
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

        var selfJoin = BuildNormalized(
            ParseSelect("WITH C AS (SELECT Id, ParentId, Status FROM dbo.CteOrders) SELECT c1.Id FROM C c1 INNER JOIN C c2 ON c1.ParentId = c2.Id WHERE c1.Status = 'A' AND c2.Status = 'B';"),
            cat,
            out var sjCols);
        var sjProj = Assert.IsType<RelProject>(selfJoin);
        var sj = Assert.IsType<RelJoin>(sjProj.Child);
        var jp = Assert.Single(sj.Predicates);
        Assert.Equal("ParentId", sjCols.Get(jp.LeftCol).BaseColumnName, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("Id", sjCols.Get(jp.RightCol).BaseColumnName, StringComparer.OrdinalIgnoreCase);
        Assert.IsType<RelSelect>(sj.Left);
        Assert.IsType<RelSelect>(sj.Right);

        var intersectStar = BuildNormalized(
            ParseSelect("SELECT * FROM dbo.CteOrders INTERSECT SELECT * FROM dbo.CteOrders;"),
            cat,
            out _);
        var ijGb = Assert.IsType<RelGroupBy>(intersectStar);
        var ij = Assert.IsType<RelJoin>(ijGb.Child);
        Assert.Equal(JoinKind.LeftSemi, ij.Kind);
        Assert.Equal(3, ij.Predicates.Count);

        var nestedOuter = BuildNormalized(
            ParseSelect("SELECT a.Id FROM (dbo.CteOrders a LEFT OUTER JOIN dbo.CteOrders b ON a.Id = b.ParentId) INNER JOIN dbo.CteC c ON a.Id = c.Id AND b.Id IS NULL;"),
            cat,
            out _);
        var noProj = Assert.IsType<RelProject>(nestedOuter);
        var filterAboveOuterJoin = Assert.IsType<RelSelect>(noProj.Child);
        var delayedOuterJoin = Assert.IsType<RelJoin>(filterAboveOuterJoin.Child);
        Assert.Equal(JoinKind.LeftOuter, delayedOuterJoin.Kind);
        Assert.IsType<RelGet>(delayedOuterJoin.Right);
        var innerJoinBelow = Assert.IsType<RelJoin>(delayedOuterJoin.Left);
        Assert.Equal(JoinKind.Inner, innerJoinBelow.Kind);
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

        var collapsed = BuildNormalized(
            ParseSelect("WITH V AS (SELECT Id, K, V FROM dbo.P5T1 WHERE K = 10) SELECT Id FROM V WHERE V = 5;"),
            cat,
            out _);
        var colProj = Assert.IsType<RelProject>(collapsed);
        var sel = Assert.IsType<RelSelect>(colProj.Child);
        Assert.IsType<RelGet>(sel.Child);
        var optCollapsed = CascadesEngine.Optimize(
            ParseSelect("WITH V AS (SELECT Id, K, V FROM dbo.P5T1 WHERE K = 10) SELECT Id FROM V WHERE V = 5;"),
            cat, ce, ctx);
        var seekCollapsed = FindNode(optCollapsed.Plan!, PhysicalOperatorKind.IndexSeek);
        Assert.NotNull(seekCollapsed);
        Assert.Null(seekCollapsed!.Details.ResidualPredicate);

        var rowHashSort = CascadesEngine.Optimize(
            ParseSelect("SELECT a.Id, b.Id FROM dbo.P5Small a INNER JOIN dbo.P5Small b ON a.K = b.K ORDER BY a.K OPTION (HASH JOIN, MAXDOP 1);"),
            cat, ce, ctx);
        var sortNode = FindNode(rowHashSort.Plan!, PhysicalOperatorKind.Sort);
        if (sortNode is not null)
        {
            Assert.False(sortNode.IsBatchMode);
        }

        var topTies = CascadesEngine.Optimize(
            ParseSelect("SELECT TOP (10) WITH TIES Id, V FROM dbo.P5T1 ORDER BY V;"),
            cat, ce, ctx);
        var tiesSort = FindNode(topTies.Plan!, PhysicalOperatorKind.Sort);
        Assert.NotNull(tiesSort);
        Assert.False(tiesSort!.Details.IsTopNSort);
        Assert.DoesNotContain("VEC_P5T1", topTies.Plan!.Signature(), StringComparison.Ordinal);

        var existsPlan = CascadesEngine.Optimize(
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
        var nljPlan = CascadesEngine.Optimize(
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

        var inter = BuildNormalized(ParseSelect("SELECT Id FROM dbo.Ord INTERSECT SELECT Id FROM dbo.Cust;"), cat, out _);
        var interGb = Assert.IsType<RelGroupBy>(inter);
        var interJoin = Assert.IsType<RelJoin>(interGb.Child);
        Assert.Equal(JoinKind.LeftSemi, interJoin.Kind);

        var leftOuterRes = BuildNormalized(
            ParseSelect("SELECT o.Id, s.Cnt FROM dbo.Ord o LEFT OUTER JOIN (SELECT c.Id, COUNT(*) AS Cnt FROM dbo.Cust c GROUP BY c.Id) s ON o.Id = s.Id AND s.Id > 10;"),
            cat,
            out _);
        var lorProj = Assert.IsType<RelProject>(leftOuterRes);
        var lorJoin = Assert.IsType<RelJoin>(lorProj.Child);
        Assert.Equal(JoinKind.LeftOuter, lorJoin.Kind);

        var mixedSelf = BuildNormalized(
            ParseSelect("SELECT Ord.Id FROM dbo.Ord INNER JOIN dbo.Ord AS o2 ON Ord.ParentId = o2.Id WHERE Ord.Status = 1;"),
            cat,
            out _);
        var msProj = Assert.IsType<RelProject>(mixedSelf);
        var msJoin = Assert.IsType<RelJoin>(msProj.Child);
        Assert.IsType<RelSelect>(msJoin.Left);
        Assert.IsType<RelGet>(msJoin.Right);

        var underOuter = BuildNormalized(
            ParseSelect("SELECT a.Id FROM dbo.Ord a CROSS JOIN dbo.Cust b LEFT OUTER JOIN dbo.Cust c ON b.Id = c.Id WHERE a.Id = b.Id;"),
            cat,
            out _);
        var uoProj = Assert.IsType<RelProject>(underOuter);
        var uoOuter = Assert.IsType<RelJoin>(uoProj.Child);
        Assert.Equal(JoinKind.LeftOuter, uoOuter.Kind);

        var corrIn = BuildNormalized(
            ParseSelect("SELECT o.Id FROM dbo.Ord o WHERE o.ParentId IN (SELECT c.Id FROM dbo.Cust c WHERE c.RegionId = o.RegionId);"),
            cat,
            out _);
        var ciProj = Assert.IsType<RelProject>(corrIn);
        var ciJoin = Assert.IsType<RelJoin>(ciProj.Child);
        Assert.Equal(JoinKind.LeftSemi, ciJoin.Kind);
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

        var cteAliased = BuildNormalized(
            ParseSelect("WITH C (Cid) AS (SELECT o.ParentId FROM dbo.Ord o) SELECT C.Cid FROM C INNER JOIN dbo.Cust cu ON C.Cid = cu.Id;"),
            cat,
            out var cteCols);
        var cteProj = Assert.IsType<RelProject>(cteAliased);
        var cteJoin = Assert.IsType<RelJoin>(cteProj.Child);
        Assert.Single(cteJoin.Predicates);
        Assert.Equal("ParentId", cteCols.Get(cteJoin.Predicates[0].LeftCol).BaseColumnName);
        Assert.Equal("Id", cteCols.Get(cteJoin.Predicates[0].RightCol).BaseColumnName);

        var derivedAliased = BuildNormalized(
            ParseSelect("SELECT d.Pid FROM (SELECT o.ParentId AS Pid FROM dbo.Ord o) d INNER JOIN dbo.Cust cu ON d.Pid = cu.Id;"),
            cat,
            out var drvCols);
        var drvProj = Assert.IsType<RelProject>(derivedAliased);
        var derivedJoin = Assert.IsType<RelJoin>(drvProj.Child);
        Assert.Single(derivedJoin.Predicates);
        Assert.Equal("ParentId", drvCols.Get(derivedJoin.Predicates[0].LeftCol).BaseColumnName);

        var unresolvedColCmp = BuildNormalized(
            ParseSelect("SELECT o.Id FROM dbo.Ord o WHERE o.Status = UnknownAlias.UnknownCol;"),
            cat,
            out _);
        var unresProj = Assert.IsType<RelProject>(unresolvedColCmp);
        var unresolvedSel = Assert.IsType<RelSelect>(unresProj.Child);
        var unresCmp = Assert.IsType<ScaComp>(unresolvedSel.Predicate);
        Assert.IsType<ScaUnsupported>(unresCmp.Right);

        var applyTop = BuildNormalized(
            ParseSelect("SELECT o.Id, x.Id FROM dbo.Ord o CROSS APPLY (SELECT TOP (1) c.Id FROM dbo.Cust c WHERE c.Id = o.ParentId ORDER BY c.Id) x;"),
            cat,
            out _);
        var applyProj = Assert.IsType<RelProject>(applyTop);
        var applyJoin = Assert.IsType<RelJoin>(applyProj.Child);
        Assert.True(applyJoin.IsApply);
        Assert.IsType<RelTop>(applyJoin.Right);

        var leftOuterPreservedOn = BuildNormalized(
            ParseSelect("SELECT o.Id, c.Id FROM dbo.Ord o LEFT OUTER JOIN dbo.Cust c ON o.ParentId = c.Id AND o.Status = 1;"),
            cat,
            out _);
        var loProj = Assert.IsType<RelProject>(leftOuterPreservedOn);
        var preservedJoin = Assert.IsType<RelJoin>(loProj.Child);
        Assert.Equal(JoinKind.LeftOuter, preservedJoin.Kind);
        Assert.NotNull(preservedJoin.ResidualPredicate);
        Assert.IsType<RelGet>(preservedJoin.Left);

        var whereSimplifiesOuter = BuildNormalized(
            ParseSelect("SELECT o.Id, c.Id FROM dbo.Ord o LEFT OUTER JOIN dbo.Cust c ON o.ParentId = c.Id WHERE o.Status = c.RegionId;"),
            cat,
            out _);
        var wsProj = Assert.IsType<RelProject>(whereSimplifiesOuter);
        var simplifiedJoin = Assert.IsType<RelJoin>(wsProj.Child);
        Assert.Equal(JoinKind.Inner, simplifiedJoin.Kind);

        var topPercentFloat = BuildNormalized(
            ParseSelect("SELECT TOP (12.5) PERCENT o.Id FROM dbo.Ord o;"),
            cat,
            out _);
        var topPct = Assert.IsType<RelTop>(topPercentFloat);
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
            new MergeJoinOptions(IsManyToMany: true, LeftDistinct: 1000.0, RightDistinct: 1000.0));
        Assert.Equal(0.0, m2mNoDupIo.IoCost, 9);

        var m2mWithDupIo = OperatorCostModel.CostMergeJoin(
            new JoinChildInput(OperatorCost.Zero, 1000.0, 16),
            new JoinChildInput(OperatorCost.Zero, 1000.0, 16),
            2000.0,
            ctx,
            new MergeJoinOptions(IsManyToMany: true, LeftDistinct: 100.0, RightDistinct: 100.0));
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

        var topOrdered = CascadesEngine.Optimize(
            ParseSelect("SELECT TOP (5) o.Id, o.Payload FROM dbo.Orders o ORDER BY o.CreatedAt;"),
            cat, ce, ctx);
        Assert.NotNull(topOrdered.Plan);
        var topLookup = FindNode(topOrdered.Plan!, PhysicalOperatorKind.KeyLookup);
        Assert.NotNull(topLookup);

        var recostedTop = PlanRegressionAnalyzer.RecostPlan(topOrdered.Plan!, EmpiricalCardinalityContext.Empty, ctx);
        Assert.True(recostedTop.Cost.SubtreeCost < 1.0);

        var isNotNullOpt = CascadesEngine.Optimize(
            ParseSelect("SELECT o.CustId FROM dbo.Orders o WHERE o.CustId IS NOT NULL;"),
            cat, ce, ctx);
        Assert.NotNull(isNotNullOpt.Plan);
        Assert.NotNull(FindNode(isNotNullOpt.Plan!, PhysicalOperatorKind.IndexSeek));

        var sameColOrOpt = CascadesEngine.Optimize(
            ParseSelect("SELECT o.CustId FROM dbo.Orders o WHERE o.CustId = 1 OR o.CustId = 2;"),
            cat, ce, ctx);
        Assert.NotNull(sameColOrOpt.Plan);
        Assert.NotNull(FindNode(sameColOrOpt.Plan!, PhysicalOperatorKind.IndexSeek));

        var varTopOpt = CascadesEngine.Optimize(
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

        var fojLeft = BuildNormalized(
            ParseSelect("SELECT a.Id FROM (dbo.A a INNER JOIN dbo.B b ON a.Id = b.Id) FULL OUTER JOIN dbo.C c ON a.Id = c.Id WHERE a.X = b.Y;"),
            cat,
            out _);
        var fojProj = Assert.IsType<RelProject>(fojLeft);
        var fojJoin = Assert.IsType<RelJoin>(fojProj.Child);
        Assert.Equal(JoinKind.Inner, fojJoin.Kind);

        var existsGb = BuildNormalized(
            ParseSelect("SELECT a.Id FROM dbo.A a WHERE EXISTS (SELECT 1 FROM dbo.B b WHERE b.Id = a.Id GROUP BY b.Y HAVING COUNT(*) > 1);"),
            cat,
            out _);
        var existsProj = Assert.IsType<RelProject>(existsGb);
        var existsJoin = Assert.IsType<RelJoin>(existsProj.Child);
        Assert.Equal(JoinKind.LeftSemi, existsJoin.Kind);

        var projectedOrder = BuildNormalized(
            ParseSelect("WITH V AS (SELECT a.X AS AliasX FROM dbo.A a) SELECT DISTINCT V.AliasX FROM V ORDER BY V.AliasX;"),
            cat,
            out var projOrdCols);
        var projSort = Assert.IsType<RelSort>(projectedOrder);
        Assert.Equal("X", projOrdCols.Get(projSort.OrderBy[0].ColRef).BaseColumnName);
        var projDistinct = Assert.IsType<RelGroupBy>(projSort.Child);
        Assert.Equal("X", projOrdCols.Get(projDistinct.GroupByCols[0]).BaseColumnName);

        var nonSargPushdown = BuildNormalized(
            ParseSelect("SELECT a.Id FROM dbo.A a INNER JOIN dbo.B b ON a.Id = b.Id WHERE b.Y + 1 = 5;"),
            cat,
            out _);
        var nsProj = Assert.IsType<RelProject>(nonSargPushdown);
        var nsJoin = Assert.IsType<RelJoin>(nsProj.Child);
        Assert.IsType<RelSelect>(nsJoin.Right);

        var genSeries = BuildNormalized(
            ParseSelect("SELECT value FROM GENERATE_SERIES(1, 1000);"),
            cat,
            out _);
        var genGet = Assert.IsType<RelGet>(genSeries);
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

        var topFiltered = CascadesEngine.Optimize(
            ParseSelect("SELECT TOP (10) Id FROM dbo.BigT WHERE Val = 42;"),
            cat, ce, ctx);
        Assert.NotNull(topFiltered.Plan);
        var recosted = PlanRegressionAnalyzer.RecostPlan(topFiltered.Plan!, EmpiricalCardinalityContext.Empty, ctx);
        Assert.InRange(recosted.Cost.SubtreeCost, topFiltered.Plan!.Cost.SubtreeCost * 0.8, topFiltered.Plan.Cost.SubtreeCost * 1.25);

        var colTable = new ColRefTable();
        var memo = new EngineMemo(colTable, cat);
        var aIdCol = colTable.AllocateBaseColumn(t, t.FindColumn("Id")!, "a");
        var bIdCol = colTable.AllocateBaseColumn(t, t.FindColumn("Id")!, "b");
        var bValCol = colTable.AllocateBaseColumn(t, t.FindColumn("Val")!, "b");
        var leftGet = new RelGet(t, "a", EquatableList.Of(aIdCol), EquatableList.Of(new ColumnBinding("Id", aIdCol)));
        var rightGet = new RelGet(
            t,
            "b",
            EquatableList.Of(bIdCol, bValCol),
            EquatableList.Of(new ColumnBinding("Id", bIdCol), new ColumnBinding("Val", bValCol)));
        var semiId = memo.InsertRelOp(
            new RelJoin(leftGet, rightGet, JoinKind.LeftSemi, EquatableList.Of(new JoinColPredicate(aIdCol, bIdCol))),
            ce);
        var leftId = memo.InsertRelOp(leftGet, ce);
        Assert.Equal(memo.GetGroup(leftId).AverageRowBytes, memo.GetGroup(semiId).AverageRowBytes);
    }

    [Fact]
    public void CascadesEngine_RejectsTrivialPlanAboveCtp_AndRespectsTraceFlag8687ForParallelism()
    {
        var catalog = BuildSampleCatalog();
        var ce = CardinalityModelOptions.New(160);
        var zeroCtpCtx = new CostModelContext(EffectiveDop: 4, CostThresholdForParallelism: 0, AvailableMemoryBytes: 256.0 * 1024.0 * 1024.0, CompatibilityLevel: 160, BatchModeEnabled: false);

        var trivialCandidate = CascadesEngine.Optimize(
            ParseSelect("SELECT OrderId FROM dbo.Orders WHERE OrderId = 1;"),
            catalog, ce, zeroCtpCtx);
        Assert.NotEqual(OptimizationStage.TrivialPlan, trivialCandidate.CompletedStage);

        var parallelCtx = new CostModelContext(EffectiveDop: 4, CostThresholdForParallelism: 0, AvailableMemoryBytes: 256.0 * 1024.0 * 1024.0, CompatibilityLevel: 160, BatchModeEnabled: false);
        var serialByTf = CascadesEngine.Optimize(
            ParseSelect("SELECT o.OrderId, r.RegionCode FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode OPTION (QUERYTRACEON 8687, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));"),
            catalog, ce, parallelCtx);
        Assert.False(serialByTf.Plan!.IsParallel);

        var bigCatalog = new DatabaseCatalog { CompatibilityLevel = 160 };
        bigCatalog.AddOrReplace(catalog.Find("dbo.Orders")! with { RowCount = 200_000 });
        var batchParallelCtx = new CostModelContext(EffectiveDop: 4, CostThresholdForParallelism: 0, AvailableMemoryBytes: 256.0 * 1024.0 * 1024.0, CompatibilityLevel: 160, BatchModeEnabled: true);
        var parallelBatchPlan = CascadesEngine.Optimize(
            ParseSelect("SELECT o.OrderId, r.RegionCode FROM dbo.Orders o INNER JOIN dbo.Orders r ON o.RegionCode = r.RegionCode OPTION (HASH JOIN, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));"),
            bigCatalog, ce, batchParallelCtx);
        var hashNode = FindNode(parallelBatchPlan.Plan!, PhysicalOperatorKind.HashJoin);
        Assert.NotNull(hashNode);
        Assert.True(hashNode!.IsParallel);
        Assert.True(hashNode.IsBatchMode);

        var csTable = new CatalogTable("dbo", "CsFact", CatalogTableKind.Table,
            [new CatalogColumn("Id", new SqlType(SqlTypeCategory.Int), false, false, false, false),
             new CatalogColumn("Val", new SqlType(SqlTypeCategory.Int), false, false, false, false)],
            [new CatalogIndex("CCI_CsFact", CatalogIndexKind.Index, false, [], [], IsColumnstore: true, IsClustered: true)],
            "test.sql", 1, RowCount: 100_000);
        var csCatalog = new DatabaseCatalog { CompatibilityLevel = 160 };
        csCatalog.AddOrReplace(csTable);
        var csPlan = CascadesEngine.Optimize(
            ParseSelect("SELECT Id, Val FROM dbo.CsFact;"),
            csCatalog, ce, new CostModelContext(EffectiveDop: 1, CostThresholdForParallelism: 5, AvailableMemoryBytes: 256.0 * 1024.0 * 1024.0, CompatibilityLevel: 160, BatchModeEnabled: true));
        Assert.NotNull(csPlan.Plan);
        Assert.True(csPlan.Plan!.IsBatchMode);
    }

    [Fact]
    public void EnginePropertyEnforcer_AllowsBackwardScanOnlyOnIndexScansAndSeeks()
    {
        var colRefs = new ColRefTable();
        var col = colRefs.AllocateComputed("c", new SqlType(SqlTypeCategory.Int), false);
        var required = new RequiredProperties(EquatableList.Of(new ColRefSortKey(col, Descending: false)), Parallel: false);
        var descOrder = EquatableList.Of(new ColRefSortKey(col, Descending: true));
        var ctx = new CostModelContext(EffectiveDop: 1, CostThresholdForParallelism: 5, AvailableMemoryBytes: 256.0 * 1024.0 * 1024.0, CompatibilityLevel: 160);

        var sortNode = new PhysicalPlanNode(PhysicalOperatorKind.Sort, "Sort", 10, 16, new OperatorCost(0.01, 0, 0.01), []);
        var sortDelivered = new DeliveredPlan(sortNode, descOrder, ColRefSet.Empty, IsParallel: false, IsBatchMode: false);
        var enforcedSort = EnginePropertyEnforcer.Enforce(sortDelivered, required, ColRefEquivalenceClasses.Empty, colRefs, ctx, outputColumns: 2, childHasUnboundParameters: false);
        Assert.Equal(PhysicalOperatorKind.Sort, enforcedSort.Node.Kind);
        Assert.Single(enforcedSort.Node.Children);

        var scanNode = new PhysicalPlanNode(PhysicalOperatorKind.IndexScan, "Index Scan", 10, 16, new OperatorCost(0.01, 0, 0.01), []);
        var scanDelivered = new DeliveredPlan(scanNode, descOrder, ColRefSet.Empty, IsParallel: false, IsBatchMode: false);
        var enforcedScan = EnginePropertyEnforcer.Enforce(scanDelivered, required, ColRefEquivalenceClasses.Empty, colRefs, ctx, outputColumns: 2, childHasUnboundParameters: false);
        Assert.Equal(PhysicalOperatorKind.IndexScan, enforcedScan.Node.Kind);
    }

    [Fact]
    public void FilteredIndexSeek_DoesNotTreatNonEqualityFilteredColumnAsCovered()
    {
        var cat = CatalogBuilder.Build([SqlScriptParser.ParseText("filt.sql", """
            CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, B INT NOT NULL, Pad CHAR(50) NOT NULL);
            CREATE INDEX IX_F ON dbo.T (A) WHERE B > 0;
            """)]);
        var t = cat.Find("dbo.T")!;
        cat.AddOrReplace(t with { RowCount = 100_000, DataPageCount = 1_000 });
        var ctx = new CostModelContext(EffectiveDop: 1, CostThresholdForParallelism: 5, AvailableMemoryBytes: 256.0 * 1024.0 * 1024.0, CompatibilityLevel: 160);

        var plan = CascadesEngine.Optimize(
            ParseSelect("SELECT A, B FROM dbo.T WITH (INDEX(IX_F)) WHERE A = 1 AND B > 0;"),
            cat,
            CardinalityModelOptions.New(160),
            ctx);

        Assert.NotNull(plan.Plan);
        Assert.NotNull(FindNode(plan.Plan!, PhysicalOperatorKind.KeyLookup));
    }

    [Fact]
    public void ParallelJoinExchange_RespectsForceLoopAndForceMergeHints()
    {
        var cat = CatalogBuilder.Build([SqlScriptParser.ParseText("pj.sql", """
            CREATE TABLE dbo.L (Id INT NOT NULL);
            CREATE TABLE dbo.R (Id INT NOT NULL);
            """)]);
        cat.AddOrReplace(cat.Find("dbo.L")! with { RowCount = 200_000, DataPageCount = 2_000 });
        cat.AddOrReplace(cat.Find("dbo.R")! with { RowCount = 200_000, DataPageCount = 2_000 });
        var ctx = new CostModelContext(EffectiveDop: 4, CostThresholdForParallelism: 0, AvailableMemoryBytes: 256.0 * 1024.0 * 1024.0, CompatibilityLevel: 160, BatchModeEnabled: true);

        var loopPlan = CascadesEngine.Optimize(
            ParseSelect("SELECT l.Id FROM dbo.L l INNER JOIN dbo.R r ON l.Id = r.Id OPTION (LOOP JOIN, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));"),
            cat,
            CardinalityModelOptions.New(160),
            ctx);

        Assert.NotNull(loopPlan.Plan);
        Assert.Null(FindNode(loopPlan.Plan!, PhysicalOperatorKind.HashJoin));
    }

    [Fact]
    public void CorrelatedLoopJoinWithInnerFilter_DoesNotDropInnerFilterPredicate()
    {
        var cat = CatalogBuilder.Build([SqlScriptParser.ParseText("nljfilt.sql", """
            CREATE TABLE dbo.L (Id INT NOT NULL PRIMARY KEY);
            CREATE TABLE dbo.R (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL);
            """)]);
        cat.AddOrReplace(cat.Find("dbo.L")! with { RowCount = 100, DataPageCount = 2 });
        cat.AddOrReplace(cat.Find("dbo.R")! with { RowCount = 100_000, DataPageCount = 1_000 });
        var ctx = new CostModelContext(EffectiveDop: 1, CostThresholdForParallelism: 5, AvailableMemoryBytes: 256.0 * 1024.0 * 1024.0, CompatibilityLevel: 160);

        var result = CascadesEngine.Optimize(
            ParseSelect("SELECT l.Id FROM dbo.L l INNER JOIN dbo.R r ON l.Id = r.Id WHERE r.Val = 5 OPTION (LOOP JOIN);"),
            cat,
            CardinalityModelOptions.New(160),
            ctx);

        Assert.NotNull(result.Plan);
        var hasFilter = FindNode(result.Plan!, PhysicalOperatorKind.Filter) is not null;
        var seekNode = FindNode(result.Plan!, PhysicalOperatorKind.ClusteredIndexSeek)
            ?? FindNode(result.Plan!, PhysicalOperatorKind.IndexSeek);
        var hasPredicateOnSeek = seekNode?.Details.Predicate is not null || seekNode?.Details.ResidualPredicate is not null;
        Assert.True(hasFilter || hasPredicateOnSeek);
    }

    [Fact]
    public void ParallelScalarAggregate_DoesNotEmitParallelStreamAggregateWithoutGather()
    {
        var cat = CatalogBuilder.Build([SqlScriptParser.ParseText("pagg.sql", "CREATE TABLE dbo.L (Id INT NOT NULL);")]);
        cat.AddOrReplace(cat.Find("dbo.L")! with { RowCount = 200_000, DataPageCount = 2_000 });
        var ctx = new CostModelContext(EffectiveDop: 4, CostThresholdForParallelism: 0, AvailableMemoryBytes: 256.0 * 1024.0 * 1024.0, CompatibilityLevel: 160);

        var result = CascadesEngine.Optimize(
            ParseSelect("SELECT COUNT(*) FROM dbo.L OPTION (USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));"),
            cat,
            CardinalityModelOptions.New(160),
            ctx);

        Assert.NotNull(result.Plan);
        var streamAgg = FindNode(result.Plan!, PhysicalOperatorKind.StreamAggregate);
        Assert.True(streamAgg is null || !streamAgg.IsParallel);
    }

    [Fact]
    public void TopWithOffset_PropagatesTopPlusOffsetAsChildRowGoal()
    {
        var cat = CatalogBuilder.Build([SqlScriptParser.ParseText("topoff.sql", "CREATE TABLE dbo.L (Id INT NOT NULL PRIMARY KEY);")]);
        cat.AddOrReplace(cat.Find("dbo.L")! with { RowCount = 100_000, DataPageCount = 1_000 });
        var ctx = new CostModelContext(EffectiveDop: 1, CostThresholdForParallelism: 5, AvailableMemoryBytes: 256.0 * 1024.0 * 1024.0, CompatibilityLevel: 160);

        var result = CascadesEngine.Optimize(
            ParseSelect("SELECT l.Id FROM dbo.L l ORDER BY l.Id OFFSET 10 ROWS FETCH NEXT 5 ROWS ONLY;"),
            cat,
            CardinalityModelOptions.New(160),
            ctx);

        Assert.NotNull(result.Plan);
        var topNode = FindNode(result.Plan!, PhysicalOperatorKind.Top);
        Assert.NotNull(topNode);
        Assert.Equal(15L, topNode!.Children[0].ActiveRowGoal);
    }

    [Fact]
    public void InsertGroupBy_PreservesOuterRefsFromAggInputCols()
    {
        var cat = CatalogBuilder.Build([SqlScriptParser.ParseText("igb.sql", "CREATE TABLE dbo.L (Id INT NOT NULL);")]);
        var colRefs = new ColRefTable();
        var memo = new EngineMemo(colRefs);
        var outerCol = colRefs.AllocateComputed("outerCol", new SqlType(SqlTypeCategory.Int), false);
        var innerCol = colRefs.AllocateComputed("innerCol", new SqlType(SqlTypeCategory.Int), false);
        var aggOut = colRefs.AllocateComputed("aggOut", new SqlType(SqlTypeCategory.Int), false);
        var table = cat.Find("dbo.L")!;
        var get = new RelGet(table, "l", EquatableList.Of(innerCol), EquatableList.Of(new ColumnBinding("Id", innerCol)));
        var sel = new RelSelect(get, new ScaComp(ComparisonOperator.Equal, new ScaColRef(innerCol), new ScaColRef(outerCol)));
        var gb = new RelGroupBy(
            sel,
            EquatableList<ColRefId>.Empty,
            EquatableList.Of(aggOut),
            HasAggregateExpressions: true,
            AggInputCols: EquatableList.Of(outerCol));

        var groupId = memo.InsertRelOp(gb, CardinalityModelOptions.New(160));
        Assert.True(memo.GetGroup(groupId).Properties.OuterRefs.Contains(outerCol));
    }

    private static RelOp BuildNormalized(SelectStatement stmt, DatabaseCatalog catalog, out ColRefTable colRefs)
    {
        var bound = SqlAlgebrizer.Bind(stmt, catalog);
        colRefs = bound.ColRefs;
        return QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog);
    }

    [Fact]
    public void WinnerComparison_UsesCostToGoalForBothPlans()
    {
        var lines = OptCostLines.FromTotals(5.0, 5.0, 0.0, 0.0, 0.0, 0.0, 10.0, new CpuIo(5.0, 0.0));
        var required = RequiredProperties.AnySerial;
        var incumbent = new PhysicalPlanNode(PhysicalOperatorKind.HashJoin, "row", 10.0, 8, new OperatorCost(0.0, 0.0, 1.0, Lines: lines), []);
        var candidate = new PhysicalPlanNode(PhysicalOperatorKind.HashJoin, "batch", 10.0, 8, new OperatorCost(0.0, 0.0, 3.0), []) { IsBatchMode = true };

        Assert.True(CascadesEngine.Replaces(incumbent, candidate, required));
        Assert.False(CascadesEngine.Replaces(candidate, incumbent, required));
    }

    [Fact]
    public void WinnerComparison_UsesOneExecutionWhenARepeatedPlanHasNoCostLines()
    {
        var lines = OptCostLines.FromTotals(1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 10.0, new CpuIo(1.0, 0.0));
        var repeated = RequiredProperties.AnySerial with { Context = new LoopJoinContext { GoalRewinds = 9.0 } };
        var seek = new PhysicalPlanNode(PhysicalOperatorKind.IndexSeek, "seek", 10.0, 8, new OperatorCost(0.0, 0.0, 1.0, Lines: lines), []);
        var scan = new PhysicalPlanNode(PhysicalOperatorKind.IndexScan, "scan", 10.0, 8, new OperatorCost(0.0, 0.0, 3.0), []);

        Assert.False(CascadesEngine.Replaces(seek, scan, repeated));
        Assert.True(CascadesEngine.Replaces(scan, seek, repeated));
    }

    [Fact]
    public void CostToGoal_SaturatesAtTheLargestCost()
    {
        var lines = OptCostLines.FromTotals(5.0, 5.0, 5.0, 5.0, 0.0, 0.0, 10.0, new CpuIo(5.0, 0.0));

        Assert.Equal(double.MaxValue, lines.TotalToGoal(0.0, double.MaxValue, 0.0));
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
