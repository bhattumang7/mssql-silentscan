using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class ImpliedJoinFilterTests
{
    [Theory]
    [InlineData("SELECT a.K FROM dbo.L a INNER JOIN dbo.R b ON a.K = b.K WHERE a.K <= 100;", "R.K<=100", 1)]
    [InlineData("SELECT a.K FROM dbo.L a INNER JOIN dbo.R b ON a.K = b.K WHERE b.K > 100;", "L.K>100", 1)]
    [InlineData("SELECT a.K FROM dbo.L a INNER JOIN dbo.R b ON a.K = b.K WHERE a.K BETWEEN 5 AND 9;", "R.K<=9;R.K>=5", 1)]
    [InlineData("SELECT a.K FROM dbo.L a INNER JOIN dbo.R b ON a.K = b.K WHERE a.K IN (9, 5, 7);", "R.K<=9;R.K>=5", 1)]
    [InlineData("SELECT a.K FROM dbo.L a INNER JOIN dbo.R b ON a.S = b.S WHERE a.S LIKE 'name-1%';", "R.S<name-2;R.S>=name-0\u00fe", 1)]
    [InlineData("SELECT a.K FROM dbo.L a LEFT JOIN dbo.R b ON a.K = b.K WHERE a.K <= 100;", "R.K<=100", 1)]
    [InlineData("SELECT a.K FROM dbo.L a LEFT JOIN dbo.R b ON a.K = b.K AND b.K <= 100;", "", 1)]
    [InlineData("SELECT a.K FROM dbo.L a INNER JOIN dbo.R b ON a.K = b.Big WHERE a.K <= 100;", "R.Big<=100", 1)]
    [InlineData("SELECT a.K FROM dbo.L a INNER JOIN dbo.R b ON a.K = b.K WHERE a.K IS NOT NULL;", "", 1)]
    [InlineData("SELECT a.K FROM dbo.L a INNER JOIN dbo.R b ON a.K = b.K WHERE a.K <= 100 OPTION (QUERYTRACEON 2324);", "", 1)]
    public void DerivesTheBoundsOfOneJoinColumnOnTheOther(string sql, string derived, int joinPredicates)
    {
        var plain = Normalized(sql, derive: false);
        var result = Normalized(sql, derive: true);

        var added = Comparisons(result.Root, result.Columns).Except(Comparisons(plain.Root, plain.Columns)).Order(StringComparer.Ordinal);
        Assert.Equal(derived, string.Join(';', added));
        Assert.Equal(joinPredicates, Joins(result.Root).Sum(join => join.Predicates.Count));
    }

    [Theory]
    [InlineData("SELECT a.K FROM dbo.L a INNER JOIN dbo.R b ON a.K = b.K WHERE a.K = 5;", 0)]
    [InlineData("SELECT a.K FROM dbo.L a INNER JOIN dbo.R b ON a.K = b.K WHERE a.K = 5 OPTION (HASH JOIN);", 1)]
    [InlineData("SELECT a.K FROM dbo.L a INNER JOIN dbo.R b ON a.K = b.K WHERE a.K = 5 OPTION (QUERYTRACEON 2324);", 0)]
    public void CopiesAConstantToTheOtherJoinColumn(string sql, int joinPredicates)
    {
        var result = Normalized(sql, derive: true);

        Assert.Equal(["L.K=5", "R.K=5"], Comparisons(result.Root, result.Columns).Order(StringComparer.Ordinal));
        Assert.Equal(joinPredicates, Joins(result.Root).Sum(join => join.Predicates.Count));
    }

    [Fact]
    public void CarriesABoundAcrossTwoJoins()
    {
        var result = Normalized(
            "SELECT a.K FROM dbo.L a INNER JOIN dbo.R b ON a.K = b.K INNER JOIN dbo.M c ON c.K = b.K WHERE a.K <= 100;",
            derive: true);

        Assert.Equal(["L.K<=100", "M.K<=100", "R.K<=100"], Comparisons(result.Root, result.Columns).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void CopiesADateTimeConstantAsTheValueTheComparisonConversionProduces()
    {
        var result = Normalized(
            "SELECT a.K FROM dbo.L a INNER JOIN dbo.R b ON a.T = b.T WHERE a.T = '2020-04-10';",
            derive: true);

        var constants = All(result.Root)
            .OfType<RelSelect>()
            .SelectMany(select => ScalarOp.FlattenConjuncts(select.Predicate))
            .OfType<ScaComp>()
            .Where(comparison => comparison is { Left: ScaColRef, Right: ScaConst }
                && result.Columns.Get(((ScaColRef)comparison.Left).ColRef).BaseTable!.Name == "R")
            .Select(comparison => ((ScaConst)comparison.Right).Value);

        Assert.Equal(new DateTime(2020, 4, 10, 0, 0, 0, DateTimeKind.Unspecified), Assert.Single(constants));
    }

    [Fact]
    public void ABoundBesideAnInListLeavesTheListedValuesInsideIt()
    {
        var colRefs = new ColRefTable();
        var table = Table("L");
        var key = colRefs.AllocateBaseColumn(table, table.Columns[0], "L");
        var column = new ScaColRef(key);
        var type = new SqlType(SqlTypeCategory.Int);
        var predicate = new ScaLogical(
            LogicalBoolOp.And,
            EquatableList.Of<ScalarOp>(
                new ScaInList(column, EquatableList.Of<ScalarOp>(new ScaConst(5, type, false), new ScaConst(7, type, false), new ScaConst(150, type, false)), false),
                new ScaComp(ComparisonOperator.GreaterThanOrEqual, column, new ScaConst(7, type, false))));

        var normalized = FilterSubsumptionEngine.Normalize(predicate, ColRefSet.From([key]), colRefs);

        var list = Assert.IsType<ScaInList>(Assert.Single(normalized.Conjuncts));
        Assert.Equal([7, 150], list.Values.Select(value => (int)((ScaConst)value).Value!));
    }

    private static IEnumerable<RelOp> Children(RelOp op) => op switch
    {
        RelSelect select => [select.Child],
        RelProject project => [project.Child],
        RelSort sort => [sort.Child],
        RelTop top => [top.Child],
        RelJoin join => [join.Left, join.Right],
        _ => [],
    };

    private static IEnumerable<RelOp> All(RelOp op) => Children(op).SelectMany(All).Prepend(op);

    private static IEnumerable<RelJoin> Joins(RelOp op) => All(op).OfType<RelJoin>();

    private static IEnumerable<string> Comparisons(RelOp op, ColRefTable columns) =>
        All(op)
            .OfType<RelSelect>()
            .SelectMany(select => ScalarOp.FlattenConjuncts(select.Predicate))
            .OfType<ScaComp>()
            .Where(comparison => comparison is { Left: ScaColRef, Right: ScaConst })
            .Select(comparison =>
            {
                var column = columns.Get(((ScaColRef)comparison.Left).ColRef);
                return $"{column.BaseTable!.Name}.{column.BaseColumnName}{Symbol(comparison.Operator)}{((ScaConst)comparison.Right).Value}";
            });

    private static string Symbol(ComparisonOperator comparison) => comparison switch
    {
        ComparisonOperator.Equal => "=",
        ComparisonOperator.LessThan => "<",
        ComparisonOperator.LessThanOrEqual => "<=",
        ComparisonOperator.GreaterThan => ">",
        ComparisonOperator.GreaterThanOrEqual => ">=",
        _ => "<>",
    };

    private static (RelOp Root, ColRefTable Columns) Normalized(string sql, bool derive)
    {
        var catalog = new DatabaseCatalog();
        catalog.AddOrReplace(Table("L"));
        catalog.AddOrReplace(Table("R"));
        catalog.AddOrReplace(Table("M"));
        var parsed = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(parsed.HasErrors);
        var bound = SqlAlgebrizer.Bind(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0], catalog);
        return (QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog, hints: derive ? bound.QueryHints : [.. StatementHints.ParseHintText("OPTION (QUERYTRACEON 2324)")!]), bound.ColRefs);
    }

    private static CatalogTable Table(string name) => new(
        SchemaName: "dbo",
        Name: name,
        Kind: CatalogTableKind.Table,
        Columns:
        [
            new CatalogColumn("K", new SqlType(SqlTypeCategory.Int), false, false, false, false),
            new CatalogColumn("Big", new SqlType(SqlTypeCategory.BigInt), false, false, false, false),
            new CatalogColumn("S", new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS")), false, false, false, false),
            new CatalogColumn("T", new SqlType(SqlTypeCategory.DateTime), false, false, false, false),
        ],
        Indexes: [],
        SourcePath: $"dbo.{name}",
        SourceLine: 0,
        RowCount: 1000,
        DataPageCount: 3);
}
