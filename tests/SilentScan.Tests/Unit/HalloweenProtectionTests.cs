using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class HalloweenProtectionTests
{
    [Theory]
    [InlineData("SELECT A FROM dbo.Source;")]
    [InlineData("UPDATE dbo.Source SET A = 1;")]
    public void StatementThatIsNeitherInsertSelectNorDelete_HasNoDmlTarget(string sql)
    {
        Assert.Null(SqlAlgebrizer.Bind(Parse(sql), Catalog()).Target);
    }

    [Theory]
    [InlineData("INSERT dbo.Target (A) SELECT s.A FROM dbo.Source s JOIN dbo.Target t ON t.A = s.A;", "joins")]
    [InlineData("INSERT dbo.Target (A) SELECT A FROM dbo.Source WHERE A IN (SELECT A FROM dbo.Target);", "subquery")]
    [InlineData("DELETE dbo.Target WHERE A IN (SELECT A FROM dbo.Target);", "subquery")]
    public void TargetWithAnUnportedReadShape_IsDeclinedWithItsReason(string sql, string reason)
    {
        var (bound, result) = Optimize(sql, Catalog(), withTarget: true);

        Assert.Equal("Target", bound.Target!.Table.Name);
        Assert.Null(result.Halloween);
        Assert.Contains(reason, result.HalloweenDecline, StringComparison.Ordinal);
    }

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
