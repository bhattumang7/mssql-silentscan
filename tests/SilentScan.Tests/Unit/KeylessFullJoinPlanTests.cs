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

public sealed class KeylessFullJoinPlanTests
{
    [Theory]
    [InlineData("SELECT l.A FROM dbo.L l FULL JOIN dbo.R r ON l.A < r.A;")]
    [InlineData("SELECT l.A FROM dbo.L l FULL JOIN dbo.R r ON l.A > r.A;")]
    [InlineData("SELECT l.A FROM dbo.L l FULL JOIN dbo.R r ON 1 = 1;")]
    [InlineData("SELECT l.A FROM dbo.L l FULL JOIN dbo.R r ON l.A < r.A OPTION (MERGE JOIN);")]
    public void FullJoinWithoutEquality_UsesAManyToManyMergeJoin(string sql)
    {
        var result = Optimize(sql);

        var join = Assert.Single(Joins(result.Plan!));
        Assert.Equal(PhysicalOperatorKind.MergeJoin, join.Kind);
        Assert.Equal(0, join.Details.KeyColumnCount);
        Assert.True(join.Details.IsManyToMany);
    }

    [Fact]
    public void FullJoinWithoutEquality_UnderLoopHint_ConcatenatesAnOuterAndAnAntiLoopJoin()
    {
        var result = Optimize("SELECT l.A FROM dbo.L l FULL JOIN dbo.R r ON l.A < r.A OPTION (LOOP JOIN);");

        var joins = Joins(result.Plan!).ToList();
        Assert.Equal(2, joins.Count);
        Assert.All(joins, join => Assert.Equal(PhysicalOperatorKind.NestedLoopsJoin, join.Kind));
        Assert.Contains(Nodes(result.Plan!), node => node.Kind == PhysicalOperatorKind.Concatenation);
    }

    [Fact]
    public void FullJoinWithoutEquality_UnderHashHint_HasNoPlan()
    {
        var result = Optimize("SELECT l.A FROM dbo.L l FULL JOIN dbo.R r ON l.A < r.A OPTION (HASH JOIN);");

        Assert.Null(result.Plan);
    }

    [Theory]
    [InlineData("SELECT l.A, r.A FROM dbo.L l FULL JOIN dbo.R r ON 1 = 0;")]
    [InlineData("SELECT l.A, r.A FROM dbo.L l FULL JOIN dbo.R r ON 1 = NULL;")]
    public void FullJoinOnAFalseConstant_ConcatenatesBothInputs(string sql)
    {
        var result = Optimize(sql);

        Assert.Empty(Joins(result.Plan!));
        Assert.Contains(Nodes(result.Plan!), node => node.Kind == PhysicalOperatorKind.Concatenation);
        Assert.Equal(2000.0, result.Plan!.EstimatedRows, 6);
    }

    private static IEnumerable<PhysicalPlanNode> Nodes(PhysicalPlanNode node) => node.Children.SelectMany(Nodes).Prepend(node);

    private static IEnumerable<PhysicalPlanNode> Joins(PhysicalPlanNode node) => Nodes(node).Where(n =>
        n.Kind is PhysicalOperatorKind.NestedLoopsJoin or PhysicalOperatorKind.HashJoin or PhysicalOperatorKind.MergeJoin);

    private static OptimizationResult Optimize(string sql)
    {
        var catalog = new DatabaseCatalog();
        catalog.AddOrReplace(Table("L"));
        catalog.AddOrReplace(Table("R"));
        var parsed = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(parsed.HasErrors);
        var bound = SqlAlgebrizer.Bind(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0], catalog);
        return CascadesEngine.OptimizeRelOp(
            QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog),
            bound.ColRefs,
            CardinalityModelOptions.New(160),
            CostModelContext.Serial(),
            hints: bound.QueryHints,
            catalog: catalog);
    }

    private static CatalogTable Table(string name) => new(
        SchemaName: "dbo",
        Name: name,
        Kind: CatalogTableKind.Table,
        Columns: [new CatalogColumn("A", new SqlType(SqlTypeCategory.Int), false, false, false, false)],
        Indexes: [],
        SourcePath: $"dbo.{name}",
        SourceLine: 0,
        RowCount: 1000,
        DataPageCount: 3);
}
