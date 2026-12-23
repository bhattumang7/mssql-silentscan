using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;
using EngineCe = SilentScan.Core.Optimizer.Engine.Cardinality;

namespace SilentScan.Tests.Unit;

public sealed class FunctionComparisonEstimateUnitTests
{
    private const double TotalRows = 50500;
    private const double SkewedRows = 1000;

    private static readonly SqlType IntType = new(SqlTypeCategory.Int);
    private static readonly SqlType DecimalType = new(SqlTypeCategory.Decimal, Precision: 10, Scale: 0);
    private static readonly SqlType FloatType = new(SqlTypeCategory.Float);

    [Theory]
    [InlineData("n", "ROUND", ComparisonOperator.Equal, 30, 3410)]
    [InlineData("n", "ROUND", ComparisonOperator.LessThanOrEqual, 30, 6660)]
    [InlineData("n", "ROUND", ComparisonOperator.LessThan, 30, 3250)]
    [InlineData("n", "ROUND", ComparisonOperator.GreaterThanOrEqual, 30, 47250)]
    [InlineData("n", "ROUND", ComparisonOperator.GreaterThan, 30, 43840)]
    [InlineData("n", "ROUND", ComparisonOperator.Equal, 0, 210)]
    [InlineData("n", "ROUND", ComparisonOperator.Equal, 100, 4900)]
    [InlineData("n", "POWER", ComparisonOperator.Equal, 81, 210)]
    [InlineData("n", "POWER", ComparisonOperator.Equal, 100, 230)]
    [InlineData("n", "POWER", ComparisonOperator.GreaterThan, 100, 49720)]
    [InlineData("n", "FLOORSQRT", ComparisonOperator.Equal, 0, 30)]
    [InlineData("n", "FLOORSQRT", ComparisonOperator.Equal, 3, 1080)]
    [InlineData("n", "SIGN", ComparisonOperator.Equal, 0, 30)]
    [InlineData("n", "SIGN", ComparisonOperator.Equal, 1, 50490)]
    [InlineData("n", "LOG", ComparisonOperator.GreaterThan, 3, 48190)]
    [InlineData("n", "SQRT", ComparisonOperator.Equal, 5, 260)]
    [InlineData("n", "SQRT", ComparisonOperator.LessThanOrEqual, 5, 3510)]
    [InlineData("n", "LOG10", ComparisonOperator.GreaterThan, 1, 49950)]
    [InlineData("n", "ADD", ComparisonOperator.Equal, 31, 310)]
    [InlineData("n", "MULTIPLY", ComparisonOperator.Equal, 62, 320)]
    [InlineData("f", "ROUND", ComparisonOperator.Equal, 30, 3050)]
    [InlineData("f", "POWER", ComparisonOperator.Equal, 81, 100)]
    [InlineData("f", "LOG", ComparisonOperator.GreaterThan, 3, 48400)]
    [InlineData("m", "ROUND", ComparisonOperator.Equal, 30, 3410)]
    [InlineData("m", "ROUND", ComparisonOperator.LessThan, 30, 3250)]
    [InlineData("m", "SIGN", ComparisonOperator.Equal, 0, 30)]
    public void AComparisonOnAFunctionOfAColumnFollowsTheServer(
        string column,
        string function,
        ComparisonOperator comparison,
        int constant,
        int expected) =>
        Assert.Equal(expected, Estimate(1, column, function, comparison, constant), 3);

    [Theory]
    [InlineData("ROUND", ComparisonOperator.Equal, 30, 800)]
    [InlineData("SIGN", ComparisonOperator.Equal, 0, 10)]
    [InlineData("ROUND", ComparisonOperator.GreaterThan, 30, 48790)]
    public void KeysWithGapsFollowTheServer(string function, ComparisonOperator comparison, int constant, int expected) =>
        Assert.Equal(expected, Estimate(2, "n", function, comparison, constant), 3);

    [Fact]
    public void ALogarithmComparedWithALogarithmFindsItsKey() =>
        Assert.Equal(310, Estimate(1, "n", "LOG", ComparisonOperator.Equal, Math.Log(31)), 3);

    [Theory]
    [InlineData("YEAR", ComparisonOperator.NotEqual, 300, 2020, 2021)]
    [InlineData("DIVIDE", ComparisonOperator.NotEqual, 0, 0, 2)]
    public void AnExclusionListOnAFunctionIntersectsItsMembers(
        string function,
        ComparisonOperator comparison,
        int expected,
        int first,
        int second)
    {
        var (stats, colRefs, options, reference) = Skewed(function == "YEAR" ? "d" : "n");
        var column = new ScaColRef(reference);
        var list = new ScaInList(
            SkewedExpression(function, column),
            new EquatableList<ScalarOp>([new ScaConst((long)first, IntType, false), new ScaConst((long)second, IntType, false)]),
            comparison == ComparisonOperator.NotEqual);

        Assert.True(EngineCe.EngineFunctionalHistogram.TryPredicateSelectivity(stats, list, colRefs, options, out var selectivity));
        Assert.Equal(expected, selectivity * SkewedRows, 3);
    }

    [Theory]
    [InlineData(ComparisonOperator.Equal, 900)]
    [InlineData(ComparisonOperator.NotEqual, 100)]
    public void AnIntegerDivisionComparisonFollowsTheServer(ComparisonOperator comparison, int expected)
    {
        var (stats, colRefs, options, reference) = Skewed("n");
        var expression = SkewedExpression("DIVIDE", new ScaColRef(reference));

        Assert.True(EngineCe.EngineFunctionalHistogram.TrySelectivity(stats, expression, [(comparison, (object)1L)], colRefs, options, out var selectivity));
        Assert.Equal(expected, selectivity * SkewedRows, 3);
    }

    [Fact]
    public void AFunctionComparisonBesideAnEqualityOnItsColumnIsDropped()
    {
        var (stats, colRefs, options, reference) = Skewed("n");
        var column = new ScaColRef(reference);
        List<ScalarOp> conjuncts =
        [
            new ScaComp(ComparisonOperator.Equal, column, new ScaConst(10L, IntType, false)),
            new ScaComp(ComparisonOperator.GreaterThan, SkewedExpression("DIVIDE", column), new ScaConst(5L, IntType, false)),
        ];

        var groups = EngineCe.EngineFunctionalHistogram.GroupComparisons(stats, conjuncts, colRefs, options);

        Assert.Equal((-1, 1.0), Assert.Single(groups).Value);
        Assert.True(groups.ContainsKey(1));
    }

    [Fact]
    public void FunctionComparisonsOfOneColumnAreUnitedBesideAnotherColumn()
    {
        var (stats, colRefs, options, reference) = Skewed("n");
        var doubled = new ScaArithmetic("Multiply", new ScaColRef(reference), new ScaConst(2L, IntType, false));
        List<ScalarOp> disjuncts =
        [
            new ScaComp(ComparisonOperator.Equal, doubled, new ScaConst(10L, IntType, false)),
            new ScaComp(ComparisonOperator.Equal, doubled, new ScaConst(40L, IntType, false)),
        ];

        var group = Assert.Single(EngineCe.EngineFunctionalHistogram.GroupDisjuncts(stats, disjuncts, colRefs, options));

        Assert.Equal(800, group.Selectivity * SkewedRows, 3);
        Assert.Equal(2, group.Arms.Count);
    }

    private static ScalarOp SkewedExpression(string function, ScalarOp column) =>
        function == "YEAR"
            ? Call("YEAR", column)
            : new ScaArithmetic("Divide", column, new ScaConst(10L, IntType, false));

    private static (EngineCe.EngineStatsState Stats, ColRefTable ColRefs, CardinalityModelOptions Options, ColRefId Reference) Skewed(string column)
    {
        var table = new CatalogTable(
            SchemaName: "dbo",
            Name: "S",
            Kind: CatalogTableKind.Table,
            Columns:
            [
                new CatalogColumn("n", IntType, false, false, false, false),
                new CatalogColumn("d", new SqlType(SqlTypeCategory.Date), false, false, false, false),
            ],
            Indexes: [],
            SourcePath: "dbo.S",
            SourceLine: 0,
            Statistics:
            [
                SkewedStatistic("n", 5, 10, 20),
                SkewedStatistic("d", new DateTime(2020, 1, 1), new DateTime(2020, 3, 1), new DateTime(2021, 1, 1)),
            ],
            RowCount: (long)SkewedRows,
            DataPageCount: 4);
        var catalog = new DatabaseCatalog { CompatibilityLevel = 170 };
        catalog.AddOrReplace(table);
        var options = CardinalityModelOptions.New(170);
        var colRefs = new ColRefTable();
        var reference = colRefs.AllocateBaseColumn(table, table.FindColumn(column)!, "s");
        var stats = EngineCe.EngineStatsState.FromTable(table, [new ColumnBinding(column, reference)], colRefs, catalog, options);
        return (stats, colRefs, options, reference);
    }

    private static CatalogStatisticsInfo SkewedStatistic(string column, object low, object middle, object high) =>
        new(
            "s_" + column,
            false,
            false,
            [column],
            Properties: new CatalogStatisticsProperties((long)SkewedRows, (long)SkewedRows, 3, (long)SkewedRows, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(low, null, 0.0, 100.0, 0.0, 0.0),
                new CatalogHistogramStep(middle, null, 0.0, 200.0, 0.0, 0.0),
                new CatalogHistogramStep(high, null, 0.0, 700.0, 0.0, 0.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry([column], 1.0 / 3.0, 4.0)]);

    private static double Estimate(int spacing, string column, string function, ComparisonOperator comparison, object constant)
    {
        var table = Table(spacing);
        var catalog = new DatabaseCatalog { CompatibilityLevel = 170 };
        catalog.AddOrReplace(table);
        var options = CardinalityModelOptions.New(170);
        var colRefs = new ColRefTable();
        var reference = colRefs.AllocateBaseColumn(table, table.FindColumn(column)!, "h");
        var stats = EngineCe.EngineStatsState.FromTable(table, [new ColumnBinding(column, reference)], colRefs, catalog, options);
        var expression = Expression(function, new ScaColRef(reference));
        var value = constant is int whole ? (object)(long)whole : constant;

        Assert.True(EngineCe.EngineFunctionalHistogram.TrySelectivity(stats, expression, [(comparison, value)], colRefs, options, out var selectivity));
        return selectivity * TotalRows;
    }

    private static ScalarOp Expression(string function, ScalarOp column)
    {
        var one = new ScaConst(1L, IntType, false);
        var two = new ScaConst(2L, IntType, false);
        return function switch
        {
            "ROUND" => Call("ROUND", column, new ScaConst(-1L, IntType, false)),
            "POWER" => Call("POWER", column, two),
            "FLOORSQRT" => Call("FLOOR", Call("SQRT", column)),
            "LOG" => Call("LOG", new ScaArithmetic("Add", column, one)),
            "LOG10" => Call("LOG10", new ScaArithmetic("Add", column, one)),
            "ADD" => new ScaArithmetic("Add", column, one),
            "MULTIPLY" => new ScaArithmetic("Multiply", column, two),
            _ => Call(function, column),
        };
    }

    private static ScaIntrinsic Call(string name, params ScalarOp[] arguments) => new(name, new EquatableList<ScalarOp>(arguments));

    private static CatalogTable Table(int spacing) =>
        new(
            SchemaName: "dbo",
            Name: "W",
            Kind: CatalogTableKind.Table,
            Columns:
            [
                new CatalogColumn("n", IntType, false, false, false, false),
                new CatalogColumn("m", DecimalType, false, false, false, false),
                new CatalogColumn("f", FloatType, false, false, false, false),
            ],
            Indexes: [],
            SourcePath: "dbo.W",
            SourceLine: 0,
            Statistics:
            [
                Statistic("n", key => key * spacing),
                Statistic("m", key => (decimal)(key * spacing)),
                Statistic("f", key => (double)(key * spacing)),
            ],
            RowCount: (long)TotalRows,
            DataPageCount: 200);

    private static CatalogStatisticsInfo Statistic(string column, Func<int, object> value) =>
        new(
            "s_" + column,
            false,
            false,
            [column],
            Properties: new CatalogStatisticsProperties((long)TotalRows, (long)TotalRows, 100, (long)TotalRows, 0),
            HistogramStepsRaw: [.. Enumerable.Range(0, 100).Select(key => new CatalogHistogramStep(value(key), null, 0.0, (key + 1) * 10.0, 0.0, 0.0))],
            DensityVectorRaw: [new CatalogDensityVectorEntry([column], 0.01, 4.0)]);
}
