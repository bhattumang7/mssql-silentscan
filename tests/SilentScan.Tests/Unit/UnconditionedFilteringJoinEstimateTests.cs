using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class UnconditionedFilteringJoinEstimateTests
{
    [Theory]
    [InlineData(JoinKind.LeftAntiSemi, 40.0)]
    [InlineData(JoinKind.RightAntiSemi, 10.0)]
    [InlineData(JoinKind.LeftSemi, 40.0)]
    [InlineData(JoinKind.RightSemi, 10.0)]
    public void AFilteringJoinWithoutAConditionKeepsTheExposedRows(JoinKind kind, double expected) =>
        Assert.Equal(expected, Estimate(kind, CardinalityModelOptions.New(170)), 6);

    [Theory]
    [InlineData(JoinKind.LeftAntiSemi, 1.0)]
    [InlineData(JoinKind.RightAntiSemi, 1.0)]
    [InlineData(JoinKind.LeftSemi, 40.0)]
    [InlineData(JoinKind.RightSemi, 10.0)]
    public void TheLegacyEstimatorLeavesNothingOfAnAntiJoinWithoutACondition(JoinKind kind, double expected) =>
        Assert.Equal(expected, Estimate(kind, CardinalityModelOptions.Legacy(170)), 6);

    private static double Estimate(JoinKind kind, CardinalityModelOptions options)
    {
        var tableA = Table("A", 40);
        var tableB = Table("B", 10);
        var colRefs = new ColRefTable();
        var a = colRefs.AllocateBaseColumn(tableA, tableA.Columns[0], "a");
        var b = colRefs.AllocateBaseColumn(tableB, tableB.Columns[0], "b");
        var bindingsA = EquatableList.Of(new ColumnBinding("K", a));
        var bindingsB = EquatableList.Of(new ColumnBinding("K", b));
        var join = new RelJoin(
            new RelGet(tableA, "a", EquatableList.Of(a), bindingsA),
            new RelGet(tableB, "b", EquatableList.Of(b), bindingsB),
            kind,
            EquatableList.From(Array.Empty<JoinColPredicate>()));

        var (rows, _) = JoinCeCalculator.EstimateJoin(
            EngineStatsState.FromTable(tableA, bindingsA, colRefs, null, options),
            EngineStatsState.FromTable(tableB, bindingsB, colRefs, null, options),
            join,
            colRefs,
            options);

        return rows;
    }

    private static CatalogTable Table(string name, long rows) => new(
        SchemaName: "dbo",
        Name: name,
        Kind: CatalogTableKind.Table,
        Columns: [new CatalogColumn("K", new SqlType(SqlTypeCategory.Int), false, false, false, false)],
        Indexes: [],
        SourcePath: $"dbo.{name}",
        SourceLine: 0,
        RowCount: rows);
}
