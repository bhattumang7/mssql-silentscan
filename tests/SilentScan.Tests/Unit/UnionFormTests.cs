using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Unit;

public sealed class UnionFormTests
{
    private const string Ddl = """
        CREATE TABLE dbo.a(K int NOT NULL PRIMARY KEY CLUSTERED, X int NOT NULL, Y int NOT NULL);
        CREATE TABLE dbo.b(K int NOT NULL PRIMARY KEY CLUSTERED, X int NOT NULL, Y int NOT NULL);
        """;

    [Theory]
    [InlineData("SELECT X, Y FROM dbo.a UNION SELECT X, Y FROM dbo.b OPTION (HASH UNION)", PhysicalOperatorKind.HashUnion)]
    [InlineData("SELECT X, Y FROM dbo.a UNION SELECT X, Y FROM dbo.b OPTION (MERGE UNION)", PhysicalOperatorKind.MergeUnion)]
    [InlineData("SELECT K, X FROM dbo.a UNION SELECT K, X FROM dbo.b UNION SELECT K, Y FROM dbo.b OPTION (MERGE UNION)", PhysicalOperatorKind.MergeUnion)]
    public void AUnionHintGivesTheHintedForm(string sql, PhysicalOperatorKind kind)
    {
        var result = Optimize(sql);

        Assert.Null(result.ErrorNumber);
        Assert.Contains(kind, Kinds(result.Plan!));
    }

    [Fact]
    public void ConcatUnionLeavesNeitherUnionOperator()
    {
        var kinds = Kinds(Optimize("SELECT X, Y FROM dbo.a UNION SELECT X, Y FROM dbo.b OPTION (CONCAT UNION)").Plan!).ToList();

        Assert.Contains(PhysicalOperatorKind.Concatenation, kinds);
        Assert.DoesNotContain(PhysicalOperatorKind.HashUnion, kinds);
        Assert.DoesNotContain(PhysicalOperatorKind.MergeUnion, kinds);
    }

    [Fact]
    public void AHashUnionOfMoreThanTwentyInputsHasNoPlan()
    {
        var sql = string.Join(" UNION ", Enumerable.Range(0, 21).Select(static i => $"SELECT X, Y FROM dbo.a WHERE K = {i}"))
            + " OPTION (HASH UNION)";

        var result = Optimize(sql);

        Assert.Equal(8622, result.ErrorNumber);
        Assert.Null(result.Plan);
    }

    [Fact]
    public void TheHashUnionLocalCostFollowsTheTermsOfTheEngine()
    {
        var context = CostModelContext.From(new DatabaseCatalog(), statementMaxDop: 1);

        var cost = HashUnionCost.Local(new HashUnionLocalInput(2000.0, 100.0, 1872.5081, 500.0, 25.0, 2, FastHash: false), context);

        Assert.Equal(0.043174579, cost.Cpu, 8);
        Assert.Equal(0.0, cost.Io);
    }

    [Theory]
    [InlineData(10000.0, 100.0, 2000.0, 50.0, 125.0)]
    [InlineData(2000.0, 2000.0, 2000.0, 2000.0, 3000.0)]
    public void DistinctColumnSetsOverAUnionAreTheLargestPlusHalfOfTheOthers(
        double leftRows,
        double leftDistinct,
        double rightRows,
        double rightDistinct,
        double expected)
    {
        var options = CardinalityModelOptions.New(170);
        var (_, union) = GroupByAndSetOpCeCalculator.EstimateUnionAll(
            Input(leftRows, leftDistinct, 1),
            Input(rightRows, rightDistinct, 3),
            [new UnionColumnMap(new ColRefId(5), new ColRefId(1), new ColRefId(3)), new UnionColumnMap(new ColRefId(6), new ColRefId(2), new ColRefId(4))],
            options);

        var (rows, _) = GroupByAndSetOpCeCalculator.EstimateGroupBy(union, [new ColRefId(5), new ColRefId(6)], false, options, unionDistinct: true);

        Assert.Equal(expected, rows, 6);
    }

    private static EngineStatsState Input(double rows, double distinct, int first)
    {
        var columns = new[] { new ColRefId(first), new ColRefId(first + 1) };
        return new EngineStatsState(
            rows,
            rows,
            columns.ToDictionary(static column => column, column => new ColRefStatInfo(column, null, null, null, distinct, 0.0, 4.0, false, false)),
            [new MultiColDensity(EquatableList.From(columns), 1.0 / distinct, 8.0)],
            [],
            ConstraintProperty.Empty);
    }

    private static IEnumerable<PhysicalOperatorKind> Kinds(PhysicalPlanNode node) =>
        node.Children.SelectMany(Kinds).Prepend(node.Kind);

    private static OptimizationResult Optimize(string sql)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Ddl)]);
        return CascadesEngine.Optimize(
            ((TSqlScript)SqlScriptParser.ParseText("query", sql).Fragment!).Batches[0].Statements.OfType<SelectStatement>().Single(),
            catalog,
            CardinalityModelOptions.New(170),
            CostModelContext.From(catalog, statementMaxDop: 1));
    }
}
