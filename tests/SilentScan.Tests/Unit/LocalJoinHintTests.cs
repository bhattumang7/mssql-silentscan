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

public sealed class LocalJoinHintTests
{
    [Theory]
    [InlineData("LOOP", PhysicalOperatorKind.NestedLoopsJoin)]
    [InlineData("HASH", PhysicalOperatorKind.HashJoin)]
    [InlineData("MERGE", PhysicalOperatorKind.MergeJoin)]
    public void LocalHint_FixesTheAlgorithm(string hint, PhysicalOperatorKind expected)
    {
        var result = Optimize($"SELECT a.A FROM dbo.Small a INNER {hint} JOIN dbo.Large b ON b.A = a.A;");

        Assert.Equal([expected], Joins(result.Plan!).Select(node => node.Kind));
    }

    [Theory]
    [InlineData("dbo.Small", "dbo.Large")]
    [InlineData("dbo.Large", "dbo.Small")]
    public void LocalHint_KeepsTheWrittenOrder(string first, string second)
    {
        var result = Optimize($"SELECT a.A FROM {first} a INNER LOOP JOIN {second} b ON b.A = a.A;");

        var join = Assert.Single(Joins(result.Plan!));
        Assert.Equal(first, FirstTable(join.Children[0]));
        Assert.Equal(second, FirstTable(join.Children[1]));
    }

    [Theory]
    [InlineData("HASH", "LOOP JOIN", "Msg 1042")]
    [InlineData("MERGE", "HASH JOIN, LOOP JOIN", "Msg 1042")]
    [InlineData("REMOTE", "HASH JOIN", "Msg 1071")]
    public void LocalHintOutsideTheQueryHints_IsAnError(string hint, string option, string error)
    {
        var result = Optimize($"SELECT a.A FROM dbo.Small a INNER {hint} JOIN dbo.Large b ON b.A = a.A OPTION ({option});");

        Assert.Null(result.Plan);
        Assert.Contains(error, result.UnmodeledReason, StringComparison.Ordinal);
    }

    [Fact]
    public void LocalHintAllowedByTheQueryHints_Plans()
    {
        var result = Optimize("SELECT a.A FROM dbo.Small a INNER HASH JOIN dbo.Large b ON b.A = a.A OPTION (HASH JOIN, LOOP JOIN);");

        Assert.Equal(PhysicalOperatorKind.HashJoin, Assert.Single(Joins(result.Plan!)).Kind);
    }

    [Fact]
    public void DifferentHintsInOneStatement_EachFixTheirOwnJoin()
    {
        var result = Optimize("SELECT a.A FROM dbo.Small a INNER HASH JOIN dbo.Large b ON b.A = a.A INNER LOOP JOIN dbo.Other c ON c.A = a.A;");

        Assert.Equal([PhysicalOperatorKind.NestedLoopsJoin, PhysicalOperatorKind.HashJoin], Joins(result.Plan!).Select(node => node.Kind));
    }

    private static IEnumerable<PhysicalPlanNode> Joins(PhysicalPlanNode node)
    {
        var below = node.Children.SelectMany(Joins);
        return node.Kind is PhysicalOperatorKind.NestedLoopsJoin or PhysicalOperatorKind.HashJoin or PhysicalOperatorKind.MergeJoin
            ? below.Prepend(node)
            : below;
    }

    private static string? FirstTable(PhysicalPlanNode node) =>
        node.Metadata?.Table?.QualifiedName ?? node.Children.Select(FirstTable).FirstOrDefault(name => name is not null);

    private static OptimizationResult Optimize(string sql)
    {
        var catalog = new DatabaseCatalog();
        catalog.AddOrReplace(Table("Small", 100));
        catalog.AddOrReplace(Table("Large", 100000));
        catalog.AddOrReplace(Table("Other", 1000));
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

    private static CatalogTable Table(string name, long rows) => new(
        SchemaName: "dbo",
        Name: name,
        Kind: CatalogTableKind.Table,
        Columns: [new CatalogColumn("A", new SqlType(SqlTypeCategory.Int), false, false, false, false)],
        Indexes: [],
        SourcePath: $"dbo.{name}",
        SourceLine: 0,
        RowCount: rows,
        DataPageCount: (rows / 500) + 1);
}
