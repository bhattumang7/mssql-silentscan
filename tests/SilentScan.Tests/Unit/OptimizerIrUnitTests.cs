using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Engine.Costing;
using SilentScan.Core.Optimizer.Engine.Migration;
using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Optimizer.Migration;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class OptimizerIrUnitTests
{
    private static DatabaseCatalog BuildSampleCatalog()
    {
        var catalog = new DatabaseCatalog { CompatibilityLevel = 170 };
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
                new CatalogColumn("CategoryCode", intType, true, false, false, false),
                new CatalogColumn("Payload", payloadType, false, false, false, false),
            ],
            Indexes:
            [
                new CatalogIndex("PK_Orders", CatalogIndexKind.PrimaryKey, true, ["OrderId"], [], IsClustered: true, PageCount: 500),
                new CatalogIndex("IX_Orders_Cat", CatalogIndexKind.Index, false, ["CategoryCode", "OrderId"], [], PageCount: 40),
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
                new CatalogStatisticsInfo(
                    "IX_Orders_RegionCov",
                    false,
                    false,
                    ["RegionCode"],
                    Properties: new CatalogStatisticsProperties(10000, 10000, 1, 10000, 0),
                    HistogramStepsRaw:
                    [
                        new CatalogHistogramStep(1, "1", 0.0, 500.0, 0.0, 0.0),
                        new CatalogHistogramStep(20, "20", 9000.0, 500.0, 18.0, 500.0),
                    ],
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["RegionCode"], 0.05, 4.0)]),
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
                new CatalogColumn("CountryCode", intType, false, false, false, false),
                new CatalogColumn("RegionName", payloadType, true, false, false, false),
            ],
            Indexes:
            [
                new CatalogIndex("PK_Regions", CatalogIndexKind.PrimaryKey, true, ["RegionCode"], [], IsClustered: true, PageCount: 2),
            ],
            SourcePath: "dbo.Regions",
            SourceLine: 0,
            RowCount: 20,
            DataPageCount: 2);

        var countries = new CatalogTable(
            SchemaName: "dbo",
            Name: "Countries",
            Kind: CatalogTableKind.Table,
            Columns:
            [
                new CatalogColumn("CountryCode", intType, false, false, false, false),
            ],
            Indexes:
            [
                new CatalogIndex("PK_Countries", CatalogIndexKind.PrimaryKey, true, ["CountryCode"], [], IsClustered: true, PageCount: 1),
            ],
            SourcePath: "dbo.Countries",
            SourceLine: 0,
            RowCount: 5,
            DataPageCount: 1);

        catalog.AddOrReplace(orders);
        catalog.AddOrReplace(regions);
        catalog.AddOrReplace(countries);
        return catalog;
    }

    private static SelectStatement ParseSelect(string sql)
    {
        var parsed = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(parsed.HasErrors);
        return Assert.IsType<SelectStatement>(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
    }

    [Fact]
    public void ColRefSet_And_ScalarValueEquality_WorkForMemoDeduplication()
    {
        var a = ColRefSet.Empty
            .Add(new ColRefId(0))
            .Add(new ColRefId(63))
            .Add(new ColRefId(64))
            .Add(new ColRefId(130));
        var b = ColRefSet.From([new ColRefId(63), new ColRefId(64), new ColRefId(195)]);

        Assert.Equal(4, a.Count);
        Assert.Equal(5, a.Union(b).Count);
        Assert.Equal(2, a.Intersect(b).Count);
        Assert.Equal(2, a.Except(b).Count);

        var removed = a.Remove(new ColRefId(130)).Remove(new ColRefId(64));
        var inlineEquivalent = ColRefSet.From([new ColRefId(0), new ColRefId(63)]);
        Assert.Equal(inlineEquivalent, removed);
        Assert.Equal(inlineEquivalent.GetHashCode(), removed.GetHashCode());

        var s1 = new ScaLogical(
            LogicalBoolOp.And,
            EquatableList.Of<ScalarOp>(
                new ScaComp(ComparisonOperator.Equal, new ScaColRef(new ColRefId(0)), new ScaConst(1, null, false)),
                new ScaIsNull(new ScaColRef(new ColRefId(1)), true)));
        var s2 = new ScaLogical(
            LogicalBoolOp.And,
            EquatableList.Of<ScalarOp>(
                new ScaComp(ComparisonOperator.Equal, new ScaColRef(new ColRefId(0)), new ScaConst(1, null, false)),
                new ScaIsNull(new ScaColRef(new ColRefId(1)), true)));
        Assert.Equal(s1, s2);
        Assert.Equal(s1.GetHashCode(), s2.GetHashCode());
    }

    [Fact]
    public void LogicalPropertyDeriver_FixesGetCardinality_GroupingSetsNullability_AndNullSafeJoins()
    {
        var catalog = BuildSampleCatalog();
        var countries = catalog.Find("dbo.Countries")!;
        var singleRowTable = countries with { RowCount = 1 };

        var colTable = new ColRefTable();
        var cCode = colTable.AllocateBaseColumn(singleRowTable, singleRowTable.FindColumn("CountryCode")!, "c");
        var getProps = LogicalPropertyDeriver.DeriveGet(
            singleRowTable,
            new Dictionary<string, ColRefId>(StringComparer.OrdinalIgnoreCase) { ["CountryCode"] = cCode },
            ColRefSet.Singleton(cCode),
            colTable);
        Assert.Null(getProps.MaxCardinality);

        var gbRollup = LogicalPropertyDeriver.DeriveGroupBy(getProps, ColRefSet.Singleton(cCode), ColRefSet.Singleton(cCode), hasGroupingSets: true);
        Assert.False(gbRollup.NotNullCols.Contains(cCode));

        var leftCol = colTable.AllocateComputed("l", new SqlType(SqlTypeCategory.Int), isNullable: true);
        var rightCol = colTable.AllocateComputed("r", new SqlType(SqlTypeCategory.Int), isNullable: true);
        var leftProps = new LogicalProperties(ColRefSet.Singleton(leftCol), ColRefSet.Empty, ColRefSet.Empty, [], ColRefEquivalenceClasses.Empty, null, []);
        var rightProps = new LogicalProperties(ColRefSet.Singleton(rightCol), ColRefSet.Empty, ColRefSet.Empty, [], ColRefEquivalenceClasses.Empty, null, []);

        var nullSafeJoin = LogicalPropertyDeriver.DeriveJoin(
            leftProps,
            rightProps,
            JoinKind.Inner,
            [new JoinColPredicate(leftCol, rightCol, ComparisonOperator.Equal, IsNullSafeEqual: true)],
            residual: null,
            isApply: false);
        Assert.False(nullSafeJoin.NotNullCols.Contains(leftCol));
        Assert.False(nullSafeJoin.NotNullCols.Contains(rightCol));
    }

    [Fact]
    public void QueryNormalizer_DistinguishesSameNamedColumnsOnLeftOuterJoinByColRefId()
    {
        var catalog = BuildSampleCatalog();

        var keepLojStmt = ParseSelect("SELECT o.OrderId, r.RegionName FROM dbo.Orders o LEFT OUTER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode WHERE o.RegionCode = 1;");
        var keepBound = SqlAlgebrizer.Bind(keepLojStmt, catalog);
        var keepNorm = QueryNormalizer.Normalize(keepBound.Root, keepBound.ColRefs);
        var keepJoin = FindFirstJoin(keepNorm);
        Assert.NotNull(keepJoin);
        Assert.Equal(JoinKind.LeftOuter, keepJoin!.Kind);

        var collapseStmt = ParseSelect("SELECT o.OrderId, r.RegionName FROM dbo.Orders o LEFT OUTER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode WHERE r.RegionCode = 1;");
        var collapseBound = SqlAlgebrizer.Bind(collapseStmt, catalog);
        var collapseNorm = QueryNormalizer.Normalize(collapseBound.Root, collapseBound.ColRefs);
        var collapseJoin = FindFirstJoin(collapseNorm);
        Assert.NotNull(collapseJoin);
        Assert.Equal(JoinKind.Inner, collapseJoin!.Kind);
    }

    [Fact]
    public void CascadesEngine_HandlesSeeksJoinsWindowsInPrefixParallelAndFastHint()
    {
        var catalog = BuildSampleCatalog();
        var ceOptions = CardinalityModelOptions.New(170);
        var costCtx = CostModelContext.From(catalog, statementMaxDop: 4);
        var registry = EngineRuleRegistry.CreateDefault();

        var pkResult = CascadesEngine.Optimize(ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE OrderId = 42 OPTION (MAXDOP 1);"), catalog, ceOptions, costCtx with { EffectiveDop = 1 }, registry);
        Assert.NotNull(pkResult.Plan);
        Assert.Equal(PhysicalOperatorKind.ClusteredIndexSeek, pkResult.Plan.Kind);

        var inCompositeResult = CascadesEngine.Optimize(ParseSelect("SELECT CategoryCode, OrderId FROM dbo.Orders WHERE CategoryCode = 1 AND OrderId IN (1, 2, 3) OPTION (MAXDOP 1);"), catalog, ceOptions, costCtx with { EffectiveDop = 1 }, registry);
        Assert.NotNull(inCompositeResult.Plan);
        Assert.Equal(PhysicalOperatorKind.IndexSeek, inCompositeResult.Plan.Kind);

        var windowResult = CascadesEngine.Optimize(ParseSelect("SELECT OrderId, ROW_NUMBER() OVER (PARTITION BY RegionCode ORDER BY OrderId) AS rn FROM dbo.Orders OPTION (MAXDOP 1);"), catalog, ceOptions, costCtx with { EffectiveDop = 1 }, registry);
        Assert.False(windowResult.IsUnmodeled);
        Assert.NotNull(windowResult.Plan);

        var join3Result = CascadesEngine.Optimize(
            ParseSelect("SELECT o.OrderId, c.CountryCode FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode INNER JOIN dbo.Countries c ON r.CountryCode = c.CountryCode OPTION (MAXDOP 1);"),
            catalog, ceOptions, costCtx with { EffectiveDop = 1 }, registry);
        Assert.NotNull(join3Result.Plan);

        var fastResult = CascadesEngine.Optimize(
            ParseSelect("SELECT o.OrderId, r.RegionName FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode OPTION (FAST 5, MAXDOP 1);"),
            catalog, ceOptions, costCtx with { EffectiveDop = 1 }, registry);
        Assert.NotNull(fastResult.Plan);

        var parallelResult = CascadesEngine.Optimize(
            ParseSelect("SELECT o.OrderId, r.RegionName FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode OPTION (USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));"),
            catalog, ceOptions, costCtx, registry);
        Assert.NotNull(parallelResult.Plan);
        Assert.True(parallelResult.Plan.IsParallel);
    }

    [Fact]
    public void ConstraintDomain_And_ConstraintProperty_DeriveIntervalsContradictionsAndImplication()
    {
        var gt5 = ConstraintDomain.FromComparison(ComparisonOperator.GreaterThan, 5);
        var lt10 = ConstraintDomain.FromComparison(ComparisonOperator.LessThan, 10);
        var btw = ConstraintDomain.FromBetween(5, 10, isNot: false);
        var intersected = gt5.Intersect(lt10);
        Assert.True(intersected.Implies(btw));
        Assert.False(btw.Implies(ConstraintDomain.FromEquals(99)));

        var contradiction = gt5.Intersect(ConstraintDomain.FromComparison(ComparisonOperator.LessThanOrEqual, 5));
        Assert.True(contradiction.IsContradiction);
        Assert.True(contradiction.Implies(btw));

        var colA = new ColRefId(0);
        var colB = new ColRefId(1);
        var eq = ColRefEquivalenceClasses.Empty.AddEquality(colA, colB);
        var pred = new ScaLogical(
            LogicalBoolOp.And,
            EquatableList.Of<ScalarOp>(
                new ScaComp(ComparisonOperator.Equal, new ScaColRef(colA), new ScaConst(1, null, false)),
                new ScaComp(ComparisonOperator.Equal, new ScaColRef(colB), new ScaConst(2, null, false))));
        var prop = ConstraintProperty.ExtractFromScalar(pred, pred.UsedColRefs(), eq);
        Assert.True(prop.IsContradiction);
    }

    [Fact]
    public void JoinEliminator_EliminatesRedundantLeftJoinAndTrustedFkJoinAndRedundantDistinct()
    {
        var catalog = BuildSampleCatalog();
        catalog.AddForeignKey(new ForeignKeyRelationship(
            "FK_Orders_Regions",
            "dbo.Orders",
            "RegionCode",
            "dbo.Regions",
            "RegionCode",
            IsNotTrusted: false,
            IsDisabled: false));
        catalog.AddCheckConstraint(new CatalogCheckConstraint(
            "CK_Orders_Cat",
            "dbo.Orders",
            IsNotTrusted: false,
            IsDisabled: false,
            DefinitionText: "([CategoryCode] IN ((1), (2), (5)))"));

        var ceOptions = CardinalityModelOptions.New(170);
        var costCtx = CostModelContext.From(catalog, statementMaxDop: 1);
        var registry = EngineRuleRegistry.CreateDefault();

        var redundantLoj = CascadesEngine.Optimize(
            ParseSelect("SELECT o.OrderId FROM dbo.Orders o LEFT OUTER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode OPTION (MAXDOP 1);"),
            catalog, ceOptions, costCtx, registry);
        Assert.NotNull(redundantLoj.Plan);
        Assert.DoesNotContain("Join", redundantLoj.Plan.Signature(), StringComparison.OrdinalIgnoreCase);

        var trustedFkInner = CascadesEngine.Optimize(
            ParseSelect("SELECT o.OrderId FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode OPTION (MAXDOP 1);"),
            catalog, ceOptions, costCtx, registry);
        Assert.NotNull(trustedFkInner.Plan);
        Assert.DoesNotContain("Join", trustedFkInner.Plan.Signature(), StringComparison.OrdinalIgnoreCase);

        var trustedFkWithChildFilter = CascadesEngine.Optimize(
            ParseSelect("SELECT o.OrderId FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode WHERE o.CategoryCode = 1 OPTION (MAXDOP 1);"),
            catalog, ceOptions, costCtx, registry);
        Assert.NotNull(trustedFkWithChildFilter.Plan);
        Assert.DoesNotContain("Join", trustedFkWithChildFilter.Plan.Signature(), StringComparison.OrdinalIgnoreCase);

        var distinctPk = CascadesEngine.Optimize(
            ParseSelect("SELECT DISTINCT OrderId FROM dbo.Orders OPTION (MAXDOP 1);"),
            catalog, ceOptions, costCtx, registry);
        Assert.NotNull(distinctPk.Plan);
        Assert.DoesNotContain("Aggregate", distinctPk.Plan.Signature(), StringComparison.OrdinalIgnoreCase);

        var ckContradiction = CascadesEngine.Optimize(
            ParseSelect("SELECT OrderId FROM dbo.Orders WHERE CategoryCode = 99 OPTION (MAXDOP 1);"),
            catalog, ceOptions, costCtx, registry);
        Assert.NotNull(ckContradiction.Plan);
        Assert.Equal("Constant Scan", ckContradiction.Plan.Description);

        var topNSort = CascadesEngine.Optimize(
            ParseSelect("SELECT TOP (10) OrderId, Payload FROM dbo.Orders ORDER BY Payload OPTION (MAXDOP 1);"),
            catalog, ceOptions, costCtx, registry);
        Assert.NotNull(topNSort.Plan);
        Assert.Equal(PhysicalOperatorKind.Sort, topNSort.Plan.Kind);
        Assert.True(topNSort.Plan.Details.IsTopNSort);

        var betweenBound = SqlAlgebrizer.Bind(
            ParseSelect("SELECT OrderId FROM dbo.Orders WHERE CategoryCode BETWEEN 1.5 AND 2.5;"),
            catalog);
        var betweenProject = Assert.IsType<RelProject>(betweenBound.Root);
        var betweenSelect = Assert.IsType<RelSelect>(betweenProject.Child);
        var betweenConverted = Assert.IsType<ScaBetween>(
            ScalarTypeBinder.InsertImplicitConversions(betweenSelect.Predicate, betweenBound.ColRefs, catalog.CompatibilityLevel, catalog));
        Assert.IsType<ScaConvert>(betweenConverted.Column);
    }

    [Fact]
    public void NativeColRefCardinalityCalculators_HandleSubsumptionScalingJoinsAndGroupBy()
    {
        var catalog = BuildSampleCatalog();
        var orders = catalog.Find("dbo.Orders")!;
        var regions = catalog.Find("dbo.Regions")!;
        var newOpts = CardinalityModelOptions.New(170);
        var legacyOpts = CardinalityModelOptions.Legacy(110);

        var colTable = new ColRefTable();
        var oBindings = orders.Columns.Select(c => new ColumnBinding(c.Name, colTable.AllocateBaseColumn(orders, c, "o"))).ToList();
        var rBindings = regions.Columns.Select(c => new ColumnBinding(c.Name, colTable.AllocateBaseColumn(regions, c, "r"))).ToList();

        var oStats = EngineStatsState.FromTable(orders, oBindings, colTable, catalog, newOpts);
        var rStats = EngineStatsState.FromTable(regions, rBindings, colTable, catalog, newOpts);
        Assert.Equal(10000.0, oStats.RowCount);

        var catCol = oBindings.First(b => b.ColumnName == "CategoryCode").ColRef;
        var regCol = oBindings.First(b => b.ColumnName == "RegionCode").ColRef;
        var rRegCol = rBindings.First(b => b.ColumnName == "RegionCode").ColRef;

        var subsumed = FilterSubsumptionEngine.Normalize(
            new ScaLogical(
                LogicalBoolOp.And,
                EquatableList.Of<ScalarOp>(
                    new ScaComp(ComparisonOperator.GreaterThan, new ScaColRef(catCol), new ScaConst(2, null, false)),
                    new ScaComp(ComparisonOperator.GreaterThan, new ScaColRef(catCol), new ScaConst(5, null, false)),
                    new ScaIsNull(new ScaColRef(catCol), IsNotNull: true))), (new ScaLogical(
                LogicalBoolOp.And,
                EquatableList.Of<ScalarOp>(
                    new ScaComp(ComparisonOperator.GreaterThan, new ScaColRef(catCol), new ScaConst(2, null, false)),
                    new ScaComp(ComparisonOperator.GreaterThan, new ScaColRef(catCol), new ScaConst(5, null, false)),
                    new ScaIsNull(new ScaColRef(catCol), IsNotNull: true)))).UsedColRefs(), null);
        Assert.False(subsumed.IsContradiction);
        Assert.Single(subsumed.Conjuncts);

        var eqSkewed = new ScaComp(ComparisonOperator.Equal, new ScaColRef(catCol), new ScaConst(1, null, false));
        var (skewedRows, scaledStats) = SingleTableCeCalculator.EstimateSelect(oStats, eqSkewed, colTable, newOpts);
        Assert.Equal(10.0, skewedRows, precision: 2);
        Assert.True(scaledStats.ColumnStats[regCol].DistinctCount <= 10.0);

        var join = new RelJoin(
            new RelGet(orders, "o", EquatableList.From(oBindings.Select(b => b.ColRef)), EquatableList.From(oBindings)),
            new RelGet(regions, "r", EquatableList.From(rBindings.Select(b => b.ColRef)), EquatableList.From(rBindings)),
            JoinKind.Inner,
            EquatableList.Of(new JoinColPredicate(regCol, rRegCol, ComparisonOperator.Equal)));
        var (joinRowsNew, _) = JoinCeCalculator.EstimateJoin(oStats, rStats, join, colTable, newOpts);
        var (joinRowsLegacy, _) = JoinCeCalculator.EstimateJoin(oStats, rStats, join, colTable, legacyOpts);
        Assert.InRange(joinRowsNew, 9000.0, 11000.0);
        Assert.InRange(joinRowsLegacy, 9000.0, 11000.0);

        var (gbRows, _) = GroupByAndSetOpCeCalculator.EstimateGroupBy(oStats, [catCol], hasGroupingSets: false, newOpts);
        Assert.InRange(gbRows, 5.0, 15.0);
    }

    [Fact]
    public void ScalarTypeBinder_ValueDomainAnalyzer_And_DiagnosticsScanner_DetectLostSeeksAndPrecisionLoss()
    {
        var catalog = BuildSampleCatalog();
        var orders = catalog.Find("dbo.Orders")!;
        var colTable = new ColRefTable();
        var vcCol = colTable.AllocateComputed("vc", new SqlType(SqlTypeCategory.VarChar, Length: 20), isNullable: false);
        var nvcCol = colTable.AllocateComputed("nvc", new SqlType(SqlTypeCategory.NVarChar, Length: 50), isNullable: false);
        var decCol = colTable.AllocateComputed("dec", new SqlType(SqlTypeCategory.Decimal, Precision: 18, Scale: 4), isNullable: false);
        var dtoCol = colTable.AllocateComputed("dto", new SqlType(SqlTypeCategory.DateTimeOffset, Scale: 7), isNullable: false);
        var intCol = colTable.AllocateComputed("i", new SqlType(SqlTypeCategory.Int), isNullable: false);

        var badComp = new ScaComp(ComparisonOperator.Equal, new ScaColRef(vcCol), new ScaConst(123, new SqlType(SqlTypeCategory.Int), false));
        Assert.True(ScalarTypeBinder.HasPlanAffectingImplicitConvertOnColumn(badComp, vcCol, colTable, 170));
        var dynamicSeekComp = new ScaComp(ComparisonOperator.Equal, new ScaColRef(vcCol), new ScaConst("abc", new SqlType(SqlTypeCategory.NVarChar, Length: 10), false));
        Assert.False(ScalarTypeBinder.HasPlanAffectingImplicitConvertOnColumn(dynamicSeekComp, vcCol, colTable, 170));

        var left10 = new ScaIntrinsic("LEFT", EquatableList.Of<ScalarOp>(new ScaColRef(vcCol), new ScaConst(10, new SqlType(SqlTypeCategory.Int), false)));
        Assert.Equal(ValueLossVerdict.Safe, ValueDomainAnalyzer.EvaluateAssignment(ValueDomainAnalyzer.Analyze(left10, colTable), new SqlType(SqlTypeCategory.VarChar, Length: 10)));
        Assert.Equal(ValueLossVerdict.Safe, ValueDomainAnalyzer.EvaluateAssignment(ValueDomainAnalyzer.Analyze(new ScaColRef(intCol), colTable), new SqlType(SqlTypeCategory.VarChar, Length: 11)));
        Assert.Equal(ValueLossVerdict.UnicodeReplacement, ValueDomainAnalyzer.EvaluateAssignment(ValueDomainAnalyzer.Analyze(new ScaColRef(nvcCol), colTable), new SqlType(SqlTypeCategory.VarChar, Length: 50)));
        Assert.Equal(ValueLossVerdict.ScaleOrPrecisionLoss, ValueDomainAnalyzer.EvaluateAssignment(ValueDomainAnalyzer.Analyze(new ScaColRef(decCol), colTable), new SqlType(SqlTypeCategory.Decimal, Precision: 18, Scale: 2)));
        Assert.Equal(ValueLossVerdict.OffsetDropped, ValueDomainAnalyzer.EvaluateAssignment(ValueDomainAnalyzer.Analyze(new ScaColRef(dtoCol), colTable), new SqlType(SqlTypeCategory.DateTime2, Scale: 7)));

        var topNoOrderFindings = EngineDiagnosticsScanner.AnalyzeStatement(ParseSelect("SELECT TOP (5) OrderId FROM dbo.Orders;"), catalog);
        Assert.Contains(topNoOrderFindings, f => f.RuleCode == "top-without-order-by");

        var mergeStmt = (MergeStatement)((TSqlScript)SqlScriptParser.ParseText(
            "merge.sql",
            "MERGE dbo.Orders AS t USING dbo.Regions AS s ON t.RegionCode = s.RegionCode WHEN MATCHED THEN UPDATE SET t.CategoryCode = 1 WHEN NOT MATCHED THEN INSERT (OrderId, RegionCode, Payload) VALUES (99999, s.RegionCode, 'x');").Fragment!).Batches[0].Statements[0];
        var mergeBound = SqlAlgebrizer.Bind(mergeStmt, catalog);
        Assert.IsType<RelJoin>(mergeBound.Root);
        _ = orders;
    }

    [Fact]
    public void EngineCostingPipeline_Recoster_MigrationEvaluator_And_ParityDiagnostics_WorkEndToEnd()
    {
        var catalog = BuildSampleCatalog();
        var costCtx = CostModelContext.From(catalog, statementMaxDop: 4);
        var ce110 = CardinalityModelOptions.Legacy(110);
        var ce170 = CardinalityModelOptions.New(170);

        var scanStmt = ParseSelect("SELECT OrderId, Payload FROM dbo.Orders ORDER BY Payload;");
        var bound = SqlAlgebrizer.Bind(scanStmt, catalog);
        Assert.Equal(EngineNonParallelReason.MaxDopOne, EngineCostingPipeline.EvaluateParallelEligibility(bound.Root, catalog, costCtx with { EffectiveDop = 1 }));

        var tf8687Stmt = ParseSelect("SELECT OrderId, Payload FROM dbo.Orders OPTION (QUERYTRACEON 8687);");
        var tfBound = SqlAlgebrizer.Bind(tf8687Stmt, catalog);
        Assert.Equal(EngineNonParallelReason.TraceFlag8687, EngineCostingPipeline.EvaluateParallelEligibility(tfBound.Root, catalog, costCtx, tfBound.QueryHints));

        var optResult = CascadesEngine.Optimize(scanStmt, catalog, ce170, costCtx with { EffectiveDop = 1 });
        Assert.NotNull(optResult.Plan);
        var rowGoalPlan = EngineCostingPipeline.ApplyRowGoal(optResult.Plan!, 10.0, costCtx with { EffectiveDop = 1 });
        Assert.True(rowGoalPlan.Cost.SubtreeCost <= optResult.Plan.Cost.SubtreeCost);

        var resSummary = EngineCostingPipeline.ComputeResourceSummary(optResult.Plan, costCtx with { EffectiveDop = 1 });
        Assert.True(resSummary.CompiledMemoryGrantKb > 0.0);
        var grantSpec = EngineMemoryGrantModel.ComputeTreeGrant(optResult.Plan, costCtx with { EffectiveDop = 1 });
        Assert.True(grantSpec.DesiredMemoryKb <= grantSpec.MaxGrantKb);

        var audit = EngineOperatorCostVerifier.AuditPlan(optResult.Plan, costCtx with { EffectiveDop = 1 });
        Assert.True(audit.IsConsistent);

        var inflated = new EmpiricalCardinalityContext(
            TableRowOverrides: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["dbo.Orders"] = 500_000.0 });
        var recosted = EnginePlanRecoster.Recost(optResult.Plan, inflated, costCtx with { EffectiveDop = 1 });
        Assert.True(recosted.Cost.SubtreeCost > optResult.Plan.Cost.SubtreeCost);

        var cat110 = catalog.WithOptimizerEnvironment(
            SilentScan.Core.Common.OptimizerEnvironment.From(catalog).Retarget(110, true, ignoreStatementPins: false));
        var upgradeReport = CompatibilityUpgradeAdvisor.AnalyzeUpgrade(
            [("q1.sql", ParseSelect("SELECT OrderId FROM dbo.Orders WHERE CategoryCode = 5 AND RegionCode = 1;"))],
            cat110,
            targetCompatibilityLevel: 170);
        Assert.Equal(1, upgradeReport.PlanMigrations.Coverage.ModeledStatements);

        var cand170 = CascadesEngine.Optimize(ParseSelect("SELECT OrderId FROM dbo.Orders WHERE CategoryCode = 5;"), catalog, ce170, costCtx with { EffectiveDop = 1 });
        var cand110 = CascadesEngine.Optimize(ParseSelect("SELECT OrderId FROM dbo.Orders WHERE CategoryCode = 5;"), catalog, ce110, costCtx with { EffectiveDop = 1 });
        var entry = EngineParityDiagnostics.ComparePlans("q1", cand110, cand170, costCtx with { EffectiveDop = 1 });
        var report = EngineParityDiagnostics.BuildReport([entry]);
        Assert.Contains("Plan Comparison:", EngineParityDiagnostics.RenderSummary(report));

        var moduleScan = ModuleUpgradeScanner.ScanScript(
            "dbo.usp_Sample.sql",
            "SELECT TOP (5) OrderId FROM dbo.Orders; SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode = 5;",
            cat110,
            targetCompatibilityLevel: 170);
        Assert.Equal(2, moduleScan.Statements.Count);
        Assert.True(moduleScan.PrecisionFindingCount >= 1);
    }

    [Fact]
    public void AlgebrizerAndRules_HandleRecursiveCtePivotUnpivotInlineTvfOrderByAndSargability()
    {
        var catalog = BuildSampleCatalog();
        catalog.AddTableValuedFunctionKind("dbo.fn_OrdersByRegion", TableValuedFunctionKind.Inline);
        catalog.AddTableValuedFunctionDefinitionText(
            "dbo.fn_OrdersByRegion",
            "CREATE FUNCTION dbo.fn_OrdersByRegion (@RegionCode INT) RETURNS TABLE AS RETURN (SELECT OrderId, RegionCode, Payload FROM dbo.Orders WHERE RegionCode = @RegionCode);");

        var ce170 = CardinalityModelOptions.New(170);
        var costCtx = CostModelContext.From(catalog, statementMaxDop: 4);
        var registry = EngineRuleRegistry.CreateDefault();

        var recSql = "WITH cte AS (SELECT OrderId, RegionCode FROM dbo.Orders WHERE OrderId = 1 UNION ALL SELECT o.OrderId, o.RegionCode FROM dbo.Orders o INNER JOIN cte c ON o.RegionCode = c.OrderId) SELECT OrderId, RegionCode FROM cte OPTION (MAXDOP 1);";
        var recBound = SqlAlgebrizer.Bind(ParseSelect(recSql), catalog);
        Assert.True(ContainsRelSpool(recBound.Root));
        var recOpt = CascadesEngine.Optimize(ParseSelect(recSql), catalog, ce170, costCtx with { EffectiveDop = 1 }, registry);
        Assert.False(recOpt.IsUnmodeled);
        Assert.NotNull(recOpt.Plan);
        Assert.Equal(PhysicalOperatorKind.TableSpool, recOpt.Plan!.Kind);
        Assert.Contains("Spool", recOpt.Plan!.Signature(), StringComparison.OrdinalIgnoreCase);

        var pivotSql = "SELECT RegionCode, [1], [2] FROM (SELECT RegionCode, CategoryCode, OrderId FROM dbo.Orders) src PIVOT (COUNT(OrderId) FOR CategoryCode IN ([1], [2])) p OPTION (MAXDOP 1);";
        var pivotBound = SqlAlgebrizer.Bind(ParseSelect(pivotSql), catalog);
        Assert.False(pivotBound.Root is RelUnmodeled);
        var pivotOpt = CascadesEngine.Optimize(ParseSelect(pivotSql), catalog, ce170, costCtx with { EffectiveDop = 1 }, registry);
        Assert.NotNull(pivotOpt.Plan);

        var unpivotSql = "SELECT OrderId, ColName, ColVal FROM (SELECT OrderId, RegionCode, CategoryCode FROM dbo.Orders) src UNPIVOT (ColVal FOR ColName IN (RegionCode, CategoryCode)) u OPTION (MAXDOP 1);";
        var unpivotBound = SqlAlgebrizer.Bind(ParseSelect(unpivotSql), catalog);
        Assert.False(unpivotBound.Root is RelUnmodeled);
        var unpivotOpt = CascadesEngine.Optimize(ParseSelect(unpivotSql), catalog, ce170, costCtx with { EffectiveDop = 1 }, registry);
        Assert.NotNull(unpivotOpt.Plan);

        var tvfSql = "SELECT OrderId, Payload FROM dbo.fn_OrdersByRegion(3) OPTION (MAXDOP 1);";
        var tvfOpt = CascadesEngine.Optimize(ParseSelect(tvfSql), catalog, ce170, costCtx with { EffectiveDop = 1 }, registry);
        Assert.False(tvfOpt.IsUnmodeled);
        Assert.NotNull(tvfOpt.Plan);
        Assert.Contains("Seek", tvfOpt.Plan!.Signature(), StringComparison.OrdinalIgnoreCase);

        var scalarSubqSql = "SELECT r.RegionCode, (SELECT COUNT(*) FROM dbo.Orders o WHERE o.RegionCode = r.RegionCode) AS Cnt FROM dbo.Regions r OPTION (MAXDOP 1);";
        var scalarSubqBound = SqlAlgebrizer.Bind(ParseSelect(scalarSubqSql), catalog);
        var scalarSubqNorm = QueryNormalizer.Normalize(scalarSubqBound.Root, scalarSubqBound.ColRefs, catalog);
        var loweredJoin = FindFirstJoin(scalarSubqNorm);
        Assert.NotNull(loweredJoin);
        Assert.Equal(JoinKind.LeftOuter, loweredJoin!.Kind);
        Assert.True(loweredJoin.IsApply);

        var notInSql = "SELECT r.RegionCode FROM dbo.Regions r WHERE r.RegionCode NOT IN (SELECT o.CategoryCode FROM dbo.Orders o) OPTION (MAXDOP 1);";
        var notInBound = SqlAlgebrizer.Bind(ParseSelect(notInSql), catalog);
        var notInNorm = QueryNormalizer.Normalize(notInBound.Root, notInBound.ColRefs, catalog);
        var antiJoin = FindFirstJoin(notInNorm);
        Assert.NotNull(antiJoin);
        Assert.Equal(JoinKind.LeftAntiSemi, antiJoin!.Kind);
        Assert.True(antiJoin.IsNullAware);

        var ordSql = "SELECT OrderId, Payload FROM dbo.Orders ORDER BY 1 DESC OPTION (MAXDOP 1);";
        var ordBound = SqlAlgebrizer.Bind(ParseSelect(ordSql), catalog);
        Assert.IsType<RelSort>(ordBound.Root);
        var ordSort = (RelSort)ordBound.Root;
        Assert.Single(ordSort.OrderBy);
        Assert.True(ordSort.OrderBy[0].Descending);

        var isNullSeekSql = "SELECT CategoryCode, OrderId FROM dbo.Orders WHERE CategoryCode IS NULL OPTION (MAXDOP 1);";
        var isNullSeekOpt = CascadesEngine.Optimize(ParseSelect(isNullSeekSql), catalog, ce170, costCtx with { EffectiveDop = 1 }, registry);
        Assert.Equal(PhysicalOperatorKind.IndexSeek, isNullSeekOpt.Plan!.Kind);

        var orSameColSql = "SELECT CategoryCode, OrderId FROM dbo.Orders WHERE CategoryCode = 1 OR CategoryCode = 2 OPTION (MAXDOP 1);";
        var orSameColOpt = CascadesEngine.Optimize(ParseSelect(orSameColSql), catalog, ce170, costCtx with { EffectiveDop = 1 }, registry);
        Assert.Equal(PhysicalOperatorKind.IndexSeek, orSameColOpt.Plan!.Kind);

        var distinctAggSql = "SELECT RegionCode, COUNT(DISTINCT CategoryCode) AS DistCat FROM dbo.Orders GROUP BY RegionCode OPTION (MAXDOP 1);";
        var distinctAggBound = SqlAlgebrizer.Bind(ParseSelect(distinctAggSql), catalog);
        var gbOp = FindFirstGroupBy(distinctAggBound.Root);
        Assert.NotNull(gbOp);
        Assert.NotNull(gbOp!.DistinctAggCols);
        Assert.Single(gbOp.DistinctAggCols!);

        var topProjSql = "SELECT TOP (10) OrderId, RegionCode + 1 AS NextRegion FROM dbo.Orders ORDER BY OrderId OPTION (MAXDOP 1);";
        var topProjOpt = CascadesEngine.Optimize(ParseSelect(topProjSql), catalog, ce170, costCtx with { EffectiveDop = 1 }, registry);
        Assert.NotNull(topProjOpt.Plan);

        var topUnionSql = "SELECT TOP (5) OrderId FROM (SELECT OrderId FROM dbo.Orders UNION ALL SELECT RegionCode FROM dbo.Regions) u OPTION (MAXDOP 1);";
        var topUnionOpt = CascadesEngine.Optimize(ParseSelect(topUnionSql), catalog, ce170, costCtx with { EffectiveDop = 1 }, registry);
        Assert.NotNull(topUnionOpt.Plan);
        Assert.Equal(PhysicalOperatorKind.Top, topUnionOpt.Plan!.Kind);

        var safeLeftExpr = ParseScalarExpression("LEFT(N'abcdef', 3)");
        var targetVarchar5 = new SqlType(SqlTypeCategory.VarChar, Length: 5, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"));
        var sourceNVarChar50 = new SqlType(SqlTypeCategory.NVarChar, Length: 50, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"));
        Assert.Null(SilentScan.Core.Rules.WriteLossClassifier.Classify(targetVarchar5, sourceNVarChar50, safeLeftExpr, isVariableTarget: false));

        var unsafeUnicodeExpr = ParseScalarExpression("N'αβγ'");
        Assert.Equal(
            SilentScan.Core.Predicates.WriteLossKind.UnicodeToNonUnicodeReplacement,
            SilentScan.Core.Rules.WriteLossClassifier.Classify(targetVarchar5, sourceNVarChar50, unsafeUnicodeExpr, isVariableTarget: false));

        var praResult = PlanRegressionAnalyzer.AnalyzeStatement(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode = 5 OPTION (MAXDOP 1);"),
            catalog,
            new PlanRegressionRequest("pra.sql", ce170, ce170));
        Assert.NotEqual(PlanMigrationVerdict.Unmodeled, praResult.Verdict);
    }

    private static ScalarExpression ParseScalarExpression(string exprSql)
    {
        var parsed = SqlScriptParser.ParseText("expr.sql", $"SELECT {exprSql};");
        Assert.False(parsed.HasErrors);
        var select = Assert.IsType<SelectStatement>(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
        var spec = Assert.IsType<QuerySpecification>(select.QueryExpression);
        var elem = Assert.IsType<SelectScalarExpression>(spec.SelectElements[0]);
        return elem.Expression;
    }

    private static bool ContainsRelSpool(RelOp op) => op switch
    {
        RelSpool => true,
        RelSelect s => ContainsRelSpool(s.Child),
        RelProject p => ContainsRelSpool(p.Child),
        RelSort so => ContainsRelSpool(so.Child),
        RelTop t => ContainsRelSpool(t.Child),
        RelGroupBy g => ContainsRelSpool(g.Child),
        RelJoin j => ContainsRelSpool(j.Left) || ContainsRelSpool(j.Right),
        RelUnionAll u => ContainsRelSpool(u.Left) || ContainsRelSpool(u.Right),
        _ => false,
    };

    private static RelGroupBy? FindFirstGroupBy(RelOp op) => op switch
    {
        RelGroupBy g => g,
        RelSelect s => FindFirstGroupBy(s.Child),
        RelProject p => FindFirstGroupBy(p.Child),
        RelSort so => FindFirstGroupBy(so.Child),
        RelTop t => FindFirstGroupBy(t.Child),
        _ => null,
    };

    private static RelJoin? FindFirstJoin(RelOp op) => op switch
    {
        RelJoin j => j,
        RelSelect s => FindFirstJoin(s.Child),
        RelProject p => FindFirstJoin(p.Child),
        RelSort so => FindFirstJoin(so.Child),
        RelTop t => FindFirstJoin(t.Child),
        RelGroupBy g => FindFirstJoin(g.Child),
        _ => null,
    };

    [Fact]
    public void EngineCardinalityBridge_PreservesNullSafeAndIsNotFlags()
    {
        var strType = new SqlType(SqlTypeCategory.VarChar, Length: 20);
        var intType = new SqlType(SqlTypeCategory.Int);
        var table = new CatalogTable(
            SchemaName: "dbo",
            Name: "T",
            Kind: CatalogTableKind.Table,
            Columns:
            [
                new CatalogColumn("c", strType, true, false, false, false),
                new CatalogColumn("n", intType, true, false, false, false),
            ],
            Indexes: [],
            SourcePath: "dbo.T",
            SourceLine: 0);
        var colRefs = new ColRefTable();
        var col = colRefs.AllocateBaseColumn(table, table.FindColumn("c")!, "c");

        var cmp = (ColumnComparisonPredicate)EngineCardinalityBridge.ToFilterPredicate(
            new ScaComp(ComparisonOperator.Equal, new ScaColRef(col), new ScaConst("a", strType, false), IsNullSafe: true),
            colRefs)!;
        Assert.False(cmp.IsUnknownVariable);
        Assert.True(cmp.IsDistinctFrom);

        var inList = (ColumnInListPredicate)EngineCardinalityBridge.ToFilterPredicate(
            new ScaInList(new ScaColRef(col), EquatableList.Of<ScalarOp>(new ScaConst("a", strType, false)), IsNot: true),
            colRefs)!;
        Assert.False(inList.HasUnknownVariables);
        Assert.True(inList.IsNot);

        var like = (ColumnLikePredicate)EngineCardinalityBridge.ToFilterPredicate(
            new ScaLike(new ScaColRef(col), new ScaConst("%a%", strType, false), IsNot: true),
            colRefs)!;
        Assert.False(like.IsUnknownPattern);
        Assert.True(like.IsNot);

        var nCol = colRefs.AllocateBaseColumn(table, table.FindColumn("n")!, "n");
        var notBtw = EngineCardinalityBridge.ToFilterPredicate(
            new ScaBetween(new ScaColRef(nCol), new ScaConst(1, intType, false), new ScaConst(10, intType, false), IsNot: true),
            colRefs)!;
        var orBtw = Assert.IsType<OrFilterPredicate>(notBtw);
        Assert.Equal(2, orBtw.Children.Count);
    }

    [Fact]
    public void FilterSubsumptionEngine_DoesNotDeleteUnmodeledPredicateAlongsideEquality()
    {
        var strType = new SqlType(SqlTypeCategory.VarChar, Length: 20);
        var col = new ColRefId(0);
        var eq = new ScaComp(ComparisonOperator.Equal, new ScaColRef(col), new ScaConst("abc", strType, false));
        var like = new ScaLike(new ScaColRef(col), new ScaConst("%b%", strType, false), IsNot: false);

        var normalized = FilterSubsumptionEngine.Normalize(
            new ScaLogical(LogicalBoolOp.And, EquatableList.Of<ScalarOp>(eq, like)), (new ScaLogical(LogicalBoolOp.And, EquatableList.Of<ScalarOp>(eq, like))).UsedColRefs(), null);

        Assert.False(normalized.IsContradiction);
        Assert.Equal(2, normalized.Conjuncts.Count);
        Assert.Contains(eq, normalized.Conjuncts);
        Assert.Contains(like, normalized.Conjuncts);
    }

    [Fact]
    public void ConstraintProperty_ExtractsNegatedAndColumnToColumnConstraints()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var a = new ColRefId(0);
        var b = new ColRefId(1);

        var notNull = ConstraintProperty.ExtractFromScalar(
            new ScaLogical(LogicalBoolOp.Not, EquatableList.Of<ScalarOp>(new ScaIsNull(new ScaColRef(a), IsNotNull: false))), (new ScaLogical(LogicalBoolOp.Not, EquatableList.Of<ScalarOp>(new ScaIsNull(new ScaColRef(a), IsNotNull: false)))).UsedColRefs());
        Assert.False(notNull.GetDomain(a).AllowsNull);

        var notLt = ConstraintProperty.ExtractFromScalar(
            new ScaLogical(LogicalBoolOp.Not, EquatableList.Of<ScalarOp>(new ScaComp(ComparisonOperator.LessThan, new ScaColRef(a), new ScaConst(5, intType, false)))), (new ScaLogical(LogicalBoolOp.Not, EquatableList.Of<ScalarOp>(new ScaComp(ComparisonOperator.LessThan, new ScaColRef(a), new ScaConst(5, intType, false))))).UsedColRefs());
        var ge = ConstraintProperty.ExtractFromScalar(new ScaComp(ComparisonOperator.GreaterThanOrEqual, new ScaColRef(a), new ScaConst(5, intType, false)), (new ScaComp(ComparisonOperator.GreaterThanOrEqual, new ScaColRef(a), new ScaConst(5, intType, false))).UsedColRefs());
        Assert.True(notLt.Implies(ge));
        Assert.True(ge.Implies(notLt));

        var colEq = ConstraintProperty.ExtractFromScalar(new ScaComp(ComparisonOperator.Equal, new ScaColRef(a), new ScaColRef(b)), (new ScaComp(ComparisonOperator.Equal, new ScaColRef(a), new ScaColRef(b))).UsedColRefs());
        Assert.False(colEq.GetDomain(a).AllowsNull);
        Assert.False(colEq.GetDomain(b).AllowsNull);
    }

    [Fact]
    public void QueryNormalizer_GuardsUnsafeProjectPushdown_AndSimplifiesOuterJoinAfterPushdown()
    {
        var catalog = BuildSampleCatalog();
        var orders = catalog.Find("dbo.Orders")!;
        var regions = catalog.Find("dbo.Regions")!;
        var colTable = new ColRefTable();

        var oIdCol = orders.FindColumn("OrderId")!;
        var oRegCol = orders.FindColumn("RegionCode")!;
        var rCodeCol = regions.FindColumn("RegionCode")!;
        var rNameCol = regions.FindColumn("RegionName")!;

        var oId = colTable.AllocateBaseColumn(orders, oIdCol, "o");
        var oReg = colTable.AllocateBaseColumn(orders, oRegCol, "o");
        var rCode = colTable.AllocateBaseColumn(regions, rCodeCol, "r");
        var rName = colTable.AllocateBaseColumn(regions, rNameCol, "r");
        var randCol = colTable.AllocateComputed("randVal", new SqlType(SqlTypeCategory.Float), false);

        var oGet = new RelGet(orders, "o", EquatableList.Of(oId, oReg),
            EquatableList.Of(new ColumnBinding("OrderId", oId), new ColumnBinding("RegionCode", oReg)));
        var rGet = new RelGet(regions, "r", EquatableList.Of(rCode, rName),
            EquatableList.Of(new ColumnBinding("RegionCode", rCode), new ColumnBinding("RegionName", rName)));

        var projWithRand = new RelProject(
            oGet,
            EquatableList.Of(randCol, oId),
            EquatableList.Of(new ProjectAssignment(randCol, new ScaIntrinsic("RAND", EquatableList<ScalarOp>.Empty))));
        var unsafeSelect = new RelSelect(
            projWithRand,
            new ScaComp(ComparisonOperator.GreaterThan, new ScaColRef(randCol), new ScaConst(0.5, new SqlType(SqlTypeCategory.Float), false)));

        var normalizedUnsafe = QueryNormalizer.Normalize(unsafeSelect, colTable, catalog);
        Assert.IsType<RelSelect>(normalizedUnsafe);
        Assert.IsType<RelProject>(((RelSelect)normalizedUnsafe).Child);

        var loj = new RelJoin(oGet, rGet, JoinKind.LeftOuter, EquatableList.Of(new JoinColPredicate(oReg, rCode, ComparisonOperator.Equal)));
        var projOverLoj = new RelProject(
            loj,
            EquatableList.Of(oId, rName),
            EquatableList<ProjectAssignment>.Empty);
        var filterOverProj = new RelSelect(
            projOverLoj,
            new ScaComp(ComparisonOperator.Equal, new ScaColRef(rName), new ScaConst("East", new SqlType(SqlTypeCategory.VarChar, Length: 50), false)));

        var normalizedLoj = QueryNormalizer.Normalize(filterOverProj, colTable, catalog);
        var projResult = Assert.IsType<RelProject>(normalizedLoj);
        var simplifiedJoin = Assert.IsType<RelJoin>(projResult.Child);
        Assert.Equal(JoinKind.Inner, simplifiedJoin.Kind);
    }

    [Fact]
    public void JoinEliminator_EmptyOuterRightSide_PreservesRequiredRightColumnsAsNullProjections()
    {
        var catalog = new DatabaseCatalog();
        var tLeft = new CatalogTable("dbo", "L", CatalogTableKind.Table,
            [new CatalogColumn("Id", new SqlType(SqlTypeCategory.Int), false, false, false, false)], [], "test.sql", 1);
        var tRight = new CatalogTable("dbo", "R", CatalogTableKind.Table,
            [new CatalogColumn("Id", new SqlType(SqlTypeCategory.Int), false, false, false, false),
             new CatalogColumn("Val", new SqlType(SqlTypeCategory.VarChar, Length: 20), true, false, false, false)], [], "test.sql", 1);
        catalog.AddOrReplace(tLeft);
        catalog.AddOrReplace(tRight);

        var colTable = new ColRefTable();
        var lId = colTable.AllocateBaseColumn(tLeft, tLeft.Columns[0], "l");
        var rId = colTable.AllocateBaseColumn(tRight, tRight.Columns[0], "r");
        var rVal = colTable.AllocateBaseColumn(tRight, tRight.Columns[1], "r");

        var lGet = new RelGet(tLeft, "l", EquatableList.Of(lId), EquatableList.Of(new ColumnBinding("Id", lId)));
        var emptyRight = new RelConstTableGet(0, EquatableList.Of(rId, rVal));
        var loj = new RelJoin(lGet, emptyRight, JoinKind.LeftOuter, EquatableList.Of(new JoinColPredicate(lId, rId, ComparisonOperator.Equal)));
        var proj = new RelProject(loj, EquatableList.Of(lId, rVal), EquatableList<ProjectAssignment>.Empty);

        var eliminated = JoinEliminator.Eliminate(proj, colTable, catalog);
        var innerChild = ((RelProject)eliminated).Child;
        var innerProps = LogicalPropertyDeriver.Derive(innerChild, colTable);
        Assert.True(innerProps.OutputCols.Contains(lId));
        Assert.True(innerProps.OutputCols.Contains(rVal));
    }

    [Fact]
    public void ApplyDecorrelationRule_PreservesOuterRelProject()
    {
        var catalog = new DatabaseCatalog();
        var tLeft = new CatalogTable("dbo", "L", CatalogTableKind.Table,
            [new CatalogColumn("Id", new SqlType(SqlTypeCategory.Int), false, false, false, false)], [], "test.sql", 1);
        var tRight = new CatalogTable("dbo", "R", CatalogTableKind.Table,
            [new CatalogColumn("Id", new SqlType(SqlTypeCategory.Int), false, false, false, false),
             new CatalogColumn("Flag", new SqlType(SqlTypeCategory.Int), false, false, false, false)], [], "test.sql", 1);
        catalog.AddOrReplace(tLeft);
        catalog.AddOrReplace(tRight);

        var colTable = new ColRefTable();
        var lId = colTable.AllocateBaseColumn(tLeft, tLeft.Columns[0], "l");
        var rId = colTable.AllocateBaseColumn(tRight, tRight.Columns[0], "r");
        var rFlag = colTable.AllocateBaseColumn(tRight, tRight.Columns[1], "r");
        var computed = colTable.AllocateComputed("c", new SqlType(SqlTypeCategory.Int), false);

        var lGet = new RelGet(tLeft, "l", EquatableList.Of(lId), EquatableList.Of(new ColumnBinding("Id", lId)));
        var rGet = new RelGet(tRight, "r", EquatableList.Of(rId, rFlag),
            EquatableList.Of(new ColumnBinding("Id", rId), new ColumnBinding("Flag", rFlag)));
        var rSel = new RelSelect(rGet, new ScaComp(ComparisonOperator.Equal, new ScaColRef(lId), new ScaColRef(rId)));
        var rProj = new RelProject(rSel, EquatableList.Of(computed),
            EquatableList.Of(new ProjectAssignment(computed, new ScaColRef(rFlag))));
        var apply = new RelJoin(lGet, rProj, JoinKind.LeftOuter, EquatableList<JoinColPredicate>.Empty, IsApply: true);

        var ceOpts = CardinalityModelOptions.New(160);
        var memo = new EngineMemo(colTable, catalog);
        var rootGroupId = memo.InsertRelOp(apply, ceOpts);
        var rootExpr = memo.GetGroup(rootGroupId).Expressions[0];
        var ctx = new EngineRuleContext(
            memo,
            rootGroupId,
            EngineStages.Search1,
            new SearchSettings(ceOpts, CostModelContext.Serial(160)),
            new RequiredProperties(EquatableList<ColRefSortKey>.Empty, false),
            new SearchSwitches(true, true, false, true, true, true),
            (_, _) => null);

        var substitutes = new ApplyDecorrelationRule().Apply(rootExpr, ctx).ToList();
        Assert.NotEmpty(substitutes);
        foreach (var sub in substitutes)
        {
            var newRightId = sub.LogicalExpr!.ChildGroupIds[1];
            var newRightProps = memo.GetGroup(newRightId).Properties;
            Assert.True(newRightProps.OutputCols.Contains(computed));
        }
    }

    [Fact]
    public void GbAggBeforeJoinRule_SkipsJoinWithResidualPredicate()
    {
        var catalog = new DatabaseCatalog();
        var tLeft = new CatalogTable("dbo", "L", CatalogTableKind.Table,
            [new CatalogColumn("Id", new SqlType(SqlTypeCategory.Int), false, false, false, false)], [], "test.sql", 1);
        var tRight = new CatalogTable("dbo", "R", CatalogTableKind.Table,
            [new CatalogColumn("Id", new SqlType(SqlTypeCategory.Int), false, false, false, false),
             new CatalogColumn("Extra", new SqlType(SqlTypeCategory.Int), false, false, false, false)], [], "test.sql", 1);
        catalog.AddOrReplace(tLeft);
        catalog.AddOrReplace(tRight);

        var colTable = new ColRefTable();
        var lId = colTable.AllocateBaseColumn(tLeft, tLeft.Columns[0], "l");
        var rId = colTable.AllocateBaseColumn(tRight, tRight.Columns[0], "r");
        var rExtra = colTable.AllocateBaseColumn(tRight, tRight.Columns[1], "r");

        var lGet = new RelGet(tLeft, "l", EquatableList.Of(lId), EquatableList.Of(new ColumnBinding("Id", lId)));
        var rGet = new RelGet(tRight, "r", EquatableList.Of(rId, rExtra),
            EquatableList.Of(new ColumnBinding("Id", rId), new ColumnBinding("Extra", rExtra)));
        var join = new RelJoin(lGet, rGet, JoinKind.Inner,
            EquatableList.Of(new JoinColPredicate(lId, rId, ComparisonOperator.Equal)),
            ResidualPredicate: new ScaComp(ComparisonOperator.GreaterThan, new ScaColRef(rExtra), new ScaColRef(lId)));
        var gb = new RelGroupBy(join, EquatableList.Of(lId), EquatableList.Of(lId), HasAggregateExpressions: true);

        var ceOpts = CardinalityModelOptions.New(160);
        var memo = new EngineMemo(colTable, catalog);
        var rootGroupId = memo.InsertRelOp(gb, ceOpts);
        var rootExpr = memo.GetGroup(rootGroupId).Expressions[0];
        var ctx = new EngineRuleContext(
            memo,
            rootGroupId,
            EngineStages.Search1,
            new SearchSettings(ceOpts, CostModelContext.Serial(160)),
            new RequiredProperties(EquatableList<ColRefSortKey>.Empty, false),
            new SearchSwitches(true, true, false, true, true, true),
            (_, _) => null);

        var substitutes = new GbAggBeforeJoinRule().Apply(rootExpr, ctx).ToList();
        Assert.Empty(substitutes);
    }

    [Fact]
    public void LogicalPropertyDeriver_AndQueryNormalizer_PropagateResidualAndProjectEquivalence_PushGroupByFilter_AndPruneUnusedAssignments()
    {
        var catalog = BuildSampleCatalog();
        var orders = catalog.Find("dbo.Orders")!;
        var regions = catalog.Find("dbo.Regions")!;
        var colTable = new ColRefTable();
        var oId = colTable.AllocateBaseColumn(orders, orders.Columns[0], "o");
        var oReg = colTable.AllocateBaseColumn(orders, orders.Columns[2], "o");
        var rCode = colTable.AllocateBaseColumn(regions, regions.Columns[0], "r");
        var unusedComp = colTable.AllocateComputed("unused", new SqlType(SqlTypeCategory.Int), false);
        var aliasReg = colTable.AllocateComputed("aliasReg", new SqlType(SqlTypeCategory.Int), false);

        var oGet = new RelGet(orders, "o", EquatableList.Of(oId, oReg),
            EquatableList.Of(new ColumnBinding("OrderId", oId), new ColumnBinding("RegionCode", oReg)));
        var rGet = new RelGet(regions, "r", EquatableList.Of(rCode),
            EquatableList.Of(new ColumnBinding("RegionCode", rCode)));

        var joinWithResidualEq = new RelJoin(oGet, rGet, JoinKind.Inner, EquatableList<JoinColPredicate>.Empty,
            ResidualPredicate: new ScaComp(ComparisonOperator.Equal, new ScaColRef(oReg), new ScaColRef(rCode)));
        var joinProps = LogicalPropertyDeriver.Derive(joinWithResidualEq, colTable);
        Assert.True(joinProps.EquivalenceClasses.AreEquivalent(oReg, rCode));

        var projEq = new RelProject(oGet, EquatableList.Of(oId, aliasReg, unusedComp),
            EquatableList.Of(
                new ProjectAssignment(aliasReg, new ScaColRef(oReg)),
                new ProjectAssignment(unusedComp, new ScaConst(42, new SqlType(SqlTypeCategory.Int), false))));
        var projProps = LogicalPropertyDeriver.Derive(projEq, colTable);
        Assert.True(projProps.EquivalenceClasses.AreEquivalent(aliasReg, oReg));

        var gb = new RelGroupBy(oGet, EquatableList.Of(oReg), EquatableList.Of(oReg), HasAggregateExpressions: true);
        var having = new RelSelect(gb, new ScaComp(ComparisonOperator.Equal, new ScaColRef(oReg), new ScaConst(5, new SqlType(SqlTypeCategory.Int), false)));
        var pushedGb = Assert.IsType<RelGroupBy>(QueryNormalizer.Normalize(having, colTable, catalog));
        Assert.IsType<RelSelect>(pushedGb.Child);

        var topProj = new RelProject(projEq, EquatableList.Of(oId), EquatableList<ProjectAssignment>.Empty);
        var pruned = Assert.IsType<RelProject>(QueryNormalizer.Normalize(topProj, colTable, catalog));
        var prunedInner = Assert.IsType<RelProject>(pruned.Child);
        Assert.DoesNotContain(prunedInner.Assignments, a => a.OutputCol == unusedComp);
    }

    [Fact]
    public void JoinEliminator_DoesNotEliminateLeftJoinWhenRightColumnIsUsedInAggregate()
    {
        var catalog = BuildSampleCatalog();
        var stmt = ParseSelect("SELECT o.OrderId, COUNT(r.RegionName) AS C FROM dbo.Orders o LEFT JOIN dbo.Regions r ON o.RegionCode = r.RegionCode GROUP BY o.OrderId;");
        var bound = SqlAlgebrizer.Bind(stmt, catalog);
        var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog);

        var props = LogicalPropertyDeriver.Derive(normalized, bound.ColRefs);
        Assert.Contains(props.Tables, t => t.QualifiedName == "dbo.Regions");
    }

    [Fact]
    public void ConstraintDomainAndProperty_HandleNotInNullContradictionAndConstComparison()
    {
        var notInNull = ConstraintDomain.FromInList([1, null], isNot: true);
        Assert.True(notInNull.IsContradiction);

        var col = new ColRefId(1);
        var constFalse = new ScaComp(ComparisonOperator.Equal, new ScaConst(1, new SqlType(SqlTypeCategory.Int), false), new ScaConst(2, new SqlType(SqlTypeCategory.Int), false));
        Assert.True(ConstraintProperty.ExtractFromScalar(constFalse, constFalse.UsedColRefs()).IsContradiction);

        var likeProp = ConstraintProperty.ExtractFromScalar(new ScaLike(new ScaColRef(col), new ScaConst("abc%", new SqlType(SqlTypeCategory.VarChar), false), IsNot: false), (new ScaLike(new ScaColRef(col), new ScaConst("abc%", new SqlType(SqlTypeCategory.VarChar), false), IsNot: false)).UsedColRefs());
        Assert.False(likeProp.GetDomain(col).AllowsNull);
    }

    [Fact]
    public void LogicalPropertiesAndDeriver_RecognizeMaxCardOneEquivalenceParamsAndIsNullKeys()
    {
        var catalog = BuildSampleCatalog();
        var orders = catalog.Find("dbo.Orders")!;
        var regions = catalog.Find("dbo.Regions")!;
        var colTable = new ColRefTable();
        var oId = colTable.AllocateBaseColumn(orders, orders.Columns[0], "o");
        var oReg = colTable.AllocateBaseColumn(orders, orders.Columns[2], "o");
        var rCode = colTable.AllocateBaseColumn(regions, regions.Columns[0], "r");
        var aliasId = colTable.AllocateComputed("aliasId", new SqlType(SqlTypeCategory.Int), false);

        var oGet = new RelGet(orders, "o", EquatableList.Of(oId, oReg),
            EquatableList.Of(new ColumnBinding("OrderId", oId), new ColumnBinding("RegionCode", oReg)));
        var rGet = new RelGet(regions, "r", EquatableList.Of(rCode),
            EquatableList.Of(new ColumnBinding("RegionCode", rCode)));

        var paramSel = new RelSelect(oGet, new ScaComp(ComparisonOperator.Equal, new ScaColRef(oId), new ScaParam("@p", new SqlType(SqlTypeCategory.Int))));
        Assert.Equal(1L, LogicalPropertyDeriver.Derive(paramSel, colTable).MaxCardinality);

        var isNullSel = new RelSelect(oGet, new ScaIsNull(new ScaColRef(oId), IsNotNull: false));
        Assert.Equal(0L, LogicalPropertyDeriver.Derive(isNullSel, colTable).MaxCardinality);

        var nullableCatalog = CatalogBuilder.Build([SqlScriptParser.ParseText("nullable.sql", "CREATE TABLE dbo.NullableU (U INT NULL UNIQUE);")]);
        var nullableTable = nullableCatalog.Find("dbo.NullableU")!;
        var uCol = colTable.AllocateBaseColumn(nullableTable, nullableTable.Columns[0], "u");
        var uGet = new RelGet(nullableTable, "u", EquatableList.Of(uCol), EquatableList.Of(new ColumnBinding("U", uCol)));
        var uNullSel = new RelSelect(uGet, new ScaIsNull(new ScaColRef(uCol), IsNotNull: false));
        Assert.Equal(1L, LogicalPropertyDeriver.Derive(uNullSel, colTable).MaxCardinality);

        var eqSel = new RelSelect(
            new RelProject(oGet, EquatableList.Of(oId, aliasId), EquatableList.Of(new ProjectAssignment(aliasId, new ScaColRef(oId)))),
            new ScaComp(ComparisonOperator.Equal, new ScaColRef(aliasId), new ScaConst(1, new SqlType(SqlTypeCategory.Int), false)));
        var eqProps = LogicalPropertyDeriver.Derive(eqSel, colTable);
        Assert.Equal(1L, eqProps.MaxCardinality);
        Assert.True(eqProps.HasUniqueKey(ColRefSet.From([aliasId])));

        var oneRowRight = new RelTop(rGet, ConstantCount: 1L, Percent: null, Offset: null, IsVariable: false);
        var crossToOne = new RelJoin(oGet, oneRowRight, JoinKind.LeftOuter, EquatableList<JoinColPredicate>.Empty);
        var crossProps = LogicalPropertyDeriver.Derive(crossToOne, colTable);
        Assert.True(crossProps.HasUniqueKey(ColRefSet.From([oId])));

        var oneRowJoin = new RelJoin(paramSel, rGet, JoinKind.LeftOuter, EquatableList.Of(new JoinColPredicate(oReg, rCode, ComparisonOperator.Equal)));
        Assert.Equal(1L, LogicalPropertyDeriver.Derive(oneRowJoin, colTable).MaxCardinality);
    }

    [Fact]
    public void QueryNormalizerAndJoinEliminator_PreserveAggInputsAndGroupingSetsAndEliminateResidualLojAndLeftSemiFk()
    {
        var catalog = BuildSampleCatalog();
        var orders = catalog.Find("dbo.Orders")!;
        var regions = catalog.Find("dbo.Regions")!;
        var colTable = new ColRefTable();
        var oId = colTable.AllocateBaseColumn(orders, orders.Columns[0], "o");
        var oAmt = colTable.AllocateBaseColumn(orders, orders.Columns[3], "o");
        var oReg = colTable.AllocateBaseColumn(orders, orders.Columns[2], "o");
        var rCode = colTable.AllocateBaseColumn(regions, regions.Columns[0], "r");
        var rName = colTable.AllocateBaseColumn(regions, regions.Columns[1], "r");
        var sumOut = colTable.AllocateComputed("sumAmt", new SqlType(SqlTypeCategory.Decimal, Precision: 18, Scale: 2), false);

        var oGet = new RelGet(orders, "o", EquatableList.Of(oId, oReg, oAmt),
            EquatableList.Of(new ColumnBinding("OrderId", oId), new ColumnBinding("RegionCode", oReg), new ColumnBinding("Amount", oAmt)));
        var rGet = new RelGet(regions, "r", EquatableList.Of(rCode, rName),
            EquatableList.Of(new ColumnBinding("RegionCode", rCode), new ColumnBinding("RegionName", rName)));

        var gb = new RelGroupBy(oGet, EquatableList.Of(oReg), EquatableList.Of(oReg, sumOut), HasAggregateExpressions: true,
            AggInputCols: EquatableList.Of(oAmt));
        var normalizedGb = Assert.IsType<RelGroupBy>(QueryNormalizer.Normalize(gb, colTable, catalog));
        var innerGet = Assert.IsType<RelGet>(normalizedGb.Child);
        Assert.Contains(oAmt, innerGet.OutputCols);

        var emptyGroupingSets = new RelGroupBy(new RelConstTableGet(0, EquatableList.Of(oReg)), EquatableList.Of(oReg), EquatableList.Of(oReg),
            HasAggregateExpressions: true, HasGroupingSets: true);
        Assert.IsType<RelGroupBy>(JoinEliminator.Eliminate(emptyGroupingSets, colTable, catalog));

        var lojWithResidual = new RelJoin(oGet, rGet, JoinKind.LeftOuter,
            EquatableList.Of(new JoinColPredicate(oReg, rCode, ComparisonOperator.Equal)),
            ResidualPredicate: new ScaComp(ComparisonOperator.GreaterThan, new ScaColRef(rName), new ScaConst("A", new SqlType(SqlTypeCategory.VarChar), false)));
        var topProj = new RelProject(lojWithResidual, EquatableList.Of(oId), EquatableList<ProjectAssignment>.Empty);
        var eliminatedLoj = Assert.IsType<RelProject>(JoinEliminator.Eliminate(topProj, colTable, catalog));
        Assert.IsType<RelGet>(eliminatedLoj.Child);

        var fkCatalog = CatalogBuilder.Build([SqlScriptParser.ParseText("fk.sql", """
            CREATE TABLE dbo.Parent (Id INT NOT NULL PRIMARY KEY);
            CREATE TABLE dbo.Child (Id INT NOT NULL PRIMARY KEY, ParentId INT NOT NULL);
            """)]);
        fkCatalog.AddForeignKey(new ForeignKeyRelationship("FK_Child_Parent", "dbo.Child", "ParentId", "dbo.Parent", "Id"));
        var parent = fkCatalog.Find("dbo.Parent")!;
        var child = fkCatalog.Find("dbo.Child")!;
        var cId = colTable.AllocateBaseColumn(child, child.Columns[0], "c");
        var cParent = colTable.AllocateBaseColumn(child, child.Columns[1], "c");
        var pId = colTable.AllocateBaseColumn(parent, parent.Columns[0], "p");
        var cGet = new RelGet(child, "c", EquatableList.Of(cId, cParent), EquatableList.Of(new ColumnBinding("Id", cId), new ColumnBinding("ParentId", cParent)));
        var pGet = new RelGet(parent, "p", EquatableList.Of(pId), EquatableList.Of(new ColumnBinding("Id", pId)));
        var semiFk = new RelJoin(cGet, pGet, JoinKind.LeftSemi, EquatableList.Of(new JoinColPredicate(cParent, pId, ComparisonOperator.Equal)));
        var semiProj = new RelProject(semiFk, EquatableList.Of(cId), EquatableList<ProjectAssignment>.Empty);
        var eliminatedSemi = Assert.IsType<RelProject>(JoinEliminator.Eliminate(semiProj, colTable, fkCatalog));
        Assert.IsType<RelGet>(eliminatedSemi.Child);
    }

    [Fact]
    public void Unit4a_OuterRefsNullRejectionConstraintsSeqProjAndTop_MirrorEngineModel()
    {
        var catalog = BuildSampleCatalog();
        var orders = catalog.Find("dbo.Orders")!;
        var regions = catalog.Find("dbo.Regions")!;
        var colTable = new ColRefTable();
        var oId = colTable.AllocateBaseColumn(orders, orders.Columns[0], "o");
        var oReg = colTable.AllocateBaseColumn(orders, orders.Columns[1], "o");
        var oCat = colTable.AllocateBaseColumn(orders, orders.Columns[2], "o");
        var rCode = colTable.AllocateBaseColumn(regions, regions.Columns[0], "r");
        var rName = colTable.AllocateBaseColumn(regions, regions.Columns[2], "r");
        var intType = new SqlType(SqlTypeCategory.Int);

        var oGet = new RelGet(orders, "o", EquatableList.Of(oId, oReg, oCat),
            EquatableList.Of(new ColumnBinding("OrderId", oId), new ColumnBinding("RegionCode", oReg), new ColumnBinding("CategoryCode", oCat)));
        var rGet = new RelGet(regions, "r", EquatableList.Of(rCode, rName),
            EquatableList.Of(new ColumnBinding("RegionCode", rCode), new ColumnBinding("RegionName", rName)));

        var corrSub = new RelSelect(rGet, new ScaComp(ComparisonOperator.Equal, new ScaColRef(rCode), new ScaColRef(oReg)));
        var existsSub = new ScaSubquery(corrSub, SubqueryKind.Exists);
        Assert.True(existsSub.UsedColRefs().Contains(oReg));
        var orSel = new RelSelect(oGet, new ScaLogical(LogicalBoolOp.Or, EquatableList.Of<ScalarOp>(
            existsSub,
            new ScaComp(ComparisonOperator.Equal, new ScaColRef(oId), new ScaConst(1, intType, false)))));
        var outerJoin = new RelJoin(oGet, rGet, JoinKind.Inner, EquatableList.Of(new JoinColPredicate(oReg, rCode)));
        var joinCorrProps = LogicalPropertyDeriver.Derive(
            new RelSelect(outerJoin, existsSub),
            colTable);
        Assert.False(joinCorrProps.OuterRefs.Contains(oReg));
        Assert.True(LogicalPropertyDeriver.Derive(corrSub, colTable).OuterRefs.Contains(oReg));
        var unboundExists = new ScaSubquery(new RelSelect(rGet, new ScaComp(ComparisonOperator.Equal, new ScaColRef(rCode), new ScaColRef(oReg))), SubqueryKind.Exists);
        Assert.True(LogicalPropertyDeriver.DeriveSelect(LogicalPropertyDeriver.Derive(rGet, colTable), unboundExists).OuterRefs.Contains(oReg));

        var rnCol = colTable.AllocateComputed("rn", new SqlType(SqlTypeCategory.BigInt), false);
        var seqOp = new RelSequenceProject(oGet, EquatableList.Of(oReg), EquatableList.Of(new ColRefSortKey(oId)), EquatableList.Of(oId, rnCol), IsRowNumber: true);
        var seqProps = LogicalPropertyDeriver.Derive(seqOp, colTable);
        Assert.True(seqProps.NotNullCols.Contains(rnCol));
        Assert.False(seqProps.NotNullCols.Contains(oReg));

        var zeroPctTop = new RelTop(oGet, ConstantCount: null, Percent: 0.0, Offset: null, IsVariable: false);
        Assert.Equal(0L, LogicalPropertyDeriver.Derive(zeroPctTop, colTable).MaxCardinality);

        var nullTop = new RelTop(oGet, ConstantCount: 0, Percent: null, Offset: null, IsVariable: false, IsNullTop: true);
        Assert.Null(LogicalPropertyDeriver.Derive(nullTop, colTable).MaxCardinality);

        var fiveBetween = new ScaBetween(
            new ScaConst(5, intType, false),
            new ScaConst(10, intType, false),
            new ScaColRef(rCode),
            IsNot: false);
        var notFiveBetween = new ScaLogical(LogicalBoolOp.Not, EquatableList.Of<ScalarOp>(fiveBetween));
        Assert.False(notFiveBetween.IsNullRejecting(rCode));
        var lojNotBetween = new RelSelect(
            new RelJoin(oGet, rGet, JoinKind.LeftOuter, EquatableList.Of(new JoinColPredicate(oReg, rCode))),
            notFiveBetween);
        var normalizedNotBetween = QueryNormalizer.Normalize(lojNotBetween, colTable, catalog);
        var preservedJoin = Assert.IsType<RelJoin>(Assert.IsType<RelSelect>(normalizedNotBetween).Child);
        Assert.Equal(JoinKind.LeftOuter, preservedJoin.Kind);

        var colNotBetween = new ScaBetween(new ScaColRef(rCode), new ScaConst(1, intType, false), new ScaConst(2, intType, false), IsNot: false);
        var notColBetween = new ScaLogical(LogicalBoolOp.Not, EquatableList.Of<ScalarOp>(colNotBetween));
        Assert.True(notColBetween.IsNullRejecting(rCode));

        var caseNonReject = new ScaCase(
            EquatableList.Of(new ScaCaseBranch(
                new ScaComp(ComparisonOperator.Equal, new ScaColRef(rCode), new ScaConst(1, intType, false)),
                new ScaConst(1, intType, false))),
            new ScaConst(1, intType, false));
        Assert.False(caseNonReject.IsNullRejecting(rCode));

        var caseReject = new ScaCase(
            EquatableList.Of(new ScaCaseBranch(
                new ScaComp(ComparisonOperator.Equal, new ScaColRef(rCode), new ScaConst(1, intType, false)),
                new ScaConst(1, intType, false))),
            new ScaColRef(rCode));
        Assert.True(caseReject.IsNullRejecting(rCode));

        var isDistinctFrom5 = new ScaLogical(
            LogicalBoolOp.Not,
            EquatableList.Of<ScalarOp>(new ScaComp(ComparisonOperator.Equal, new ScaColRef(oCat), new ScaConst(5, intType, false), IsNullSafe: true)));
        var distinct5Prop = ConstraintProperty.ExtractFromScalar(isDistinctFrom5, isDistinctFrom5.UsedColRefs());
        Assert.True(distinct5Prop.GetDomain(oCat).AllowsNull);

        var notDistinctNull = new ScaLogical(
            LogicalBoolOp.Not,
            EquatableList.Of<ScalarOp>(new ScaLogical(
                LogicalBoolOp.Not,
                EquatableList.Of<ScalarOp>(new ScaComp(ComparisonOperator.Equal, new ScaColRef(oCat), new ScaConst(null, intType, true), IsNullSafe: true)))));
        var notDistinctNullProp = ConstraintProperty.ExtractFromScalar(notDistinctNull, notDistinctNull.UsedColRefs());
        Assert.False(notDistinctNullProp.IsContradiction);
        Assert.True(notDistinctNullProp.GetDomain(oCat).AllowsNull);
        Assert.Empty(notDistinctNullProp.GetDomain(oCat).Intervals);

        var stmt = ParseSelect("SELECT o.RegionCode, MAX(o.OrderId) AS MaxOrd FROM dbo.Orders o GROUP BY o.RegionCode HAVING MIN(o.CategoryCode) > 0;");
        var bound = SqlAlgebrizer.Bind(stmt, catalog);
        var boundProps = LogicalPropertyDeriver.Derive(bound.Root, bound.ColRefs);
        Assert.True(boundProps.OuterRefs.IsEmpty);
    }

    [Fact]
    public void Unit4b_NormalizerJoinEliminatorAndUnpivot_PreserveSemanticsAndPushSafely()
    {
        var catalog = BuildSampleCatalog();
        var orders = catalog.Find("dbo.Orders")!;
        var regions = catalog.Find("dbo.Regions")!;
        var colTable = new ColRefTable();
        var oId = colTable.AllocateBaseColumn(orders, orders.Columns[0], "o");
        var oReg = colTable.AllocateBaseColumn(orders, orders.Columns[1], "o");
        var oCat = colTable.AllocateBaseColumn(orders, orders.Columns[2], "o");
        var rCode = colTable.AllocateBaseColumn(regions, regions.Columns[0], "r");
        var rName = colTable.AllocateBaseColumn(regions, regions.Columns[2], "r");
        var intType = new SqlType(SqlTypeCategory.Int);

        var oGet = new RelGet(orders, "o", EquatableList.Of(oId, oReg, oCat),
            EquatableList.Of(new ColumnBinding("OrderId", oId), new ColumnBinding("RegionCode", oReg), new ColumnBinding("CategoryCode", oCat)));
        var rGet = new RelGet(regions, "r", EquatableList.Of(rCode, rName),
            EquatableList.Of(new ColumnBinding("RegionCode", rCode), new ColumnBinding("RegionName", rName)));

        var aggOut = colTable.AllocateComputed("maxReg", intType, true);
        var gbBad = new RelGroupBy(oGet, EquatableList.Of(oReg), EquatableList.Of(oReg, aggOut), HasAggregateExpressions: true);
        var havingAggOnGbCol = new RelSelect(gbBad, new ScaComp(
            ComparisonOperator.GreaterThan,
            new ScaAggFunc("MAX", new ScaColRef(oReg), IsDistinct: false),
            new ScaConst(5, intType, false)));
        var normHavingAgg = QueryNormalizer.Normalize(havingAggOnGbCol, colTable, catalog);
        var outerSel = Assert.IsType<RelSelect>(normHavingAgg);
        Assert.IsType<RelGroupBy>(outerSel.Child);

        var unpivotSql = "SELECT OrderId, ColName, ColVal FROM (SELECT OrderId, RegionCode, CategoryCode FROM dbo.Orders) src UNPIVOT (ColVal FOR ColName IN (RegionCode, CategoryCode)) u;";
        var unpivotBound = SqlAlgebrizer.Bind(ParseSelect(unpivotSql), catalog);
        var unpivotNorm = QueryNormalizer.Normalize(unpivotBound.Root, unpivotBound.ColRefs, catalog);
        var unpivotGet = FindAllGets(unpivotNorm).Single();
        Assert.Contains(unpivotGet.ColumnBindings.Single(b => b.ColumnName == "RegionCode").ColRef, unpivotGet.OutputCols);
        Assert.Contains(unpivotGet.ColumnBindings.Single(b => b.ColumnName == "CategoryCode").ColRef, unpivotGet.OutputCols);

        var unionMap1 = colTable.AllocateComputed("u1", intType, false);
        var unionAll = new RelUnionAll(
            new RelGet(orders, "o1", EquatableList.Of(oId), EquatableList.Of(new ColumnBinding("OrderId", oId))),
            new RelGet(regions, "r1", EquatableList.Of(rCode), EquatableList.Of(new ColumnBinding("RegionCode", rCode))),
            EquatableList.Of(new UnionColumnMap(unionMap1, oId, rCode)));
        var unionSel = new RelSelect(unionAll, new ScaComp(ComparisonOperator.Equal, new ScaColRef(unionMap1), new ScaConst(5, intType, false)));
        var unionNorm = QueryNormalizer.Normalize(unionSel, colTable, catalog);
        var pushedUnion = Assert.IsType<RelUnionAll>(unionNorm);
        Assert.IsType<RelSelect>(pushedUnion.Left);
        Assert.IsType<RelSelect>(pushedUnion.Right);

        var lojResidual = new RelJoin(oGet, rGet, JoinKind.LeftOuter,
            EquatableList.Of(new JoinColPredicate(oReg, rCode, ComparisonOperator.Equal)),
            ResidualPredicate: new ScaComp(ComparisonOperator.GreaterThan, new ScaColRef(rName), new ScaConst("A", new SqlType(SqlTypeCategory.VarChar), false)));
        var lojProj = new RelProject(lojResidual, EquatableList.Of(oId, rName), EquatableList<ProjectAssignment>.Empty);
        var lojNorm = QueryNormalizer.Normalize(lojProj, colTable, catalog);
        var lojNormJoin = Assert.IsType<RelJoin>(Assert.IsType<RelProject>(lojNorm).Child);
        Assert.IsType<RelSelect>(lojNormJoin.Right);

        var distinctWithExtra = new RelGroupBy(oGet, EquatableList.Of(oId), EquatableList.Of(oId), HasAggregateExpressions: false);
        var elimDistinct = JoinEliminator.Eliminate(distinctWithExtra, colTable, catalog);
        Assert.Equal(ColRefSet.Singleton(oId), LogicalPropertyDeriver.Derive(elimDistinct, colTable).OutputCols);

        var rightAntiEmptyLeft = new RelJoin(new RelConstTableGet(0, EquatableList.Of(oReg)), rGet, JoinKind.RightAntiSemi, EquatableList<JoinColPredicate>.Empty);
        Assert.IsType<RelGet>(JoinEliminator.Eliminate(rightAntiEmptyLeft, colTable, catalog));

        var rightSemiEmptyLeft = new RelJoin(new RelConstTableGet(0, EquatableList.Of(oReg)), rGet, JoinKind.RightSemi, EquatableList<JoinColPredicate>.Empty);
        var emptyRightSemi = Assert.IsType<RelConstTableGet>(JoinEliminator.Eliminate(rightSemiEmptyLeft, colTable, catalog));
        Assert.Equal(0, emptyRightSemi.RowCount);

        var fullOuterEmptyLeft = new RelJoin(new RelConstTableGet(0, EquatableList.Of(oReg)), rGet, JoinKind.FullOuter, EquatableList<JoinColPredicate>.Empty);
        var fojReq = new RelProject(fullOuterEmptyLeft, EquatableList.Of(oReg, rCode), EquatableList<ProjectAssignment>.Empty);
        var fojElim = JoinEliminator.Eliminate(fojReq, colTable, catalog);
        Assert.IsType<RelProject>(Assert.IsType<RelProject>(fojElim).Child);

        var fkCatalog = CatalogBuilder.Build([SqlScriptParser.ParseText("fk4b.sql", """
            CREATE TABLE dbo.P4 (Id INT NOT NULL PRIMARY KEY);
            CREATE TABLE dbo.C4 (Id INT NOT NULL PRIMARY KEY, ParentId INT NOT NULL);
            CREATE TABLE dbo.Other4 (ParentId INT NOT NULL);
            """)]);
        fkCatalog.AddForeignKey(new ForeignKeyRelationship("FK_C4_P4", "dbo.C4", "ParentId", "dbo.P4", "Id"));
        var p4 = fkCatalog.Find("dbo.P4")!;
        var c4 = fkCatalog.Find("dbo.C4")!;
        var other4 = fkCatalog.Find("dbo.Other4")!;
        var p4Id = colTable.AllocateBaseColumn(p4, p4.Columns[0], "p4");
        var c4Id = colTable.AllocateBaseColumn(c4, c4.Columns[0], "c4");
        var o4Pid = colTable.AllocateBaseColumn(other4, other4.Columns[0], "other4");
        var badProjChild = new RelProject(
            new RelGet(c4, "c4", EquatableList.Of(c4Id), EquatableList.Of(new ColumnBinding("Id", c4Id))),
            EquatableList.Of(c4Id, o4Pid),
            EquatableList.Of(new ProjectAssignment(o4Pid, new ScaColRef(o4Pid))));
        var badSemi = new RelJoin(
            badProjChild,
            new RelGet(p4, "p4", EquatableList.Of(p4Id), EquatableList.Of(new ColumnBinding("Id", p4Id))),
            JoinKind.LeftSemi,
            EquatableList.Of(new JoinColPredicate(o4Pid, p4Id, ComparisonOperator.Equal)));
        var keptSemiProj = Assert.IsType<RelProject>(JoinEliminator.Eliminate(
            new RelProject(badSemi, EquatableList.Of(c4Id), EquatableList<ProjectAssignment>.Empty),
            colTable,
            fkCatalog));
        Assert.IsType<RelJoin>(keptSemiProj.Child);
    }

    [Fact]
    public void Unit4c_SqlAlgebrizer_PreservesDuplicateColsAmbiguityGroupingSetsWindowsOrderByAndUpdateTarget()
    {
        var catalog = BuildSampleCatalog();

        var ambigSql = """
            SELECT r.RegionCode
            FROM dbo.Regions r
            WHERE EXISTS (
                SELECT 1
                FROM dbo.Orders o1
                INNER JOIN dbo.Orders o2 ON o1.OrderId = o2.OrderId
                WHERE RegionCode = 1);
            """;
        var ambigBound = SqlAlgebrizer.Bind(ParseSelect(ambigSql), catalog);
        var ambigProps = LogicalPropertyDeriver.Derive(ambigBound.Root, ambigBound.ColRefs);
        Assert.Empty(ambigProps.OuterRefs.ToList());

        var dupUnionSql = "SELECT a.OrderId, b.OrderId FROM dbo.Orders a INNER JOIN dbo.Orders b ON a.OrderId = b.OrderId UNION ALL SELECT c.RegionCode, d.RegionCode FROM dbo.Regions c INNER JOIN dbo.Regions d ON c.RegionCode = d.RegionCode;";
        var dupUnionBound = SqlAlgebrizer.Bind(ParseSelect(dupUnionSql), catalog);
        var dupUnionNode = Assert.IsType<RelUnionAll>(dupUnionBound.Root);
        Assert.Equal(2, dupUnionNode.ColumnMappings.Count);

        var rollupSql = "SELECT RegionCode, CategoryCode, COUNT(*) AS Cnt FROM dbo.Orders GROUP BY ROLLUP (RegionCode, CategoryCode);";
        var rollupBound = SqlAlgebrizer.Bind(ParseSelect(rollupSql), catalog);
        var rollupGb = FindFirstGroupBy(rollupBound.Root);
        Assert.NotNull(rollupGb);
        Assert.Equal(2, rollupGb!.GroupByCols.Count);
        Assert.True(rollupGb.HasGroupingSets);

        var winSql = "SELECT ROW_NUMBER() OVER (PARTITION BY RegionCode + 1 ORDER BY OrderId) AS rn FROM dbo.Orders ORDER BY rn;";
        var winBound = SqlAlgebrizer.Bind(ParseSelect(winSql), catalog);
        var winSort = Assert.IsType<RelSort>(winBound.Root);
        var winProj = Assert.IsType<RelProject>(winSort.Child);
        Assert.Equal(winProj.OutputCols[0], winSort.OrderBy[0].ColRef);
        Assert.Empty(winProj.Assignments);

        var winSumSql = "SELECT SUM(OrderId) OVER (PARTITION BY RegionCode) AS s FROM dbo.Orders;";
        var winSumBound = SqlAlgebrizer.Bind(ParseSelect(winSumSql), catalog);
        var winSumProj = Assert.IsType<RelProject>(winSumBound.Root);
        Assert.Equal(SqlTypeCategory.Int, winSumBound.ColRefs.Get(winSumProj.OutputCols[0]).Type?.Category);

        var ordExprSql = "SELECT RegionCode FROM dbo.Orders ORDER BY OrderId + 1;";
        var ordExprBound = SqlAlgebrizer.Bind(ParseSelect(ordExprSql), catalog);
        var ordSort = Assert.IsType<RelSort>(ordExprBound.Root);
        var ordAssignProj = Assert.IsType<RelProject>(ordSort.Child);
        Assert.DoesNotContain(ordAssignProj.Assignments, a => a.Expression is ScaUnsupported || (a.Expression is ScaArithmetic ar && ar.Left is ScaUnsupported));

        var typeCatalog = CatalogBuilder.Build([SqlScriptParser.ParseText("t4c.sql", """
            CREATE TABLE dbo.TInt (X INT NOT NULL);
            CREATE TABLE dbo.TBig (Y BIGINT NOT NULL);
            """)]);
        var typeUnionBound = SqlAlgebrizer.Bind(ParseSelect("SELECT X FROM dbo.TInt UNION ALL SELECT Y FROM dbo.TBig;"), typeCatalog);
        var typeUnion = Assert.IsType<RelUnionAll>(typeUnionBound.Root);
        Assert.Equal(SqlTypeCategory.BigInt, typeUnionBound.ColRefs.Get(typeUnion.ColumnMappings[0].OutputCol).Type?.Category);

        var updStmt = (UpdateStatement)((TSqlScript)SqlScriptParser.ParseText("upd4c.sql", """
            UPDATE dbo.Orders
            SET CategoryCode = 7
            FROM dbo.Regions r
            WHERE dbo.Orders.RegionCode = r.RegionCode AND dbo.Orders.OrderId = 1;
            """).Fragment!).Batches[0].Statements[0];
        var updBound = SqlAlgebrizer.Bind(updStmt, catalog);
        var updProps = LogicalPropertyDeriver.Derive(updBound.Root, updBound.ColRefs);
        Assert.Contains(updProps.Tables, t => t.QualifiedName == "dbo.Orders");
        Assert.Contains(updProps.Tables, t => t.QualifiedName == "dbo.Regions");
    }

    [Fact]
    public void Unit5a_FojLasjNullProjWindowOrderPermAndEnforcerPhysics_MatchEngine()
    {
        var catalog = BuildSampleCatalog();
        var orders = catalog.Find("dbo.Orders")!;
        var regions = catalog.Find("dbo.Regions")!;
        var colTable = new ColRefTable();
        var oId = colTable.AllocateBaseColumn(orders, orders.Columns[0], "o");
        var oReg = colTable.AllocateBaseColumn(orders, orders.Columns[1], "o");
        var rCode = colTable.AllocateBaseColumn(regions, regions.Columns[0], "r");
        var rName = colTable.AllocateBaseColumn(regions, regions.Columns[2], "r");
        var oGet = new RelGet(orders, "o", EquatableList.Of(oId, oReg),
            EquatableList.Of(new ColumnBinding("OrderId", oId), new ColumnBinding("RegionCode", oReg)));
        var rGet = new RelGet(regions, "r", EquatableList.Of(rCode, rName),
            EquatableList.Of(new ColumnBinding("RegionCode", rCode), new ColumnBinding("RegionName", rName)));

        var foj = new RelJoin(oGet, rGet, JoinKind.FullOuter, EquatableList.Of(new JoinColPredicate(oReg, rCode, ComparisonOperator.Equal)));
        var ce170 = CardinalityModelOptions.New(170);
        var costCtx = CostModelContext.From(catalog, statementMaxDop: 4);
        var memo = new EngineMemo(colTable, catalog);
        var fojGroupId = memo.InsertRelOp(foj, ce170);
        var fojGroup = memo.GetGroup(fojGroupId);
        var ruleCtx = new EngineRuleContext(
            memo,
            fojGroupId,
            EngineStages.Search2,
            new SearchSettings(ce170, costCtx),
            RequiredProperties.AnySerial,
            new SearchSwitches(true, true, true, false, false, false),
            (_, _) => null);
        var fojSub = Assert.Single(new FojToLojUnionLasjRule().Apply(fojGroup.Expressions[0], ruleCtx));
        var unionOp = Assert.IsType<RelUnionAll>(fojSub.LogicalExpr!.Op);
        var lasjGroup = memo.GetGroup(fojSub.LogicalExpr.ChildGroupIds[1]);
        Assert.IsType<RelProject>(lasjGroup.Expressions[0].Op);
        Assert.True(ColRefSet.From(unionOp.ColumnMappings.Select(m => m.RightCol)).IsSubsetOf(lasjGroup.Properties.OutputCols));
        Assert.Empty(LogicalPropertyDeriver.Derive(unionOp, colTable).OuterRefs.ToList());
        var lojGroup = memo.GetGroup(fojSub.LogicalExpr.ChildGroupIds[0]);
        Assert.IsType<RelSpool>(memo.GetGroup(lojGroup.Expressions[0].ChildGroupIds[0]).Expressions[0].Op);

        var scanPlan = new DeliveredPlan(
            new PhysicalPlanNode(PhysicalOperatorKind.IndexScan, "Index Scan (IX)", 1000, 16, new OperatorCost(0.1, 0.1, 0.2, 0, 0), [], new PhysicalPlanMetadata())
            {
                IsParallel = true,
                DeliveredOrder = [new SortKey("A", false)],
            },
            EquatableList.Of(new ColRefSortKey(oId, false)),
            ColRefSet.Empty,
            IsParallel: true,
            IsBatchMode: false);
        var enforcedParallelBack = EnginePropertyEnforcer.Enforce(
            scanPlan,
            new RequiredProperties(EquatableList.Of(new ColRefSortKey(oId, true)), Parallel: true),
            ColRefEquivalenceClasses.Empty,
            colTable,
            costCtx,
            outputColumns: 2, childHasUnboundParameters: false);
        Assert.Equal(PhysicalOperatorKind.Sort, enforcedParallelBack.Node.Kind);

        var serialFilterOverScan = new DeliveredPlan(
            new PhysicalPlanNode(PhysicalOperatorKind.Filter, "Filter", 1000, 16, new OperatorCost(0.1, 0.1, 0.2, 0, 0),
                [new PhysicalPlanNode(PhysicalOperatorKind.IndexScan, "Index Scan (IX)", 1000, 16, new OperatorCost(0.1, 0.1, 0.2, 0, 0), [], new PhysicalPlanMetadata())],
                new PhysicalPlanMetadata())
            {
                IsParallel = false,
            },
            EquatableList.Of(new ColRefSortKey(oId, false)),
            ColRefSet.Empty,
            IsParallel: false,
            IsBatchMode: false);
        var enforcedSerialFilterBack = EnginePropertyEnforcer.Enforce(
            serialFilterOverScan,
            new RequiredProperties(EquatableList.Of(new ColRefSortKey(oId, true)), Parallel: false),
            ColRefEquivalenceClasses.Empty,
            colTable,
            costCtx,
            outputColumns: 2, childHasUnboundParameters: false);
        Assert.Equal(PhysicalOperatorKind.Filter, enforcedSerialFilterBack.Node.Kind);

        var serialUnordered = new DeliveredPlan(
            new PhysicalPlanNode(PhysicalOperatorKind.TableScan, "Table Scan", 1000, 16, new OperatorCost(0.1, 0.1, 0.2, 0, 0), [], new PhysicalPlanMetadata()),
            EquatableList<ColRefSortKey>.Empty,
            ColRefSet.Empty,
            IsParallel: false,
            IsBatchMode: false);
        var enforcedDistSort = EnginePropertyEnforcer.Enforce(
            serialUnordered,
            new RequiredProperties(EquatableList.Of(new ColRefSortKey(oId, false)), Parallel: true),
            ColRefEquivalenceClasses.Empty,
            colTable,
            costCtx,
            outputColumns: 2, childHasUnboundParameters: false);
        Assert.Equal(PhysicalOperatorKind.Sort, enforcedDistSort.Node.Kind);
        Assert.Equal(PhysicalOperatorKind.ParallelExchange, enforcedDistSort.Node.Children[0].Kind);
        Assert.True(enforcedDistSort.Node.IsParallel);

        var winCatalog = CatalogBuilder.Build([SqlScriptParser.ParseText("w5a.sql", """
            CREATE TABLE dbo.W5a (Id INT NOT NULL PRIMARY KEY CLUSTERED, A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
            CREATE INDEX IX_W5a ON dbo.W5a (B DESC, A DESC, C ASC);
            """)]);
        var wRes = CascadesEngine.Optimize(
            ParseSelect("SELECT Id, ROW_NUMBER() OVER (PARTITION BY A, B ORDER BY C DESC) AS rn FROM dbo.W5a ORDER BY B, A OPTION (MAXDOP 1);"),
            winCatalog,
            ce170,
            CostModelContext.Serial(170));
        Assert.False(wRes.IsUnmodeled);
        Assert.DoesNotContain("Sort", wRes.Plan!.Signature(), StringComparison.Ordinal);

        var cciCatalog = new DatabaseCatalog { CompatibilityLevel = 130 };
        var intType = new SqlType(SqlTypeCategory.Int);
        var cciTable = new CatalogTable(
            "dbo",
            "Cci5a",
            CatalogTableKind.Table,
            [
                new CatalogColumn("Id", intType, false, false, false, false),
                new CatalogColumn("K", intType, false, false, false, false),
                new CatalogColumn("V", intType, false, false, false, false),
            ],
            [new CatalogIndex("CCI_Cci5a", CatalogIndexKind.Index, false, [], [], IsClustered: true, IsColumnstore: true, PageCount: 500)],
            "dbo.Cci5a",
            0,
            RowCount: 50000,
            DataPageCount: 500);
        cciCatalog.AddOrReplace(cciTable);
        var cciRes = CascadesEngine.Optimize(
            ParseSelect("SELECT SUM(V) OVER (PARTITION BY K) AS S FROM dbo.Cci5a OPTION (MAXDOP 1);"),
            cciCatalog,
            CardinalityModelOptions.New(130),
            CostModelContext.From(cciCatalog, statementMaxDop: 1));
        Assert.Contains("Batch", cciRes.Plan!.Signature(), StringComparison.Ordinal);
    }

    [Fact]
    public void Unit5b_ExplorationAndAggregationRules_EnforceEngineSoundnessGuards()
    {
        var catalog = BuildSampleCatalog();
        var orders = catalog.Find("dbo.Orders")!;
        var regions = catalog.Find("dbo.Regions")!;
        var colTable = new ColRefTable();
        var oId = colTable.AllocateBaseColumn(orders, orders.Columns[0], "o");
        var oReg = colTable.AllocateBaseColumn(orders, orders.Columns[1], "o");
        var oCat = colTable.AllocateBaseColumn(orders, orders.Columns[2], "o");
        var rCode = colTable.AllocateBaseColumn(regions, regions.Columns[0], "r");
        var rName = colTable.AllocateBaseColumn(regions, regions.Columns[2], "r");
        var intType = new SqlType(SqlTypeCategory.Int);

        var oGet = new RelGet(orders, "o", EquatableList.Of(oId, oReg, oCat),
            EquatableList.Of(new ColumnBinding("OrderId", oId), new ColumnBinding("RegionCode", oReg), new ColumnBinding("CategoryCode", oCat)));
        var rGet = new RelGet(regions, "r", EquatableList.Of(rCode, rName),
            EquatableList.Of(new ColumnBinding("RegionCode", rCode), new ColumnBinding("RegionName", rName)));

        var unrelatedView = new CatalogTable(
            "dbo", "vw_Countries", CatalogTableKind.IndexedView,
            [new CatalogColumn("CountryCode", intType, false, false, false, false), new CatalogColumn("OrderId", intType, false, false, false, false)],
            [new CatalogIndex("IX_vw_Countries", CatalogIndexKind.PrimaryKey, true, ["CountryCode"], [], IsClustered: true, PageCount: 5)],
            "dbo.vw_Countries", 0, RowCount: 10);
        catalog.AddOrReplace(unrelatedView);
        catalog.AddIndexedView("dbo.vw_Countries", [.. unrelatedView.Indexes]);
        catalog.AddViewDefinitionText("dbo.vw_Countries", "SELECT CountryCode, CountryCode AS OrderId FROM dbo.Countries;");

        var ce170 = CardinalityModelOptions.New(170);
        var costCtx = CostModelContext.From(catalog, statementMaxDop: 4);
        var memo = new EngineMemo(colTable, catalog);
        EngineRuleContext MakeCtx(int gid, RequiredProperties? req = null) =>
            new(memo, gid, EngineStages.Search1, new SearchSettings(ce170, costCtx), req ?? RequiredProperties.AnySerial, new SearchSwitches(true, true, true, false, false, false), (_, _) => null);

        var selOrdersId = memo.CreateOrGetSelectGroup(
            memo.InsertRelOp(oGet, ce170),
            new RelSelect(oGet, new ScaComp(ComparisonOperator.Equal, new ScaColRef(oId), new ScaConst(5, intType, false))),
            ce170);
        var ivRule = new IndexedViewSubstitutionRule();
        Assert.Empty(ivRule.Apply(memo.GetGroup(selOrdersId).Expressions[0], MakeCtx(selOrdersId)));

        var nonEquiJoin = new RelJoin(oGet, rGet, JoinKind.Inner, EquatableList.Of(new JoinColPredicate(oReg, rCode, ComparisonOperator.LessThan)));
        var gbNonEqui = new RelGroupBy(nonEquiJoin, EquatableList.Of(oId), EquatableList.Of(oId), HasAggregateExpressions: false);
        var gbNonEquiId = memo.InsertRelOp(gbNonEqui, ce170);
        Assert.Empty(new GbAggBeforeJoinRule().Apply(memo.GetGroup(gbNonEquiId).Expressions[0], MakeCtx(gbNonEquiId)));

        var compCol = colTable.AllocateComputed("c", intType, true);
        var compProj = new RelProject(oGet, EquatableList.Of(oId, compCol),
            EquatableList.Of(new ProjectAssignment(compCol, new ScaArithmetic("Divide", new ScaConst(100, intType, false), new ScaColRef(oReg)))));
        var topOverComp = new RelTop(compProj, ConstantCount: 1, Percent: null, Offset: null, IsVariable: false);
        var topId = memo.InsertRelOp(topOverComp, ce170);
        Assert.Empty(new PullProjectOverTopRule().Apply(memo.GetGroup(topId).Expressions[0], MakeCtx(topId)));

        var rProjOnlyFlag = new RelProject(
            new RelSelect(rGet, new ScaComp(ComparisonOperator.Equal, new ScaColRef(oReg), new ScaColRef(rCode))),
            EquatableList.Of(compCol),
            EquatableList.Of(new ProjectAssignment(compCol, new ScaColRef(rName))));
        var applyProj = new RelJoin(oGet, rProjOnlyFlag, JoinKind.LeftOuter, EquatableList<JoinColPredicate>.Empty, IsApply: true);
        var applyProjId = memo.InsertRelOp(applyProj, ce170);
        var applySub = Assert.Single(new ApplyDecorrelationRule().Apply(memo.GetGroup(applyProjId).Expressions[0], MakeCtx(applyProjId)));
        var decorrProps = LogicalPropertyDeriver.Derive(applySub.LogicalExpr!.Op, colTable);
        Assert.Empty(decorrProps.OuterRefs.ToList());

        var distinctGb = new RelGroupBy(oGet, EquatableList.Of(oReg), EquatableList.Of(oReg), HasAggregateExpressions: true,
            DistinctAggCols: EquatableList.Of(oCat), AggInputCols: EquatableList.Of(oCat));
        var lgRule = new LocalGlobalAggregateRule();
        Assert.False(lgRule.Matches(new EngineGroupExpr(distinctGb, EquatableList.Of(memo.InsertRelOp(oGet, ce170))),
            MakeCtx(0, RequiredProperties.AnyParallel)));

        var multiDistGb = new RelGroupBy(oGet, EquatableList.Of(oReg), EquatableList.Of(oReg), HasAggregateExpressions: true,
            DistinctAggCols: EquatableList.Of(oId, oCat), AggInputCols: EquatableList.Of(oId, oCat));
        Assert.False(new ExpandDistinctGbAggRule().Matches(new EngineGroupExpr(multiDistGb, EquatableList.Of(0)), MakeCtx(0)));

        var distinctJoin = new RelJoin(oGet, rGet, JoinKind.Inner, EquatableList.Of(new JoinColPredicate(oReg, rCode, ComparisonOperator.Equal)));
        var gbSemi = new RelGroupBy(distinctJoin, EquatableList.Of(oId), EquatableList.Of(oId), HasAggregateExpressions: false);
        var gbSemiId = memo.InsertRelOp(gbSemi, ce170);
        var semiSub = Assert.Single(new GbAggJoinToSemiJoinRule().Apply(memo.GetGroup(gbSemiId).Expressions[0], MakeCtx(gbSemiId)));
        Assert.IsNotType<RelGroupBy>(semiSub.LogicalExpr!.Op);

        var rojSel = new RelSelect(
            new RelJoin(oGet, rGet, JoinKind.RightOuter, EquatableList.Of(new JoinColPredicate(oReg, rCode, ComparisonOperator.Equal))),
            new ScaComp(ComparisonOperator.Equal, new ScaColRef(oId), new ScaConst(1, intType, false)));
        var rojSelId = memo.InsertRelOp(rojSel, ce170);
        var rojSub = Assert.Single(new LeftOuterToInnerRule().Apply(memo.GetGroup(rojSelId).Expressions[0], MakeCtx(rojSelId)));
        var rojInner = Assert.IsType<RelJoin>(memo.GetGroup(rojSub.LogicalExpr!.ChildGroupIds[0]).Expressions[0].Op);
        Assert.Equal(JoinKind.Inner, rojInner.Kind);

        var abJoin = new RelJoin(oGet, rGet, JoinKind.Inner, EquatableList.Of(new JoinColPredicate(oReg, rCode, ComparisonOperator.Equal)));
        var countries = catalog.Find("dbo.Countries")!;
        var cCode = colTable.AllocateBaseColumn(countries, countries.Columns[0], "c");
        var cGet = new RelGet(countries, "c", EquatableList.Of(cCode), EquatableList.Of(new ColumnBinding("CountryCode", cCode)));
        var topRes = new ScaLogical(LogicalBoolOp.And, EquatableList.Of<ScalarOp>(
            new ScaComp(ComparisonOperator.GreaterThan, new ScaColRef(rName), new ScaConst("A", new SqlType(SqlTypeCategory.VarChar), false)),
            new ScaComp(ComparisonOperator.GreaterThan, new ScaColRef(oId), new ScaConst(0, intType, false))));
        var abcJoin = new RelJoin(abJoin, cGet, JoinKind.Inner, EquatableList.Of(new JoinColPredicate(rCode, cCode, ComparisonOperator.Equal)), ResidualPredicate: topRes);
        var abcId = memo.InsertRelOp(abcJoin, ce170);
        var assocSub = new JoinAssociativityRule().Apply(memo.GetGroup(abcId).Expressions[0], MakeCtx(abcId)).First();
        var bcGroup = memo.GetGroup(assocSub.LogicalExpr!.ChildGroupIds[1]);
        var bcJoin = Assert.IsType<RelJoin>(bcGroup.Expressions[0].Op);
        Assert.NotNull(bcJoin.ResidualPredicate);
    }

    [Fact]
    public void Unit5c_ImplementationRules_EnforceResidualCostMergeOrderAdaptiveCompatAndProjectRemap()
    {
        var catalog = BuildSampleCatalog();
        var orders = catalog.Find("dbo.Orders")!;
        var regions = catalog.Find("dbo.Regions")!;
        var colTable = new ColRefTable();
        var oId = colTable.AllocateBaseColumn(orders, orders.Columns[0], "o");
        var oReg = colTable.AllocateBaseColumn(orders, orders.Columns[1], "o");
        var oCat = colTable.AllocateBaseColumn(orders, orders.Columns[2], "o");
        var oPay = colTable.AllocateBaseColumn(orders, orders.Columns[3], "o");
        var rCode = colTable.AllocateBaseColumn(regions, regions.Columns[0], "r");
        var rName = colTable.AllocateBaseColumn(regions, regions.Columns[2], "r");
        var intType = new SqlType(SqlTypeCategory.Int);
        var ce170 = CardinalityModelOptions.New(170);
        var costCtx = CostModelContext.From(catalog, statementMaxDop: 4);

        var oGet = new RelGet(orders, "o", EquatableList.Of(oId, oReg, oCat, oPay),
            EquatableList.Of(
                new ColumnBinding("OrderId", oId),
                new ColumnBinding("RegionCode", oReg),
                new ColumnBinding("CategoryCode", oCat),
                new ColumnBinding("Payload", oPay)));
        var rGet = new RelGet(regions, "r", EquatableList.Of(rCode, rName),
            EquatableList.Of(new ColumnBinding("RegionCode", rCode), new ColumnBinding("RegionName", rName)));

        var orPred = new ScaLogical(LogicalBoolOp.Or, EquatableList.Of<ScalarOp>(
            new ScaLogical(LogicalBoolOp.And, EquatableList.Of<ScalarOp>(
                new ScaComp(ComparisonOperator.Equal, new ScaColRef(oCat), new ScaConst(1, intType, false)),
                new ScaComp(ComparisonOperator.GreaterThan, new ScaColRef(oReg), new ScaConst(5, intType, false)))),
            new ScaComp(ComparisonOperator.Equal, new ScaColRef(oReg), new ScaConst(2, intType, false))));
        var memo = new EngineMemo(colTable, catalog);
        var orSelId = memo.CreateOrGetSelectGroup(memo.InsertRelOp(oGet, ce170), new RelSelect(oGet, orPred), ce170);
        var unionSub = Assert.Single(new SelectToIndexUnionRule().Apply(
            memo.GetGroup(orSelId).Expressions[0],
            new EngineRuleContext(memo, orSelId, EngineStages.Search1, new SearchSettings(ce170, costCtx), RequiredProperties.AnySerial, new SearchSwitches(true, true, true, false, false, false), (_, _) => null)));
        var nlRoot = unionSub.PhysicalPlan!.Node;
        var dedupNode = nlRoot.Kind == PhysicalOperatorKind.NestedLoopsJoin ? nlRoot.Children[0] : nlRoot;
        var concatNode = dedupNode.Children[0];
        Assert.NotNull(concatNode.Children[0].Details.Predicate);

        var innerJoin = new RelJoin(oGet, rGet, JoinKind.Inner, EquatableList.Of(new JoinColPredicate(oReg, rCode, ComparisonOperator.Equal)));
        var joinId = memo.InsertRelOp(innerJoin, ce170);
        var uniqueLeftJoin = new RelJoin(rGet, oGet, JoinKind.Inner, EquatableList.Of(new JoinColPredicate(rCode, oReg, ComparisonOperator.Equal)));
        var uniqueLeftJoinId = memo.InsertRelOp(uniqueLeftJoin, ce170);
        var mergeSubs = new JoinToMergeJoinRule().Apply(
            memo.GetGroup(uniqueLeftJoinId).Expressions[0],
            new EngineRuleContext(
                memo,
                uniqueLeftJoinId,
                EngineStages.Search1,
                new SearchSettings(ce170, costCtx),
                new RequiredProperties(EquatableList.Of(new ColRefSortKey(oReg, Descending: true)), Parallel: false),
                new SearchSwitches(true, true, true, false, false, false),
                (_, req) => new DeliveredPlan(
                    new PhysicalPlanNode(PhysicalOperatorKind.IndexScan, "Scan", 100, 16, new OperatorCost(0.1, 0.1, 0.2, 0, 0), [], new PhysicalPlanMetadata()),
                    req.RequiredOrder, ColRefSet.Empty, false, false))).ToList();
        Assert.Contains(mergeSubs, s => s.PhysicalPlan!.DeliveredOrder.Count == 1 && s.PhysicalPlan.DeliveredOrder[0].Descending && !s.PhysicalPlan.Node.Details.IsManyToMany);

        double? observedProbeGoal = null;
        var hashRule = new JoinToHashJoinRule();
        _ = hashRule.Apply(
            memo.GetGroup(joinId).Expressions[0],
            new EngineRuleContext(
                memo,
                joinId,
                EngineStages.Search1,
                new SearchSettings(ce170, CostModelContext.Serial(170)),
                new RequiredProperties(EquatableList<ColRefSortKey>.Empty, false, RowGoal: 10.0),
                new SearchSwitches(true, true, true, false, false, false),
                (gid, req) =>
                {
                    if (gid == memo.GetGroup(joinId).Expressions[0].ChildGroupIds[1])
                    {
                        observedProbeGoal = req.RowGoal;
                    }

                    return new DeliveredPlan(
                        new PhysicalPlanNode(PhysicalOperatorKind.TableScan, "Scan", 100, 16, new OperatorCost(0.1, 0.1, 0.2, 0, 0), [], new PhysicalPlanMetadata()),
                        EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, false, false);
                })).ToList();
        var probeRows = memo.GetGroup(memo.GetGroup(joinId).Expressions[0].ChildGroupIds[1]).EstimatedRows;
        var joinRows = memo.GetGroup(joinId).EstimatedRows;
        Assert.True(joinRows > 10.0 * probeRows);
        Assert.Equal(1.0, observedProbeGoal);

        var rowstoreJoinId = memo.InsertRelOp(new RelJoin(oGet, rGet, JoinKind.Inner, EquatableList.Of(new JoinColPredicate(oReg, rCode, ComparisonOperator.Equal))), CardinalityModelOptions.New(140));
        var adapt140Ctx = new EngineRuleContext(
            memo,
            rowstoreJoinId,
            EngineStages.Search1,
            new SearchSettings(CardinalityModelOptions.New(140), new CostModelContext(4, 5, 1024 * 1024 * 1024, CompatibilityLevel: 140, BatchModeEnabled: true)),
            RequiredProperties.AnySerial,
            new SearchSwitches(true, true, true, false, false, false),
            (_, _) => null);
        Assert.Empty(new AdaptiveJoinRule().Apply(memo.GetGroup(rowstoreJoinId).Expressions[0], adapt140Ctx));

        var decCol = colTable.AllocateComputed("decCol", new SqlType(SqlTypeCategory.Decimal, Precision: 18, Scale: 2), false);
        var decGet = new RelGet(orders, "od", EquatableList.Of(decCol), EquatableList.Of(new ColumnBinding("D", decCol)));
        var decJoin = new RelJoin(decGet, rGet, JoinKind.Inner, EquatableList.Of(new JoinColPredicate(decCol, rCode, ComparisonOperator.Equal)));
        var decJoinId = memo.InsertRelOp(decJoin, ce170);
        Assert.Empty(new BitmapFilterPushdownRule().Apply(
            memo.GetGroup(decJoinId).Expressions[0],
            new EngineRuleContext(
                memo,
                decJoinId,
                EngineStages.Search1,
                new SearchSettings(ce170, new CostModelContext(4, 5, 1024 * 1024 * 1024, CompatibilityLevel: 170, BatchModeEnabled: false)),
                RequiredProperties.AnyParallel,
                new SearchSwitches(true, true, true, false, false, false),
                (_, _) => null)));

        var uOut = colTable.AllocateComputed("uId", intType, false);
        var unionAll = new RelUnionAll(oGet, rGet, EquatableList.Of(new UnionColumnMap(uOut, oId, rCode)));
        var unionId = memo.InsertRelOp(unionAll, ce170);
        var unionMergeSubs = new UnionAllToConcatRule().Apply(
            memo.GetGroup(unionId).Expressions[0],
            new EngineRuleContext(
                memo,
                unionId,
                EngineStages.Search1,
                new SearchSettings(ce170, CostModelContext.Serial(170)),
                new RequiredProperties(EquatableList.Of(new ColRefSortKey(uOut)), false),
                new SearchSwitches(true, true, true, false, false, false),
                (_, req) => new DeliveredPlan(
                    new PhysicalPlanNode(PhysicalOperatorKind.IndexScan, "Scan", 100, 16, new OperatorCost(0.1, 0.1, 0.2, 0, 0), [], new PhysicalPlanMetadata()),
                    req.RequiredOrder, ColRefSet.Empty, false, false))).ToList();
        Assert.Contains(unionMergeSubs, s => s.PhysicalPlan!.DeliveredOrder.Count == 1 && s.PhysicalPlan.DeliveredOrder[0].ColRef == uOut);

        var aliasReg = colTable.AllocateComputed("aliasReg", intType, false);
        var redefId = colTable.AllocateComputed("oIdPlus", intType, false);
        var aliasProj = new RelProject(
            oGet,
            EquatableList.Of(aliasReg, redefId),
            EquatableList.Of(
                new ProjectAssignment(aliasReg, new ScaColRef(oReg)),
                new ProjectAssignment(redefId, new ScaArithmetic("Add", new ScaColRef(oId), new ScaConst(1, intType, false)))));
        var aliasProjId = memo.InsertRelOp(aliasProj, ce170);
        EquatableList<ColRefSortKey>? reqPassedToChild = null;
        var projSub = Assert.Single(new ProjectToComputeScalarRule().Apply(
            memo.GetGroup(aliasProjId).Expressions[0],
            new EngineRuleContext(
                memo,
                aliasProjId,
                EngineStages.Search1,
                new SearchSettings(ce170, CostModelContext.Serial(170)),
                new RequiredProperties(EquatableList.Of(new ColRefSortKey(aliasReg)), false),
                new SearchSwitches(true, true, true, false, false, false),
                (_, req) =>
                {
                    reqPassedToChild = req.RequiredOrder;
                    return new DeliveredPlan(
                        new PhysicalPlanNode(PhysicalOperatorKind.IndexScan, "Scan", 100, 16, new OperatorCost(0.1, 0.1, 0.2, 0, 0), [], new PhysicalPlanMetadata()),
                        EquatableList.Of(new ColRefSortKey(oReg)), ColRefSet.Empty, false, false);
                })));
        Assert.NotNull(reqPassedToChild);
        Assert.Equal(oReg, reqPassedToChild![0].ColRef);
    }

    private static List<RelGet> FindAllGets(RelOp op)
    {
        var result = new List<RelGet>();
        void Visit(RelOp n)
        {
            switch (n)
            {
                case RelGet g:
                    result.Add(g);
                    break;
                case RelSelect s:
                    Visit(s.Child);
                    break;
                case RelProject p:
                    Visit(p.Child);
                    break;
                case RelJoin j:
                    Visit(j.Left);
                    Visit(j.Right);
                    break;
                case RelGroupBy gb:
                    Visit(gb.Child);
                    break;
                case RelSort so:
                    Visit(so.Child);
                    break;
                case RelSequenceProject sq:
                    Visit(sq.Child);
                    break;
                case RelTop t:
                    Visit(t.Child);
                    break;
                case RelUnionAll u:
                    Visit(u.Left);
                    Visit(u.Right);
                    break;
                case RelSpool sp:
                    Visit(sp.Child);
                    break;
            }
        }

        Visit(op);
        return result;
    }

    [Fact]
    public void PartitionEliminationIsNull_AndEscapedLikeCaret_MatchEngine()
    {
        var partFn = new PartitionFunctionSignature(
            "pf_int",
            IsRangeRight: true,
            "int",
            ["10", "20", "30"]);
        var table = new CatalogTable(
            "dbo",
            "PartT",
            CatalogTableKind.Table,
            [new CatalogColumn("Id", new SqlType(SqlTypeCategory.Int), true, false, false, false)],
            [],
            "part.sql",
            1,
            RowCount: 1000,
            DataPageCount: 20,
            PartitioningColumnName: "Id");
        var colTable = new ColRefTable();
        var idRef = colTable.AllocateBaseColumn(table, table.Columns[0], "t");
        var bindings = EquatableList.Of(new ColumnBinding("Id", idRef));
        var constraints = ConstraintProperty.Empty.Constrain(idRef, ConstraintDomain.NullOnly);
        var fraction = PartitionEliminationPass.ComputeActivePartitionFraction(table, partFn, bindings, constraints);
        Assert.Equal(0.25, fraction, 6);

        var outcome = SilentScan.Core.Rules.LikePrefixExtraction.Extract(
            @"[\^a]%",
            complete: true,
            escape: '\\',
            _ => true);
        Assert.Equal(SilentScan.Core.Rules.LikeRangeOutcome.Range, outcome);
    }

    [Fact]
    public void PartitionEliminationPass_HandlesNullBoundaryAndTypedDateBoundaries()
    {
        var nullPf = new PartitionFunctionSignature("pf_null", IsRangeRight: true, "int", ["NULL", "10", "20"]);
        var table = new CatalogTable(
            "dbo",
            "PartT",
            CatalogTableKind.Table,
            [new CatalogColumn("Id", new SqlType(SqlTypeCategory.Int), true, false, false, false)],
            [],
            "part.sql",
            1,
            RowCount: 1000,
            DataPageCount: 20,
            PartitioningColumnName: "Id");
        var colTable = new ColRefTable();
        var idRef = colTable.AllocateBaseColumn(table, table.Columns[0], "t");
        var bindings = EquatableList.Of(new ColumnBinding("Id", idRef));

        var nullFraction = PartitionEliminationPass.ComputeActivePartitionFraction(
            table, nullPf, bindings, ConstraintProperty.Empty.Constrain(idRef, ConstraintDomain.NullOnly));
        Assert.Equal(0.25, nullFraction, 6);

        var datePf = new PartitionFunctionSignature("pf_dt", IsRangeRight: true, "datetime2", ["2024-01-01", "2025-01-01", "2026-01-01"]);
        var dtTable = table with
        {
            Columns = [new CatalogColumn("Id", new SqlType(SqlTypeCategory.DateTime2), false, false, false, false)],
        };
        var dtRef = colTable.AllocateBaseColumn(dtTable, dtTable.Columns[0], "t");
        var dtBindings = EquatableList.Of(new ColumnBinding("Id", dtRef));
        var dtDomain = ConstraintDomain.FromBetween(new DateTime(2025, 2, 1), new DateTime(2025, 6, 1), isNot: false);
        var dtFraction = PartitionEliminationPass.ComputeActivePartitionFraction(
            dtTable, datePf, dtBindings, ConstraintProperty.Empty.Constrain(dtRef, dtDomain));
        Assert.Equal(0.25, dtFraction, 6);
    }
}
