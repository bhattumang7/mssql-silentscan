using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using Xunit;

namespace SilentScan.Tests.Unit;

public sealed class ExistenceJoinDecorrelationTests
{
    private const string Ddl =
        "CREATE TABLE dbo.ea (Id int NOT NULL PRIMARY KEY, x int NOT NULL, n int NOT NULL);"
        + " CREATE TABLE dbo.eb (Id int NOT NULL PRIMARY KEY, x int NOT NULL, z int NOT NULL);"
        + " CREATE TABLE dbo.ec (Id int NOT NULL PRIMARY KEY, x int NOT NULL);";

    [Theory]
    [InlineData("b.Id = a.Id AND CHECKSUM(a.n, b.z) = @v AND CHECKSUM(a.x, b.x) = @v", 1, 2)]
    [InlineData("b.Id = a.Id AND b.z = a.n + 1", 1, 1)]
    [InlineData("b.Id = a.Id AND (b.z = a.n OR b.x = 1)", 1, 1)]
    [InlineData("b.z + a.n > 5 AND b.x <> a.x", 1, 1)]
    public void EveryConditionReadingTheOuterRowMovesToTheJoin(string condition, int comparisons, int residuals)
    {
        var join = Join($"DECLARE @v int; SELECT a.Id FROM dbo.ea a WHERE EXISTS (SELECT 1 FROM dbo.eb b WHERE {condition});");

        Assert.Equal(JoinKind.LeftSemi, join.Kind);
        Assert.False(join.IsApply);
        Assert.Equal(comparisons, join.Predicates.Count);
        var conjuncts = new List<ScalarOp>();
        ScalarOp.CollectConjuncts(join.ResidualPredicate!, conjuncts);
        Assert.Equal(residuals, conjuncts.Count);
    }

    [Fact]
    public void AnOuterOnlyConditionOfASemiJoinFiltersTheOuterInput()
    {
        var join = Join("SELECT a.Id FROM dbo.ea a WHERE EXISTS (SELECT 1 FROM dbo.eb b WHERE b.Id = a.Id AND a.x = 5);");

        Assert.False(join.IsApply);
        Assert.Null(join.ResidualPredicate);
        Assert.Single(join.Predicates);
        Assert.IsType<RelSelect>(join.Left);
    }

    [Fact]
    public void AnOuterOnlyConditionOfAnAntiSemiJoinStaysInTheJoin()
    {
        var join = Join("SELECT a.Id FROM dbo.ea a WHERE NOT EXISTS (SELECT 1 FROM dbo.eb b WHERE b.Id = a.Id AND a.x = 5);");

        Assert.Equal(JoinKind.LeftAntiSemi, join.Kind);
        Assert.False(join.IsApply);
        Assert.IsType<ScaComp>(join.ResidualPredicate);
        Assert.IsType<RelGet>(join.Left);
    }

    [Theory]
    [InlineData("SELECT a.Id FROM dbo.ea a WHERE a.x IN (SELECT b.x FROM dbo.eb b WHERE b.Id = a.Id);")]
    [InlineData("SELECT a.Id FROM dbo.ea a WHERE a.x NOT IN (SELECT b.x FROM dbo.eb b WHERE b.Id = a.Id);")]
    [InlineData("SELECT a.Id FROM dbo.ea a WHERE EXISTS (SELECT 1 FROM dbo.eb b JOIN dbo.ec c ON c.Id = b.z AND c.x = a.x WHERE b.Id = a.Id);")]
    public void TheComparisonsOfInAndOfAJoinedSubqueryBecomeJoinColumns(string sql)
    {
        var join = Join(sql);

        Assert.False(join.IsApply);
        Assert.Equal(2, join.Predicates.Count);
    }

    [Theory]
    [InlineData("SELECT a.Id FROM dbo.ea a WHERE EXISTS (SELECT TOP (1) 1 FROM dbo.eb b WHERE b.Id = a.Id);")]
    [InlineData("SELECT a.Id FROM dbo.ea a WHERE EXISTS (SELECT b.x FROM dbo.eb b WHERE b.Id = a.Id GROUP BY b.x);")]
    [InlineData("SELECT a.Id FROM dbo.ea a WHERE EXISTS (SELECT 1 FROM dbo.eb b LEFT JOIN dbo.ec c ON c.Id = b.Id AND c.x = a.x WHERE b.Id = a.Id);")]
    public void AnOuterReferenceBelowAnUnportedOperatorKeepsTheApply(string sql)
    {
        var join = Join(sql);

        Assert.True(join.IsApply);
    }

    [Theory]
    [InlineData("SELECT a.Id FROM dbo.ea a JOIN dbo.eb b ON b.Id = a.Id WHERE CHECKSUM(a.n, b.z) = 5;")]
    [InlineData("SELECT a.Id FROM dbo.ea a JOIN dbo.eb b ON b.Id = a.Id WHERE a.x < b.x;")]
    [InlineData("SELECT a.Id FROM dbo.ea a, dbo.eb b WHERE a.x < b.x;")]
    public void AFilterReadingBothInputsOfAnInnerJoinJoinsIt(string sql)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Ddl)]);
        var parsed = SqlScriptParser.ParseText("q.sql", sql);
        var statement = (SelectStatement)((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(statement, catalog);

        var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog);

        var join = Assert.IsType<RelJoin>(Assert.IsType<RelProject>(normalized).Child);
        Assert.NotNull(join.ResidualPredicate);
    }

    [Fact]
    public void TwoReferencesOfOneTableUnderOneAliasAreToldApart()
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Ddl)]);
        var parsed = SqlScriptParser.ParseText("q.sql", "SELECT a.Id FROM dbo.ea a WHERE EXISTS (SELECT 1 FROM dbo.ea a WHERE a.x = a.n);");
        var statement = (SelectStatement)((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];

        var bound = SqlAlgebrizer.Bind(statement, catalog);

        var references = bound.ColRefs.All.Where(column => column.BaseTable is not null).GroupBy(column => column.TableReference).ToList();
        Assert.Equal(2, references.Count);
        Assert.All(references, reference => Assert.Equal(3, reference.Count()));
    }

    private static RelJoin Join(string sql)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Ddl)]);
        var parsed = SqlScriptParser.ParseText("q.sql", sql);
        var statement = ((TSqlScript)parsed.Fragment!).Batches
            .SelectMany(batch => batch.Statements)
            .OfType<SelectStatement>()
            .Single();
        var bound = SqlAlgebrizer.Bind(statement, catalog);
        return Find(QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog))!;
    }

    private static RelJoin? Find(RelOp op) => op switch
    {
        RelJoin join => join,
        RelProject project => Find(project.Child),
        RelSelect select => Find(select.Child),
        _ => null,
    };
}
