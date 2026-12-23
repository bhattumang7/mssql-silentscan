using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class OuterJoinToAntiSemiJoinTests
{
    [Theory]
    [InlineData("SELECT a.Id FROM dbo.L a LEFT JOIN dbo.R b ON a.Id = b.Id WHERE b.Id IS NULL", 170, true)]
    [InlineData("SELECT a.Id FROM dbo.R b RIGHT JOIN dbo.L a ON a.Id = b.Id WHERE b.Id IS NULL", 170, true)]
    [InlineData("SELECT a.Id FROM dbo.L a LEFT JOIN dbo.R b ON a.Id = b.Id WHERE b.Req IS NULL", 170, true)]
    [InlineData("SELECT a.Id FROM dbo.L a LEFT JOIN dbo.R b ON a.Id = b.Id WHERE b.Id IS NULL OPTION (FORCE ORDER)", 170, true)]
    [InlineData("SELECT a.Id FROM dbo.R b RIGHT JOIN dbo.L a ON a.Id = b.Id WHERE b.Id IS NULL OPTION (FORCE ORDER)", 170, false)]
    [InlineData("SELECT a.Id FROM dbo.R b RIGHT HASH JOIN dbo.L a ON a.Id = b.Id WHERE b.Id IS NULL", 170, false)]
    [InlineData("SELECT a.Id FROM dbo.L a LEFT JOIN dbo.R b ON a.k = b.k WHERE b.k IS NULL", 170, true)]
    [InlineData("SELECT a.Id FROM dbo.L a LEFT JOIN dbo.R b ON a.Id = b.Id WHERE b.k IS NULL", 170, false)]
    [InlineData("SELECT a.Id FROM dbo.L a LEFT JOIN dbo.R b ON a.Id = b.Id WHERE b.Id IS NULL AND b.k IS NULL", 170, true)]
    [InlineData("SELECT a.Id FROM dbo.L a LEFT JOIN dbo.R b ON a.Id = b.Id WHERE b.Id IS NULL OR a.k = 1", 170, false)]
    [InlineData("SELECT a.Id FROM dbo.L a LEFT JOIN dbo.R b ON a.Id = b.Id WHERE b.Id IS NULL", 160, false)]
    [InlineData("SELECT a.Id FROM dbo.L a LEFT JOIN dbo.R b ON a.Id = b.Id WHERE b.Id IS NULL OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'))", 160, true)]
    [InlineData("SELECT a.Id FROM dbo.L a LEFT JOIN dbo.R b ON a.Id = b.Id WHERE b.Id IS NULL OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160'))", 170, false)]
    public void NullTestOverOuterJoinBecomesAntiSemiJoin(string sql, int compatibilityLevel, bool antiSemi)
    {
        var join = FindJoin(Normalize(sql, compatibilityLevel));
        Assert.Equal(antiSemi, join is { Kind: JoinKind.LeftAntiSemi });
    }

    [Fact]
    public void RightOuterJoinPutsThePreservedSideOnTheLeft()
    {
        var join = FindJoin(Normalize("SELECT a.Id FROM dbo.R b RIGHT JOIN dbo.L a ON a.Id = b.Id WHERE b.Id IS NULL", 170));
        Assert.NotNull(join);
        Assert.Equal("L", TableName(join.Left));
        Assert.Equal("R", TableName(join.Right));
    }

    [Fact]
    public void TheAntiSemiJoinDoesNotCarryTheHintOfTheOuterJoin()
    {
        var join = FindJoin(Normalize("SELECT a.Id FROM dbo.L a LEFT HASH JOIN dbo.R b ON a.Id = b.Id WHERE b.Id IS NULL", 170));
        Assert.NotNull(join);
        Assert.Equal(JoinKind.LeftAntiSemi, join.Kind);
        Assert.Equal(Microsoft.SqlServer.TransactSql.ScriptDom.JoinHint.None, join.Hint);
        Assert.Equal(Microsoft.SqlServer.TransactSql.ScriptDom.JoinHint.Hash, join.ReplacedHint);
    }

    private static RelOp Normalize(string sql, int compatibilityLevel)
    {
        var parsed = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(parsed.HasErrors);
        var select = Assert.IsType<SelectStatement>(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
        var catalog = new DatabaseCatalog { CompatibilityLevel = compatibilityLevel };
        catalog.AddOrReplace(Table("L", ("Id", false), ("k", true)));
        catalog.AddOrReplace(Table("R", ("Id", false), ("k", true), ("Req", false)));
        var bound = SqlAlgebrizer.Bind(select, catalog);
        return QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog, hints: bound.QueryHints);
    }

    private static CatalogTable Table(string name, params (string Column, bool Nullable)[] columns)
    {
        var type = new SqlType(SqlTypeCategory.Int);
        return new CatalogTable(
            "dbo",
            name,
            CatalogTableKind.Table,
            [.. columns.Select(column => new CatalogColumn(column.Column, type, column.Nullable, false, false, false))],
            [],
            "t.sql",
            1,
            RowCount: 1000);
    }

    private static RelJoin? FindJoin(RelOp op) => op switch
    {
        RelJoin join => join,
        RelSelect select => FindJoin(select.Child),
        RelProject project => FindJoin(project.Child),
        _ => null,
    };

    private static string? TableName(RelOp op) => op switch
    {
        RelGet get => get.Table.Name,
        RelSelect select => TableName(select.Child),
        RelProject project => TableName(project.Child),
        _ => null,
    };
}
