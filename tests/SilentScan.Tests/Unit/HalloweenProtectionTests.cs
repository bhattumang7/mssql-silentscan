using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class HalloweenProtectionTests
{
    [Theory]
    [InlineData("SELECT A FROM dbo.Source;")]
    [InlineData("INSERT dbo.Target (A) VALUES (1);")]
    public void StatementThatIsNeitherInsertSelectUpdateDeleteNorMerge_HasNoDmlTarget(string sql)
    {
        Assert.Null(SqlAlgebrizer.Bind(Parse(sql), Catalog()).Target);
    }

    [Theory]
    [InlineData("INSERT dbo.Target (A) SELECT A FROM dbo.Source UNION ALL SELECT A FROM dbo.Target;", "set operator")]
    [InlineData("WITH c AS (SELECT A FROM dbo.Target) INSERT dbo.Target (A) SELECT A FROM c;", "common table expression")]
    public void TargetWithAnUnportedReadShape_IsDeclinedWithItsReason(string sql, string reason)
    {
        var (bound, result) = Optimize(sql, Catalog(), withTarget: true);

        Assert.Equal("Target", bound.Target!.Table.Name);
        Assert.Null(result.Halloween);
        Assert.Contains(reason, result.HalloweenDecline, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("DELETE t FROM dbo.Target AS t JOIN dbo.Source AS s ON s.A = t.A;", 2)]
    [InlineData("DELETE dbo.Target WHERE A IN (SELECT A FROM dbo.Source);", 2)]
    [InlineData("DELETE dbo.Target FROM dbo.Source AS s WHERE s.A = 1;", 2)]
    [InlineData("DELETE dbo.Target WHERE A < 100;", 1)]
    public void DeleteTarget_CountsItsTableReads(string sql, int reads)
    {
        var target = SqlAlgebrizer.Bind(Parse(sql), Catalog()).Target!;

        Assert.Equal("Target", target.Table.Name);
        Assert.Equal(reads, target.Reads);
    }

    [Fact]
    public void JoinDeliversTheUnionOfItsChildren()
    {
        var requirement = Requirement("DELETE dbo.Target WHERE A < 100;");

        var delivered = requirement.Derive(Join(Read("Source"), Read("Target"), rewindsInner: false))!;

        Assert.Equal(2, delivered.Tables.Count);
        Assert.All(delivered.Tables, table => Assert.Equal(HalloweenTableState.WillRewind | HalloweenTableState.NeedsPrefetch, table.State));
        Assert.True(delivered.SatisfiesRequired(requirement.Required));
    }

    [Fact]
    public void RewoundInnerSideWithoutDistinctKeys_DoesNotSatisfy()
    {
        var requirement = Requirement("DELETE dbo.Target WHERE A < 100;");

        var delivered = requirement.Derive(Join(Read("Source"), Read("Target"), rewindsInner: true))!;

        Assert.Equal(HalloweenTableState.None, delivered.Tables[0].State & HalloweenTableState.RewoundBelow);
        Assert.Equal(HalloweenTableState.RewoundBelow, delivered.Tables[1].State & HalloweenTableState.RewoundBelow);
        Assert.False(delivered.SatisfiesRequired(requirement.Required));
    }

    [Theory]
    [InlineData("Target", "Source", true)]
    [InlineData("Source", "Target", false)]
    public void HashJoin_ProtectsOnlyItsBuildSide(string build, string probe, bool satisfied)
    {
        var requirement = Requirement("INSERT dbo.Target (A) SELECT A FROM dbo.Target;");
        var join = new PhysicalPlanNode(PhysicalOperatorKind.HashJoin, "Hash Match", 100.0, 4, OperatorCost.Zero, [Read(build), Read(probe)]);

        Assert.Equal(satisfied, requirement.Satisfies(join));
    }

    [Theory]
    [InlineData(true, false, false, HalloweenTableState.WillRewind, false)]
    [InlineData(true, true, false, HalloweenTableState.WillRewind, false)]
    [InlineData(true, true, true, HalloweenTableState.None, false)]
    [InlineData(false, false, false, HalloweenTableState.None, false)]
    public void LoopInnerRequirement_WillRewindFollowsOuterRowsAndDistinctness(
        bool overOne, bool apply, bool distinct, HalloweenTableState expected, bool impossible)
    {
        var requirement = Requirement("DELETE dbo.Target WHERE A < 100;");

        var inner = requirement.ForLoopInnerInput(new LoopInnerInput([Table("Target")], [Table("Source")], overOne, apply, distinct, false, false))!;

        Assert.Equal(expected, inner.Required.Tables[0].State & HalloweenTableState.WillRewind);
        Assert.Equal(impossible, (inner.Required.State & HalloweenState.Impossible) != 0);
    }

    [Theory]
    [InlineData(false, true, false, "Source", true)]
    [InlineData(true, true, false, "Target", true)]
    [InlineData(true, false, true, "Target", true)]
    [InlineData(true, false, true, "Source", false)]
    public void LoopInnerRequirement_AntiSemiAndResidualBecomeImpossible(bool apply, bool antiSemi, bool residual, string outer, bool impossible)
    {
        var requirement = Requirement("DELETE dbo.Target WHERE A < 100;");

        var inner = requirement.ForLoopInnerInput(new LoopInnerInput([Table("Target")], [Table(outer)], false, apply, false, antiSemi, residual))!;

        Assert.Equal(impossible, (inner.Required.State & HalloweenState.Impossible) != 0);
    }

    [Fact]
    public void ChildThatReadsNoRequiredTable_NeedsNothing()
    {
        var requirement = Requirement("DELETE dbo.Target WHERE A < 100;");

        Assert.Null(requirement.ForJoinInput([Table("Source")]));
        Assert.Same(requirement, requirement.ForJoinInput([Table("Target")]));
        Assert.Null(requirement.ForHashBuildInput([Table("Target")], correlated: false));
        Assert.Same(requirement, requirement.ForHashBuildInput([Table("Target")], correlated: true));
        Assert.Null(requirement.ForLoopInnerInput(new LoopInnerInput([Table("Source")], [Table("Target")], true, true, false, false, false)));
    }

    [Theory]
    [InlineData("A", false, false)]
    [InlineData("B", false, true)]
    [InlineData("A", true, true)]
    public void UpdateOfAReadColumn_ConflictsUnlessTheNewValueLiesOutsideTheReadRange(string readColumn, bool valueOutside, bool satisfied)
    {
        var required = new HalloweenProtection();
        var value = valueOutside ? ConstraintDomain.FromEquals(1000m) : ConstraintDomain.Unconstrained;
        required.AskUpdate(1, 1, [(1u, value)], exclusiveAccess: false);
        var read = new HalloweenProtection();
        var constraints = new Dictionary<uint, ConstraintDomain> { [1u] = ConstraintDomain.FromEquals(5m) };

        read.UseTable(1, 1, null, [readColumn == "A" ? 1u : 2u], constraints);

        Assert.Equal(satisfied, read.SatisfiesRequired(required));
    }

    [Theory]
    [InlineData(1L, true)]
    [InlineData(2L, false)]
    [InlineData(null, false)]
    public void OneRowTop_IsOfferedOnlyForAMaximumOfOneRow(long? maximumRows, bool expected)
    {
        Assert.Equal(expected, Requirement("DELETE dbo.Target WHERE A < 100;").OneRowTopMayProvide(maximumRows));
    }

    [Theory]
    [InlineData("INSERT dbo.Target (A) SELECT A FROM dbo.Target WHERE A = 5;", PhysicalOperatorKind.Top)]
    [InlineData("INSERT dbo.Target (A) SELECT A FROM dbo.Target WHERE A < 2;", PhysicalOperatorKind.TableSpool)]
    public void OneEstimatedRow_TakesTheTopOnlyWhenOneRowIsGuaranteed(string sql, PhysicalOperatorKind protector)
    {
        var catalog = new DatabaseCatalog();
        catalog.AddOrReplace(Table("Target") with
        {
            RowCount = 1,
            DataPageCount = 1,
            Indexes = [new CatalogIndex("UX", CatalogIndexKind.Index, IsUnique: true, ["A"], [])],
        });

        var (_, result) = Optimize(sql, catalog, withTarget: true);

        var kinds = Nodes(result.Plan!).Select(node => node.Kind).ToList();
        Assert.Contains(protector, kinds);
        Assert.Equal(protector == PhysicalOperatorKind.TableSpool, result.Halloween == HalloweenOutcome.EagerSpool);
    }

    private static HalloweenRequirement Requirement(string sql)
    {
        var bound = SqlAlgebrizer.Bind(Parse(sql), Catalog());
        return HalloweenRequirement.ForRoot(bound.Root, bound.Target, StringComparer.OrdinalIgnoreCase, traceFlag8692: false).Requirement!;
    }

    private static PhysicalPlanNode Read(string table) => new(
        PhysicalOperatorKind.TableScan, "Table Scan", 100.0, 4, OperatorCost.Zero, [], new PhysicalPlanMetadata(Table: Table(table)));

    private static PhysicalPlanNode Join(PhysicalPlanNode outer, PhysicalPlanNode inner, bool rewindsInner) => new(
        PhysicalOperatorKind.NestedLoopsJoin, "Nested Loops", 100.0, 4, OperatorCost.Zero, [outer, inner], new PhysicalPlanMetadata { RewindsInner = rewindsInner });

    [Theory]
    [InlineData("max", "large object")]
    [InlineData("columnstore", "columnstore")]
    [InlineData("norows", "row count")]
    public void TableOutsideTheOrdinaryCase_MakesNoProtectionClaim(string shape, string reason)
    {
        var catalog = new DatabaseCatalog();
        catalog.AddOrReplace(shape switch
        {
            "max" => Table("Target") with
            {
                Columns =
                [
                    new CatalogColumn("A", new SqlType(SqlTypeCategory.Int), false, false, false, false),
                    new CatalogColumn("B", new SqlType(SqlTypeCategory.VarChar, IsMax: true), true, false, false, false),
                ],
            },
            "columnstore" => Table("Target") with { Indexes = [new CatalogIndex("CS", CatalogIndexKind.Index, false, ["A"], [], IsColumnstore: true)] },
            _ => Table("Target") with { RowCount = null, DataPageCount = null },
        });

        var (_, result) = Optimize("INSERT dbo.Target (A) SELECT A FROM dbo.Target;", catalog, withTarget: true);

        Assert.Null(result.Halloween);
        if (result.Plan is not null)
        {
            Assert.Contains(reason, result.HalloweenDecline, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PlanWithAnUnportedOperator_HasNoOutcome()
    {
        var target = SqlAlgebrizer.Bind(Parse("INSERT dbo.Target (A) SELECT A FROM dbo.Target;"), Catalog()).Target!;
        var bound = SqlAlgebrizer.Bind(Parse("SELECT A FROM dbo.Target;"), Catalog());
        var requirement = HalloweenRequirement.ForRoot(bound.Root, target, StringComparer.OrdinalIgnoreCase, traceFlag8692: false).Requirement!;

        var (outcome, reason) = requirement.Outcome(new PhysicalPlanNode(PhysicalOperatorKind.IndexSpool, "Index Spool", 1.0, 4, OperatorCost.Zero, []));

        Assert.Null(outcome);
        Assert.NotNull(reason);
    }

    [Fact]
    public void ParallelInsertFromItsTarget_SpoolsUnderTheGather()
    {
        var catalog = new DatabaseCatalog();
        catalog.AddOrReplace(Table("Target") with { RowCount = 50_000_000, DataPageCount = 100_000 });
        var bound = SqlAlgebrizer.Bind(Parse("INSERT dbo.Target (A) SELECT A FROM dbo.Target OPTION (USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));"), catalog);

        var result = CascadesEngine.OptimizeRelOp(
            QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog),
            bound.ColRefs,
            CardinalityModelOptions.New(160),
            CostModelContext.Serial() with { EffectiveDop = 4, CostThresholdForParallelism = 5 },
            hints: bound.QueryHints,
            catalog: catalog,
            target: bound.Target);

        Assert.True(result.Halloween == HalloweenOutcome.EagerSpool, result.HalloweenDecline ?? result.Plan?.Signature());
        var gather = result.Plan!;
        Assert.Equal(PhysicalOperatorKind.ParallelExchange, gather.Kind);
        var spool = Assert.Single(Nodes(gather), node => node.Kind == PhysicalOperatorKind.TableSpool);
        Assert.True(spool.IsParallel);
    }

    private static IEnumerable<PhysicalPlanNode> Nodes(PhysicalPlanNode node) =>
        node.Children.SelectMany(Nodes).Prepend(node);

    [Fact]
    public void PlanWithoutADmlTarget_IsUnchanged()
    {
        var catalog = Catalog();
        var (bound, result) = Optimize("INSERT dbo.Target (A) SELECT A FROM dbo.Target;", catalog, withTarget: false);
        var (_, select) = Optimize("SELECT A FROM dbo.Target;", catalog, withTarget: true);

        Assert.NotNull(bound.Target);
        Assert.Null(result.Halloween);
        Assert.Null(select.Halloween);
        Assert.Equal(select.Plan!.Signature(), result.Plan!.Signature());
        Assert.Equal(select.Plan.Cost.SubtreeCost, result.Plan.Cost.SubtreeCost, 9);
    }

    [Fact]
    public void InsertReadingItsTarget_AddsAnEagerSpool()
    {
        var catalog = Catalog();
        var (_, plain) = Optimize("INSERT dbo.Target (A) SELECT A FROM dbo.Target;", catalog, withTarget: false);
        var (_, result) = Optimize("INSERT dbo.Target (A) SELECT A FROM dbo.Target;", catalog, withTarget: true);

        Assert.Equal(HalloweenOutcome.EagerSpool, result.Halloween);
        Assert.Equal(PhysicalOperatorKind.TableSpool, result.Plan!.Kind);
        Assert.True(result.Plan.Cost.SubtreeCost > plain.Plan!.Cost.SubtreeCost);
    }

    [Fact]
    public void InsertSortingItsTarget_NeedsNoSpool()
    {
        var (_, result) = Optimize("INSERT dbo.Target (A) SELECT TOP (100) A FROM dbo.Target ORDER BY A;", Catalog(), withTarget: true);

        Assert.Equal(HalloweenOutcome.BlockingOperator, result.Halloween);
    }

    [Theory]
    [InlineData("INSERT dbo.Target (A) SELECT A FROM dbo.Source;")]
    [InlineData("DELETE dbo.Target WHERE A < 100;")]
    public void StatementWithNothingToProtect_NeedsNoProtection(string sql)
    {
        var (_, result) = Optimize(sql, Catalog(), withTarget: true);

        Assert.Equal(HalloweenOutcome.NoProtectionNeeded, result.Halloween);
    }

    [Theory]
    [InlineData("INSERT dbo.Target (A) SELECT A FROM dbo.Target;", null)]
    [InlineData("DELETE dbo.Target WHERE A < 100;", null)]
    [InlineData("UPDATE dbo.Target SET A = 1 WHERE A < 100;", null)]
    public void FilteredIndex_DoesNotKeepAStatementFromAnAnswer(string sql, string? reason)
    {
        var catalog = new DatabaseCatalog();
        catalog.AddOrReplace(Table("Target") with
        {
            Indexes = [new CatalogIndex("FX", CatalogIndexKind.Index, false, ["A"], [], IsFiltered: true, FilterDefinition: "([A]>(10))")],
        });

        var (_, result) = Optimize(sql, catalog, withTarget: true);

        if (reason is null)
        {
            Assert.True(result.Halloween is not null, result.HalloweenDecline);
            return;
        }

        Assert.Null(result.Halloween);
        Assert.Contains(reason, result.HalloweenDecline, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("UPDATE dbo.Target SET A = A + 100000 WHERE A < 50;", true, HalloweenOutcome.BlockingOperator)]
    [InlineData("UPDATE dbo.Target SET A = A + 100000 FROM dbo.Target WITH (INDEX(UX)) WHERE A < 50;", false, HalloweenOutcome.EagerSpool)]
    public void ChangedUniqueKey_IsProtectedBySplitSortOnlyOnTheClusteredIndex(string sql, bool clustered, HalloweenOutcome expected)
    {
        var catalog = new DatabaseCatalog();
        catalog.AddOrReplace(Table("Target") with
        {
            Indexes = [new CatalogIndex("UX", CatalogIndexKind.Index, true, ["A"], [], IsClustered: clustered)],
        });

        var (_, result) = Optimize(sql, catalog, withTarget: true);

        Assert.True(result.Halloween == expected, result.HalloweenDecline ?? result.Plan?.Signature());
    }

    [Theory]
    [InlineData("SET A = 5", true)]
    [InlineData("SET A = @v", true)]
    [InlineData("SET A = A", true)]
    [InlineData("SET A = Target.A", true)]
    [InlineData("SET A = A + 1", false)]
    [InlineData("SET A += 1", false)]
    public void UpdateTarget_MarksConstantWrites(string set, bool constant)
    {
        var target = SqlAlgebrizer.Bind(Parse($"UPDATE dbo.Target {set};"), Catalog()).Target!;

        Assert.Equal(constant, Assert.Single(target.Writes).IsConstant);
    }

    [Theory]
    [InlineData("WHERE B = 3", true)]
    [InlineData("WHERE A > 0 AND 3 = B", true)]
    [InlineData("WHERE B > 3", false)]
    [InlineData("WHERE B = 3 OR A = 1", false)]
    [InlineData("WHERE B = 3.5", false)]
    public void UpdateTarget_AColumnFixedByThePredicateIsAConstantWrite(string where, bool constant)
    {
        var catalog = new DatabaseCatalog();
        catalog.AddOrReplace(Table("Target") with
        {
            Columns =
            [
                new CatalogColumn("A", new SqlType(SqlTypeCategory.Int), false, false, false, false),
                new CatalogColumn("B", new SqlType(SqlTypeCategory.Int), false, false, false, false),
            ],
        });

        var target = SqlAlgebrizer.Bind(Parse($"UPDATE dbo.Target SET A = B {where};"), catalog).Target!;

        Assert.Equal(constant, Assert.Single(target.Writes).IsConstant);
    }

    [Theory]
    [InlineData("SET A = A + 100000")]
    [InlineData("SET A = 5")]
    public void UniqueClusteredKeyThatMovesPartitions_IsSplitAndSorted(string set)
    {
        var catalog = new DatabaseCatalog();
        catalog.AddOrReplace(Table("Target") with
        {
            Indexes = [new CatalogIndex("UX", CatalogIndexKind.Index, true, ["A"], [], IsClustered: true)],
            PartitionSchemeName = "ps",
            PartitioningColumnName = "A",
        });

        var (_, result) = Optimize($"UPDATE dbo.Target {set} WHERE A < 50;", catalog, withTarget: true);

        Assert.True(result.Halloween == HalloweenOutcome.BlockingOperator, result.HalloweenDecline ?? result.Plan?.Signature());
    }

    [Theory]
    [InlineData("UPDATE dbo.Target SET A = Target.A WHERE A < 50;")]
    [InlineData("UPDATE dbo.Target SET B = V WHERE V = 3;")]
    public void KeyThatKeepsItsValue_IsNotSplitAndStillNeedsTheSpool(string sql)
    {
        var catalog = new DatabaseCatalog();
        var column = new CatalogColumn("A", new SqlType(SqlTypeCategory.Int), false, false, false, false);
        catalog.AddOrReplace(Table("Target") with
        {
            Columns = [column, column with { Name = "B" }, column with { Name = "V" }],
            Indexes = [new CatalogIndex("PK", CatalogIndexKind.Index, true, ["A", "B"], [], IsClustered: true)],
        });

        var (_, result) = Optimize(sql, catalog, withTarget: true);

        Assert.True(result.Halloween == HalloweenOutcome.EagerSpool, result.HalloweenDecline ?? result.Plan?.Signature());
    }

    [Theory]
    [InlineData("MERGE dbo.Target AS t USING dbo.Source AS s ON s.A = t.A WHEN MATCHED THEN DELETE;", 2)]
    [InlineData("MERGE dbo.Target AS t USING (SELECT A + 100 AS A FROM dbo.Target) AS s ON s.A = t.A WHEN NOT MATCHED THEN INSERT (A) VALUES (s.A);", 2)]
    public void MergeTarget_CountsItsTableReads(string sql, int reads)
    {
        var target = SqlAlgebrizer.Bind(Parse(sql), Catalog()).Target!;

        Assert.Equal("Target", target.Table.Name);
        Assert.Equal(reads, target.Reads);
    }

    [Fact]
    public void MergeThatDeletesAndUpdates_MakesNoClaim()
    {
        var (_, result) = Optimize(
            "MERGE dbo.Target AS t USING dbo.Source AS s ON s.A = t.A WHEN MATCHED THEN UPDATE SET A = 1 WHEN NOT MATCHED BY SOURCE THEN DELETE;",
            Catalog(),
            withTarget: true);

        Assert.Null(result.Halloween);
    }

    [Fact]
    public void MergeThatOnlyDeletes_NeedsNoSpool()
    {
        var (_, result) = Optimize("MERGE dbo.Target AS t USING dbo.Source AS s ON s.A = t.A WHEN MATCHED THEN DELETE;", Catalog(), withTarget: true);

        Assert.True(result.Halloween is HalloweenOutcome.NoProtectionNeeded or HalloweenOutcome.BlockingOperator, result.HalloweenDecline ?? result.Plan?.Signature());
    }

    [Theory]
    [InlineData(PhysicalOperatorKind.HashJoin, true)]
    [InlineData(PhysicalOperatorKind.MergeJoin, false)]
    public void InsertOnlyMergeThatIsNotLocated_IsProtectedByTheHashBuildOfItsTarget(PhysicalOperatorKind kind, bool satisfied)
    {
        var requirement = Requirement("MERGE dbo.Target AS t USING dbo.Source AS s ON t.A = s.A WHEN NOT MATCHED THEN INSERT (A) VALUES (s.A + 1);");
        var join = new PhysicalPlanNode(kind, "Join", 100.0, 4, OperatorCost.Zero, [Read("Target"), Read("Source")]);

        Assert.Equal(satisfied, requirement.Satisfies(join));
    }

    [Fact]
    public void InsertOnlyMergeThatSpools_ReportsTheEagerSpool()
    {
        var requirement = Requirement("MERGE dbo.Target AS t USING dbo.Source AS s ON t.A = s.A WHEN NOT MATCHED THEN INSERT (A) VALUES (s.A + 1);");
        var spool = new PhysicalPlanNode(
            PhysicalOperatorKind.TableSpool, "Table Spool", 100.0, 4, OperatorCost.Zero, [Read("Target")], new PhysicalPlanMetadata { IsHalloweenSpool = true });
        var join = new PhysicalPlanNode(PhysicalOperatorKind.MergeJoin, "Join", 100.0, 4, OperatorCost.Zero, [spool, Read("Source")]);

        var (outcome, reason) = requirement.Outcome(join);

        Assert.Equal(HalloweenOutcome.EagerSpool, outcome);
        Assert.Null(reason);
    }

    [Theory]
    [InlineData("WHEN MATCHED THEN UPDATE SET B = s.A")]
    [InlineData("WHEN MATCHED THEN UPDATE SET B = s.A WHEN NOT MATCHED THEN INSERT (A, B) VALUES (s.A, s.A)")]
    public void MergeFromAnotherTable_NeedsNoSpool(string actions)
    {
        var catalog = new DatabaseCatalog();
        catalog.AddOrReplace(Table("Source"));
        catalog.AddOrReplace(Table("Target") with
        {
            Columns =
            [
                new CatalogColumn("A", new SqlType(SqlTypeCategory.Int), false, false, false, false),
                new CatalogColumn("B", new SqlType(SqlTypeCategory.Int), false, false, false, false),
            ],
            Indexes = [new CatalogIndex("PK", CatalogIndexKind.Index, true, ["A"], [], IsClustered: true)],
        });

        var (_, result) = Optimize($"MERGE dbo.Target AS t USING dbo.Source AS s ON t.A = s.A {actions};", catalog, withTarget: true);

        Assert.True(result.Halloween == HalloweenOutcome.NoProtectionNeeded, result.HalloweenDecline ?? result.Plan?.Signature());
    }

    [Theory]
    [InlineData("t.A = s.A", "s.A", 1)]
    [InlineData("s.A = t.A AND s.A > 0", "s.A", 1)]
    [InlineData("t.A = s.A", "s.A + 1", 0)]
    [InlineData("t.A > s.A", "s.A", 0)]
    [InlineData("t.A = s.A + 1", "(s.A + 1)", 1)]
    public void MergeTarget_FindsTheInsertLocators(string condition, string value, int locators)
    {
        var sql = $"MERGE dbo.Target AS t USING dbo.Source AS s ON {condition} WHEN NOT MATCHED THEN INSERT (A) VALUES ({value});";

        var actions = SqlAlgebrizer.Bind(Parse(sql), Catalog()).Target!.MergeActions!;

        Assert.True(actions.HasInsert);
        Assert.Equal(locators, actions.InsertLocatorColumnIds.Count);
    }

    [Theory]
    [InlineData(1u, 2u, true)]
    [InlineData(2u, 2u, false)]
    [InlineData(1u, 1u, false)]
    public void MergeInfo_IsSimpleForReadColumnsThatAreLocatedAndNotUpdated(uint read, uint updated, bool expected)
    {
        Assert.Equal(expected, new HalloweenMergeInfo([updated], [1u]).IsSimpleFor([read]));
    }

    [Theory]
    [InlineData(1u, 2u, true)]
    [InlineData(2u, 2u, false)]
    [InlineData(3u, 2u, true)]
    public void MergeInfo_WithoutAnInsertIsSimpleForReadColumnsThatAreNotUpdated(uint read, uint updated, bool expected)
    {
        Assert.Equal(expected, new HalloweenMergeInfo([updated], [1u], HasInsert: false).IsSimpleFor([read]));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void MergeInfo_WithNoReadColumnsIsSimpleOnlyWithoutAnInsert(bool hasInsert, bool expected)
    {
        Assert.Equal(expected, new HalloweenMergeInfo([2u], [1u], hasInsert).IsSimpleFor(null));
    }

    [Theory]
    [InlineData(160, 1, 0.013125, 0.0073004)]
    [InlineData(170, 1, 0.013125, 0.0757004)]
    [InlineData(160, 4, 0.00328125, 0.0018251)]
    [InlineData(170, 4, 0.00328125, 0.0189251)]
    public void EagerSpool_CostsWhatTheServerShows(int compatibilityLevel, int dop, double io, double cpu)
    {
        var scan = OptCostLines.FromTotals(0.0033, 0.065282, 0.0033, 0.065282, 0.0033, 0.065282, 20000.0, new CpuIo(0.022157, 0.043125));

        var cost = LazyTableSpoolCostModel.EagerCost(scan, new OperatorCost(0.043125, 0.022157, 0.065282), 20000.0, 4, 0.0, compatibilityLevel, dop);

        Assert.Equal(io, cost.IoCost, 8);
        Assert.Equal(cpu, cost.CpuCost, 8);
    }

    [Fact]
    public void EagerSpool_IsCostedOverAComputeScalar()
    {
        var scanLines = OptCostLines.FromTotals(0.0033, 0.065282, 0.0033, 0.065282, 0.0033, 0.065282, 20000.0, new CpuIo(0.022157, 0.043125));
        var scan = new OperatorCost(0.043125, 0.022157, 0.065282, Lines: scanLines);
        var computed = OperatorCostModel.CostComputeScalar(scan, 20000.0, CostModelContext.Serial());

        var cost = LazyTableSpoolCostModel.EagerCost(computed.Lines!, computed, 20000.0, 4, 0.0, 160, 1);

        Assert.Equal(0.002, computed.CpuCost, 8);
        Assert.Equal(0.065282 + 0.002 + 0.013125 + 0.0073004, cost.SubtreeCost, 8);
    }

    private static (BoundQuery Bound, OptimizationResult Result) Optimize(string sql, DatabaseCatalog catalog, bool withTarget)
    {
        var bound = SqlAlgebrizer.Bind(Parse(sql), catalog);
        var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog);
        var result = CascadesEngine.OptimizeRelOp(
            normalized,
            bound.ColRefs,
            CardinalityModelOptions.New(160),
            CostModelContext.Serial(),
            hints: bound.QueryHints,
            catalog: catalog,
            target: withTarget ? bound.Target : null);
        return (bound, result);
    }

    private static TSqlStatement Parse(string sql)
    {
        var parsed = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(parsed.HasErrors);
        return ((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];
    }

    private static DatabaseCatalog Catalog()
    {
        var catalog = new DatabaseCatalog();
        catalog.AddOrReplace(Table("Source"));
        catalog.AddOrReplace(Table("Target"));
        return catalog;
    }

    private static CatalogTable Table(string name) => new(
        SchemaName: "dbo",
        Name: name,
        Kind: CatalogTableKind.Table,
        Columns: [new CatalogColumn("A", new SqlType(SqlTypeCategory.Int), false, false, false, false)],
        Indexes: [],
        SourcePath: $"dbo.{name}",
        SourceLine: 0,
        RowCount: 20000,
        DataPageCount: 40);
}
