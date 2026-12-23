using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class CountedGuessCardTests
{
    [Fact]
    public void LegacyCountedGuessUsesTheRowsEnteringTheCondition()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var table = new CatalogTable(
            "dbo", "Cg", CatalogTableKind.Table,
            [new CatalogColumn("k", intType, false, false, false, false), new CatalogColumn("v", intType, false, false, false, false)],
            [], "t.sql", 1);
        var colRefs = new ColRefTable();
        var k = colRefs.AllocateBaseColumn(table, table.Columns[0], "a");
        var v = colRefs.AllocateBaseColumn(table, table.Columns[1], "a");
        var stats = new EngineStatsState(
            10000.0,
            100.0,
            new Dictionary<ColRefId, ColRefStatInfo>
            {
                [k] = new(k, null, "k", null, 10.0, 0.0, 4.0, false, false),
                [v] = new(v, null, "v", null, 10.0, 0.0, 4.0, false, false),
            },
            [],
            [],
            ConstraintProperty.Empty);
        var predicate = new ScaLogical(
            LogicalBoolOp.And,
            EquatableList.Of<ScalarOp>(
                new ScaComp(ComparisonOperator.NotEqual, new ScaColRef(k), new ScaParam("@p", intType), false),
                new ScaComp(ComparisonOperator.NotEqual, new ScaColRef(v), new ScaParam("@q", intType), false)));

        var selectivity = SingleTableCeCalculator.EstimateSelectivity(stats, predicate, colRefs, CardinalityModelOptions.Legacy(170));

        Assert.Equal(0.0562341325, selectivity, 8);
    }

    [Theory]
    [InlineData(true, 0.09)]
    [InlineData(false, 0.0562341325)]
    public void LegacyNullSafeComparisonIsCountedOnlyWhenItAsksForEquality(bool isDistinctFrom, double expected)
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var table = new CatalogTable(
            "dbo", "Cg", CatalogTableKind.Table,
            [new CatalogColumn("k", intType, false, false, false, false), new CatalogColumn("v", intType, false, false, false, false)],
            [], "t.sql", 1);
        var colRefs = new ColRefTable();
        var k = colRefs.AllocateBaseColumn(table, table.Columns[0], "a");
        var v = colRefs.AllocateBaseColumn(table, table.Columns[1], "a");
        var columnStats = new Dictionary<ColRefId, ColRefStatInfo> { [v] = new(v, null, "v", null, 10.0, 0.0, 4.0, false, false) };
        if (isDistinctFrom)
        {
            columnStats[k] = new(k, null, "k", null, 10.0, 0.0, 4.0, false, false);
        }

        var stats = new EngineStatsState(10000.0, 10000.0, columnStats, [], [], ConstraintProperty.Empty);
        ScalarOp nullSafe = new ScaComp(ComparisonOperator.Equal, new ScaColRef(k), new ScaParam("@p", intType), true);
        if (isDistinctFrom)
        {
            nullSafe = new ScaLogical(LogicalBoolOp.Not, EquatableList.Of<ScalarOp>(nullSafe));
        }

        var predicate = new ScaLogical(
            LogicalBoolOp.And,
            EquatableList.Of<ScalarOp>(
                nullSafe,
                new ScaComp(ComparisonOperator.NotEqual, new ScaColRef(v), new ScaParam("@q", intType), false)));

        var selectivity = SingleTableCeCalculator.EstimateSelectivity(stats, predicate, colRefs, CardinalityModelOptions.Legacy(170));

        Assert.Equal(expected, selectivity, 8);
    }

    [Theory]
    [InlineData(JoinKind.LeftSemi, 115.4781985)]
    [InlineData(JoinKind.RightSemi, 23.71373706)]
    public void LegacyCountedGuessOfASemiJoinUsesTheRowsOfTheKeptSide(JoinKind kind, double expected)
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        static CatalogTable Table(string name, SqlType type) => new(
            "dbo", name, CatalogTableKind.Table,
            [new CatalogColumn("n", type, false, false, false, false), new CatalogColumn("z", type, false, false, false, false)],
            [], "t.sql", 1);
        var tableA = Table("SemiA", intType);
        var tableB = Table("SemiB", intType);
        var colRefs = new ColRefTable();
        var an = colRefs.AllocateBaseColumn(tableA, tableA.Columns[0], "a");
        var az = colRefs.AllocateBaseColumn(tableA, tableA.Columns[1], "a");
        var bn = colRefs.AllocateBaseColumn(tableB, tableB.Columns[0], "b");
        var bz = colRefs.AllocateBaseColumn(tableB, tableB.Columns[1], "b");
        static EngineStatsState Side(double rows, ColRefId first, ColRefId second) => new(
            rows,
            rows,
            new Dictionary<ColRefId, ColRefStatInfo>
            {
                [first] = new(first, null, "n", null, 5.0, 0.0, 4.0, false, false),
                [second] = new(second, null, "z", null, 4.0, 0.0, 4.0, false, false),
            },
            [],
            [],
            ConstraintProperty.Empty);
        ScaComp Condition(ColRefId left, ColRefId right, string variable) => new(
            ComparisonOperator.Equal,
            new ScaIntrinsic("CHECKSUM", EquatableList.Of<ScalarOp>(new ScaColRef(left), new ScaColRef(right))),
            new ScaParam(variable, intType),
            false);
        var join = new RelJoin(
            new RelGet(tableA, "a", EquatableList.Of(an, az), EquatableList.Of(new ColumnBinding("n", an), new ColumnBinding("z", az))),
            new RelGet(tableB, "b", EquatableList.Of(bn, bz), EquatableList.Of(new ColumnBinding("n", bn), new ColumnBinding("z", bz))),
            kind,
            EquatableList<JoinColPredicate>.Empty)
        {
            ResidualPredicate = new ScaLogical(
                LogicalBoolOp.And,
                EquatableList.Of<ScalarOp>(Condition(an, bz, "@v"), Condition(az, bn, "@w"))),
        };

        var (rows, _) = JoinCeCalculator.EstimateJoin(
            Side(1000.0, an, az), Side(100.0, bn, bz), join, colRefs, CardinalityModelOptions.Legacy(170));

        Assert.Equal(expected, rows, 5);
    }

    [Fact]
    public void LegacyCountedGuessOfAnInnerJoinUsesTheProductOfBothSides()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        static CatalogTable Table(string name, SqlType type) => new(
            "dbo", name, CatalogTableKind.Table,
            [new CatalogColumn("n", type, false, false, false, false), new CatalogColumn("z", type, false, false, false, false)],
            [], "t.sql", 1);
        var tableA = Table("InnerA", intType);
        var tableB = Table("InnerB", intType);
        var colRefs = new ColRefTable();
        var an = colRefs.AllocateBaseColumn(tableA, tableA.Columns[0], "a");
        var az = colRefs.AllocateBaseColumn(tableA, tableA.Columns[1], "a");
        var bn = colRefs.AllocateBaseColumn(tableB, tableB.Columns[0], "b");
        var bz = colRefs.AllocateBaseColumn(tableB, tableB.Columns[1], "b");
        static EngineStatsState Side(double rows, ColRefId first, ColRefId second) => new(
            rows,
            rows,
            new Dictionary<ColRefId, ColRefStatInfo>
            {
                [first] = new(first, null, "n", null, 5.0, 0.0, 4.0, false, false),
                [second] = new(second, null, "z", null, 4.0, 0.0, 4.0, false, false),
            },
            [],
            [],
            ConstraintProperty.Empty);
        ScaComp Condition(ColRefId left, ColRefId right, string variable) => new(
            ComparisonOperator.Equal,
            new ScaIntrinsic("CHECKSUM", EquatableList.Of<ScalarOp>(new ScaColRef(left), new ScaColRef(right))),
            new ScaParam(variable, intType),
            false);
        var join = new RelJoin(
            new RelGet(tableA, "a", EquatableList.Of(an, az), EquatableList.Of(new ColumnBinding("n", an), new ColumnBinding("z", az))),
            new RelGet(tableB, "b", EquatableList.Of(bn, bz), EquatableList.Of(new ColumnBinding("n", bn), new ColumnBinding("z", bz))),
            JoinKind.Inner,
            EquatableList<JoinColPredicate>.Empty)
        {
            ResidualPredicate = new ScaLogical(
                LogicalBoolOp.And,
                EquatableList.Of<ScalarOp>(Condition(an, bz, "@v"), Condition(az, bn, "@w"))),
        };

        var (rows, _) = JoinCeCalculator.EstimateJoin(
            Side(1000.0, an, az), Side(100.0, bn, bz), join, colRefs, CardinalityModelOptions.Legacy(170));

        Assert.Equal(2738.419634, rows, 4);
    }
}
