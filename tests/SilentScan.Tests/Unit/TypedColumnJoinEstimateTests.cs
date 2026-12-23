using System.Globalization;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class TypedColumnJoinEstimateTests
{
    [Theory]
    [InlineData(SqlTypeCategory.VarChar, SqlTypeCategory.Int, false, JoinKind.Inner, 100_000.0)]
    [InlineData(SqlTypeCategory.Int, SqlTypeCategory.NVarChar, false, JoinKind.Inner, 100_000.0)]
    [InlineData(SqlTypeCategory.VarChar, SqlTypeCategory.Int, true, JoinKind.Inner, 100_000.0)]
    [InlineData(SqlTypeCategory.VarChar, SqlTypeCategory.Int, false, JoinKind.LeftSemi, 5_000.0)]
    [InlineData(SqlTypeCategory.VarChar, SqlTypeCategory.Int, true, JoinKind.LeftSemi, 5_000.0)]
    [InlineData(SqlTypeCategory.VarChar, SqlTypeCategory.NVarChar, true, JoinKind.Inner, 100_000.0)]
    [InlineData(SqlTypeCategory.NVarChar, SqlTypeCategory.VarChar, true, JoinKind.LeftSemi, 5_000.0)]
    [InlineData(SqlTypeCategory.Int, SqlTypeCategory.BigInt, false, JoinKind.Inner, 100_000.0)]
    [InlineData(SqlTypeCategory.Int, SqlTypeCategory.Decimal, false, JoinKind.Inner, 100_000.0)]
    [InlineData(SqlTypeCategory.Decimal, SqlTypeCategory.Int, false, JoinKind.Inner, 100_000.0)]
    [InlineData(SqlTypeCategory.Int, SqlTypeCategory.Float, false, JoinKind.LeftSemi, 5_000.0)]
    public void JoinBetweenColumnsOfDifferentTypesMatchesTheServer(
        SqlTypeCategory leftCategory,
        SqlTypeCategory rightCategory,
        bool legacy,
        JoinKind kind,
        double expected)
    {
        var left = Table("TypedA", leftCategory, 10_000, 100);
        var right = Table("TypedB", rightCategory, 1_000, 50);
        var colRefs = new ColRefTable();
        var leftColumn = colRefs.AllocateBaseColumn(left, left.Columns[0], "a");
        var rightColumn = colRefs.AllocateBaseColumn(right, right.Columns[0], "b");
        var leftBindings = EquatableList.Of(new ColumnBinding("k", leftColumn));
        var rightBindings = EquatableList.Of(new ColumnBinding("k", rightColumn));
        var join = new RelJoin(
            new RelGet(left, "a", EquatableList.Of(leftColumn), leftBindings),
            new RelGet(right, "b", EquatableList.Of(rightColumn), rightBindings),
            kind,
            EquatableList.Of(new JoinColPredicate(leftColumn, rightColumn, ComparisonOperator.Equal)));
        var options = legacy ? CardinalityModelOptions.Legacy(170) : CardinalityModelOptions.New();

        var (rows, _) = JoinCeCalculator.EstimateJoin(
            EngineStatsState.FromTable(left, leftBindings, colRefs, null, options),
            EngineStatsState.FromTable(right, rightBindings, colRefs, null, options),
            join,
            colRefs,
            options);

        Assert.InRange(rows, expected * 0.99999, expected * 1.00001);
    }

    private static CatalogTable Table(string name, SqlTypeCategory category, long rows, int values)
    {
        var type = category == SqlTypeCategory.Decimal
            ? new SqlType(category, Precision: 10, Scale: 2)
            : new SqlType(category);
        var frequency = (double)rows / values;
        var keys = Enumerable.Range(0, values).Select(v => Key(category, v)).OrderBy(k => k, Comparer<object>.Create(Order));
        var statistics = new CatalogStatisticsInfo(
            "ST_k",
            false,
            false,
            ["k"],
            HistogramStepsRaw: [.. keys.Select(k => new CatalogHistogramStep(k, null, 0.0, frequency, 0.0, 1.0))]);
        return new CatalogTable(
            "dbo", name, CatalogTableKind.Table,
            [new CatalogColumn("k", type, false, false, false, false)],
            [], "t.sql", 1, Statistics: [statistics], RowCount: rows);
    }

    private static object Key(SqlTypeCategory category, int value) => category switch
    {
        SqlTypeCategory.VarChar or SqlTypeCategory.NVarChar => value.ToString(CultureInfo.InvariantCulture),
        SqlTypeCategory.BigInt => (long)value,
        SqlTypeCategory.Decimal => (decimal)value,
        SqlTypeCategory.Float => (double)value,
        _ => value,
    };

    private static int Order(object left, object right) =>
        left is string text
            ? string.CompareOrdinal(text, (string)right)
            : Comparer<object>.Default.Compare(left, right);
}
