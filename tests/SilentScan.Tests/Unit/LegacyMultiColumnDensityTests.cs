using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class LegacyMultiColumnDensityTests
{
    private static (EngineStatsState State, ColRefId X, ColRefId Y) Load(
        ColRefTable colRefs,
        string name,
        long rows,
        double allDensityX,
        double? allDensityPair)
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var vector = new List<CatalogDensityVectorEntry> { new(["x"], allDensityX, 4.0) };
        if (allDensityPair is { } pair)
        {
            vector.Add(new CatalogDensityVectorEntry(["x", "y"], pair, 8.0));
        }

        var table = new CatalogTable(
            "dbo",
            name,
            CatalogTableKind.Table,
            [new CatalogColumn("x", intType, false, false, false, false), new CatalogColumn("y", intType, false, false, false, false)],
            [],
            "t.sql",
            1,
            Statistics: [new CatalogStatisticsInfo("S_" + name, false, false, ["x", "y"], DensityVectorRaw: vector)],
            RowCount: rows);
        var x = colRefs.AllocateBaseColumn(table, table.Columns[0], name);
        var y = colRefs.AllocateBaseColumn(table, table.Columns[1], name);
        var bindings = EquatableList.Of(new ColumnBinding("x", x), new ColumnBinding("y", y));
        return (EngineStatsState.FromTable(table, bindings, colRefs, null, CardinalityModelOptions.Legacy(170)), x, y);
    }

    [Theory]
    [InlineData(0.005, 0.01, 0.1, JoinKind.Inner, 0.001)]
    [InlineData(0.005, 0.01, 0.95, JoinKind.Inner, 0.0095)]
    [InlineData(null, 0.01, 0.1, JoinKind.Inner, 0.001)]
    [InlineData(0.005, 0.5, 0.5, JoinKind.LeftSemi, 0.2)]
    [InlineData(null, 0.5, 0.5, JoinKind.LeftSemi, 0.25)]
    public void JoinOnTwoColumnsUsesTheDensityOfThePair(double? rightPair, double first, double second, JoinKind kind, double expected)
    {
        var colRefs = new ColRefTable();
        var (left, lx, ly) = Load(colRefs, "A", 10_000, 0.01, 0.001);
        var (right, rx, ry) = Load(colRefs, "B", 2_000, 0.02, rightPair);

        var selectivity = LegacyMultiColumnDensity.JoinSelectivity(
            left,
            right,
            [new JoinColPredicate(lx, rx, ComparisonOperator.Equal), new JoinColPredicate(ly, ry, ComparisonOperator.Equal)],
            [first, second],
            kind);

        Assert.NotNull(selectivity);
        Assert.Equal(expected, selectivity.Value, 9);
    }

    [Theory]
    [InlineData(0.01, 0.1, 1.0, 0.001)]
    [InlineData(0.01, 0.1, 0.5, 0.0005)]
    [InlineData(0.01, 0.95, 1.0, 0.0095)]
    public void TwoEqualitiesUseTheDensityOfThePair(double first, double second, double third, double expected)
    {
        var colRefs = new ColRefTable();
        var (state, x, y) = Load(colRefs, "A", 10_000, 0.01, 0.001);
        var conjuncts = new List<ScalarOp>
        {
            new ScaComp(ComparisonOperator.Equal, new ScaColRef(x), new ScaConst(1L, null, false)),
            new ScaComp(ComparisonOperator.Equal, new ScaColRef(y), new ScaConst(2L, null, false)),
        };
        var selectivities = new List<double> { first, second };
        if (third < 1.0)
        {
            conjuncts.Add(new ScaComp(ComparisonOperator.GreaterThan, new ScaColRef(x), new ScaConst(0L, null, false)));
            selectivities.Add(third);
        }

        var selectivity = LegacyMultiColumnDensity.FilterSelectivity(state, conjuncts, selectivities);

        Assert.NotNull(selectivity);
        Assert.Equal(expected, selectivity.Value, 9);
    }

    [Fact]
    public void ParameterEqualityIsGroupedLikeAConstant()
    {
        var colRefs = new ColRefTable();
        var (state, x, y) = Load(colRefs, "A", 10_000, 0.01, 0.001);
        var conjuncts = new List<ScalarOp>
        {
            new ScaComp(ComparisonOperator.Equal, new ScaColRef(x), new ScaConst(1L, null, false)),
            new ScaComp(ComparisonOperator.Equal, new ScaColRef(y), new ScaParam("@p", null)),
        };

        var selectivity = LegacyMultiColumnDensity.FilterSelectivity(state, conjuncts, [0.01, 0.1]);

        Assert.NotNull(selectivity);
        Assert.Equal(0.001, selectivity.Value, 9);
    }

    [Theory]
    [InlineData(0.002, false, 500.0)]
    [InlineData(null, false, 1988.1589416)]
    [InlineData(0.002, true, 10000.0)]
    public void GroupingOnTwoColumnsUsesTheDensityGroup(double? pair, bool unique, double expected)
    {
        var colRefs = new ColRefTable();
        var intType = new SqlType(SqlTypeCategory.Int);
        var steps = new List<CatalogHistogramStep> { new(1L, "1", 0.0, 1.0, 0.0, 1.0), new(100L, "100", 9_998.0, 1.0, 98.0, 102.0) };
        var statistics = new List<CatalogStatisticsInfo>
        {
            new("S_x", false, false, ["x"], HistogramStepsRaw: steps, DensityVectorRaw: new List<CatalogDensityVectorEntry> { new(["x"], 0.01, 4.0) }),
            new("S_y", false, false, ["y"], HistogramStepsRaw: steps, DensityVectorRaw: new List<CatalogDensityVectorEntry> { new(["y"], 0.05, 4.0) }),
        };
        if (pair is { } density)
        {
            statistics.Add(new CatalogStatisticsInfo(
                "S_xy",
                false,
                false,
                ["x", "y"],
                HistogramStepsRaw: steps,
                DensityVectorRaw: new List<CatalogDensityVectorEntry> { new(["x"], 0.01, 4.0), new(["x", "y"], density, 8.0) }));
        }

        var table = new CatalogTable(
            "dbo",
            "G",
            CatalogTableKind.Table,
            [new CatalogColumn("x", intType, false, false, false, false), new CatalogColumn("y", intType, false, false, false, false)],
            unique ? [new CatalogIndex("U", CatalogIndexKind.Index, true, ["x", "y"], [])] : [],
            "t.sql",
            1,
            Statistics: statistics,
            RowCount: 10_000);
        var x = colRefs.AllocateBaseColumn(table, table.Columns[0], "G");
        var y = colRefs.AllocateBaseColumn(table, table.Columns[1], "G");
        var bindings = EquatableList.Of(new ColumnBinding("x", x), new ColumnBinding("y", y));
        var state = EngineStatsState.FromTable(table, bindings, colRefs, null, CardinalityModelOptions.Legacy(170));

        var groups = LegacyMultiColumnDensity.GroupDistinct(state, [y, x]);

        Assert.NotNull(groups);
        Assert.Equal(expected, groups.Value, 4);
    }

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x AND a.y = b.y AND a.z < b.z", 57142.857143)]
    [InlineData("SELECT x, z FROM dbo.DnC WHERE z = 3 GROUP BY x, z", 50.0)]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x AND a.y = b.y AND a.z <> b.z", 180000.0)]
    [InlineData("SELECT 1 AS c FROM (SELECT a.x, a.y FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x) j JOIN dbo.DnB c ON c.x = j.x AND c.y = j.y", 8000000.0)]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a WHERE EXISTS (SELECT 1 FROM dbo.DnB b WHERE a.x = b.x AND a.z = b.z)", 3571.428571)]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a WHERE NOT EXISTS (SELECT 1 FROM dbo.DnB b WHERE a.x = b.x AND a.z = b.z)", 6428.571429)]
    [InlineData("SELECT a.x, a.y FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x GROUP BY a.x, a.y", 50.0)]
    [InlineData("SELECT a.x, b.x AS w FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x GROUP BY a.x, b.x", 50.0)]
    [InlineData("SELECT x, y FROM dbo.DnA UNION SELECT x, y FROM dbo.DnB", 1872.508066)]
    [InlineData("SELECT a.y, a.z FROM dbo.DnA a JOIN dbo.DnD b ON a.x = b.x AND a.y = b.y GROUP BY a.y, a.z", 35.0)]
    [InlineData("SELECT a.x, a.y FROM dbo.DnA a WHERE EXISTS (SELECT 1 FROM dbo.DnB b WHERE a.x = b.x) GROUP BY a.x, a.y", 50.0)]
    [InlineData("SELECT b.x, b.y FROM dbo.DnA a LEFT JOIN dbo.DnB b ON a.x = b.x GROUP BY b.x, b.y", 51.0)]
    [InlineData("SELECT b.x, b.y FROM dbo.DnA a LEFT JOIN dbo.DnD b ON a.x = b.x GROUP BY b.x, b.y", 561.0)]
    [InlineData("SELECT b.x, b.y FROM dbo.DnA a LEFT JOIN dbo.DnB b ON a.x = b.x WHERE b.x IS NULL GROUP BY b.x, b.y", 1.0)]
    [InlineData("SELECT a.y FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x GROUP BY a.y", 10.0)]
    public void PairDensityCombinesWithOtherPredicatesAndDroppedConstants(string sql, double expected)
    {
        var catalog = new DatabaseCatalog { CompatibilityLevel = 170 };
        catalog.AddOrReplace(PairTable("DnA", 10_000, 100, 7));
        catalog.AddOrReplace(PairTable("DnB", 2_000, 50, 5, leadingY: true));
        catalog.AddOrReplace(PairTable("DnC", 2_000, 50, 5));
        catalog.AddOrReplace(PairTable("DnD", 2_000, 50, 5) with
        {
            Statistics = [Single("x", 2_000, 50), Single("y", 2_000, 10), Single("z", 2_000, 5)],
        });

        var rows = Integration.JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.Legacy(170));

        Assert.True(Math.Abs(rows - expected) <= expected * 2e-5, $"{sql} expected={expected} ours={rows}");
    }

    [Fact]
    public void APartialMatchWithoutColumnSelectivitiesSharesTheSelectivityBetweenTheColumns()
    {
        string[] set = ["w", "x"];
        List<string> filtered = ["x", "z"];
        double[] frequencies = [100.0, 10.0];

        LegacyMultiColumnDensity.Rescale(set, frequencies, filtered, [], [], 0.04, 10_000.0);

        Assert.Equal(LegacyHistogramWalk.UpdatedAverage(10_000.0, 20.0, 0.2), frequencies[0], 9);
        Assert.Equal(LegacyHistogramWalk.UpdatedAverage(10_000.0, 10.0, 0.2), frequencies[1], 9);
    }

    [Fact]
    public void InnerJoinReducesTheContainingSideAndMultipliesItsFrequencies()
    {
        var colRefs = new ColRefTable();
        var (left, lx, ly) = Load(colRefs, "A", 10_000, 0.01, 0.001);
        var (right, rx, _) = Load(colRefs, "B", 2_000, 0.02, null);
        var join = new RelJoin(
            new RelConstTableGet(1L, EquatableList<ColRefId>.Empty),
            new RelConstTableGet(1L, EquatableList<ColRefId>.Empty),
            JoinKind.Inner,
            EquatableList.Of(new JoinColPredicate(lx, rx, ComparisonOperator.Equal)),
            null);

        var group = LegacyJoinDensity.Output(left, right, join, [0.01], (false, false), 200_000.0, (0.0, 0.0));

        Assert.NotNull(group);
        Assert.Equal(2, group.Count);
        Assert.Equal(new[] { LegacyJoinDensity.Key(lx), LegacyJoinDensity.Key(ly) }, group.ColumnsOf(0));
        Assert.Equal(4000.0, group.ValuesOf(0)[0], 6);
        Assert.Equal(400.0, group.ValuesOf(0)[1], 6);
        Assert.Equal(4000.0, group.ValuesOf(1)[0], 6);
    }

    [Theory]
    [InlineData("SELECT b.z FROM dbo.DnA a LEFT JOIN dbo.DnD b ON a.x = b.x GROUP BY b.z", 6.0)]
    [InlineData("SELECT b.x, b.y FROM dbo.DnA a LEFT JOIN dbo.DnD b ON a.x = b.x WHERE b.x IS NULL GROUP BY b.x, b.y", 11.0)]
    [InlineData("SELECT b.z FROM dbo.DnA a FULL JOIN dbo.DnD b ON a.x = b.x GROUP BY b.z", 6.0)]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a LEFT JOIN dbo.DnD b ON a.x = b.x WHERE b.y IS NULL", 5000.0)]
    [InlineData("SELECT 1 AS c FROM dbo.DnD b RIGHT JOIN dbo.DnA a ON a.x = b.x WHERE b.y IS NULL", 5000.0)]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a FULL JOIN dbo.DnD b ON a.x = b.x WHERE b.y IS NULL", 5000.0)]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a LEFT JOIN dbo.DnD b ON a.x = b.x WHERE b.y IS NULL OR a.z = 3", 33571.428571)]
    public void OuterJoinNullRowsReachNullTestsAndColumnsOutsideTheJoin(string sql, double expected)
    {
        var catalog = new DatabaseCatalog { CompatibilityLevel = 160 };
        catalog.AddOrReplace(PairTable("DnA", 10_000, 100, 7));
        catalog.AddOrReplace(PairTable("DnD", 2_000, 50, 5) with
        {
            Statistics = [Single("x", 2_000, 50), Single("y", 2_000, 10), Single("z", 2_000, 5)],
        });

        var rows = Integration.JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.Legacy(170));

        Assert.True(Math.Abs(rows - expected) <= expected * 2e-5, $"{sql} expected={expected} ours={rows}");
    }

    [Fact]
    public void BelowLevel170TheGroupingAfterANullTestReadsTheFilteredOuterJoin()
    {
        var catalog = new DatabaseCatalog { CompatibilityLevel = 160 };
        catalog.AddOrReplace(PairTable("DnA", 10_000, 100, 7));
        catalog.AddOrReplace(PairTable("DnD", 2_000, 50, 5) with
        {
            Statistics = [Single("x", 2_000, 50), Single("y", 2_000, 10), Single("z", 2_000, 5)],
        });

        var rows = Integration.JoinEstimateParityOracleTests.OurJoinRows(
            "SELECT b.x, b.y FROM dbo.DnA a LEFT JOIN dbo.DnD b ON a.x = b.x WHERE b.x IS NULL GROUP BY b.x, b.y",
            catalog,
            CardinalityModelOptions.New(160));

        Assert.InRange(rows, 9.0, 11.000001);
    }

    [Fact]
    public void FullJoinOfTwoSteppedHistogramsAddsTheUnmatchedRowsOfBothSides()
    {
        var catalog = new DatabaseCatalog { CompatibilityLevel = 160 };
        catalog.AddOrReplace(SteppedTable(
            "OhA",
            10_000,
            100,
            [new(0L, "0", 0.0, 100.0, 0.0, 1.0), .. Enumerable.Range(1, 49).Select(i => Step(2 * i, 100.0)), new(99L, "99", 0.0, 100.0, 0.0, 1.0)]));
        catalog.AddOrReplace(SteppedTable(
            "OhE",
            2_000,
            50,
            [new(75L, "75", 0.0, 40.0, 0.0, 1.0), .. Enumerable.Range(0, 24).Select(i => Step(77 + (2 * i), 40.0)), new(124L, "124", 0.0, 40.0, 0.0, 1.0)]));

        var rows = Integration.JoinEstimateParityOracleTests.OurJoinRows(
            "SELECT a.x, b.x FROM dbo.OhA a FULL JOIN dbo.OhE b ON a.x = b.x",
            catalog,
            CardinalityModelOptions.Legacy(160));

        Assert.True(Math.Abs(rows - 53400.0) <= 53400.0 * 2e-5, $"ours={rows}");
    }

    private static CatalogHistogramStep Step(int key, double rows) =>
        new((long)key, key.ToString(System.Globalization.CultureInfo.InvariantCulture), rows, rows, 1.0, rows);

    private static CatalogTable SteppedTable(string name, int rows, int values, List<CatalogHistogramStep> steps) =>
        new(
            "dbo",
            name,
            CatalogTableKind.Table,
            [new CatalogColumn("x", new SqlType(SqlTypeCategory.Int), false, false, false, false)],
            [],
            "t.sql",
            1,
            RowCount: rows,
            Statistics:
            [
                new CatalogStatisticsInfo(
                    "S_" + name,
                    false,
                    false,
                    ["x"],
                    HistogramStepsRaw: steps,
                    DensityVectorRaw: new List<CatalogDensityVectorEntry> { new(["x"], 1.0 / values, 4.0) }),
            ]);

    private static CatalogTable PairTable(string name, int rows, int values, int zValues, bool leadingY = false)
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        return new CatalogTable(
            "dbo",
            name,
            CatalogTableKind.Table,
            [
                new CatalogColumn("x", intType, false, false, false, false),
                new CatalogColumn("y", intType, false, false, false, false),
                new CatalogColumn("z", intType, false, false, false, false),
            ],
            [],
            "t.sql",
            1,
            RowCount: rows,
            Statistics:
            [
                Single("x", rows, values),
                Single("y", rows, 10),
                Single("z", rows, zValues),
                new CatalogStatisticsInfo(
                    "S_xy",
                    false,
                    false,
                    leadingY ? ["y", "x"] : ["x", "y"],
                    Properties: new CatalogStatisticsProperties(rows, rows, leadingY ? 10 : values, rows, 0),
                    HistogramStepsRaw: Steps(rows, leadingY ? 10 : values),
                    DensityVectorRaw: leadingY
                        ? new List<CatalogDensityVectorEntry> { new(["y"], 0.1, 4.0), new(["y", "x"], 1.0 / values, 8.0) }
                        : new List<CatalogDensityVectorEntry> { new(["x"], 1.0 / values, 4.0), new(["x", "y"], 1.0 / values, 8.0) }),
            ]);
    }

    private static CatalogStatisticsInfo Single(string column, int rows, int values) => new(
        "S_" + column,
        false,
        false,
        [column],
        Properties: new CatalogStatisticsProperties(rows, rows, values, rows, 0),
        HistogramStepsRaw: Steps(rows, values),
        DensityVectorRaw: new List<CatalogDensityVectorEntry> { new([column], 1.0 / values, 4.0) });

    private static List<CatalogHistogramStep> Steps(int rows, int values) =>
        Enumerable.Range(0, values)
            .Select(value => new CatalogHistogramStep(value, value.ToString(System.Globalization.CultureInfo.InvariantCulture), 0.0, (double)rows / values, 0.0, 1.0))
            .ToList();
}
