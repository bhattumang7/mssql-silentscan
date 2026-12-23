using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class ConstraintPropertyIntervalBuildTests
{
    private static readonly ColRefId A = new(0);

    private static ScaComp Equal(int value) =>
        new(ComparisonOperator.Equal, new ScaColRef(A), new ScaConst(value, new SqlType(SqlTypeCategory.Int), false), false);

    private static ScaLogical Or(params ScalarOp[] children) => new(LogicalBoolOp.Or, EquatableList.Of(children));

    private static ScaLogical And(params ScalarOp[] children) => new(LogicalBoolOp.And, EquatableList.Of(children));

    private static ScaComp Unbuildable() => new(ComparisonOperator.Equal, new ScaColRef(A), new ScaColRef(A), false);

    [Fact]
    public void A_disjunct_holding_a_conjunct_without_an_interval_gives_no_interval()
    {
        var property = ConstraintProperty.ExtractFromScalar(Or(And(Equal(1), Unbuildable()), Equal(3)), (Or(And(Equal(1), Unbuildable()), Equal(3))).UsedColRefs());

        Assert.True(property.GetDomain(A).Intervals is [{ Low.IsNegativeInfinity: true, High.IsPositiveInfinity: true }]);
    }

    [Fact]
    public void A_contradiction_before_the_unbuildable_conjunct_keeps_the_disjunction()
    {
        var property = ConstraintProperty.ExtractFromScalar(Or(And(Equal(1), Equal(2), Unbuildable()), Equal(3)), (Or(And(Equal(1), Equal(2), Unbuildable()), Equal(3))).UsedColRefs());

        Assert.Equal(ConstraintDomain.FromEquals(3).Intervals, property.GetDomain(A).Intervals);
    }

    [Fact]
    public void Null_safe_not_equal_to_null_has_no_interval_object()
    {
        var domain = ConstraintDomain.FromComparison(ComparisonOperator.NotEqual, null, isNullSafe: true);

        Assert.False(domain.AllowsNull);
        Assert.False(domain.HasIntervalObject);
    }

    [Theory]
    [InlineData(true, 2.0 / 3.0)]
    [InlineData(false, 1.0 / 3.0)]
    public void Partition_fraction_follows_the_range_side_beside_a_null_boundary(bool isRangeRight, double expected)
    {
        var function = new PartitionFunctionSignature("pf", isRangeRight, "int", ["NULL", "10"]);
        var table = new CatalogTable(
            "dbo",
            "PartT",
            CatalogTableKind.Table,
            [new CatalogColumn("Id", new SqlType(SqlTypeCategory.Int), true, false, false, false)],
            [],
            "part.sql",
            1,
            PartitioningColumnName: "Id");
        var columns = new ColRefTable();
        var id = columns.AllocateBaseColumn(table, table.Columns[0], "t");
        var bindings = EquatableList.Of(new ColumnBinding("Id", id));

        var ranged = PartitionEliminationPass.ComputeActivePartitionFraction(
            table, function, bindings, ConstraintProperty.Empty.Constrain(id, ConstraintDomain.FromBetween(5m, 10m, isNot: false)));
        var nulls = PartitionEliminationPass.ComputeActivePartitionFraction(
            table, function, bindings, ConstraintProperty.Empty.Constrain(id, ConstraintDomain.NullOnly));

        Assert.Equal(expected, ranged, 6);
        Assert.Equal(1.0 / 3.0, nulls, 6);
    }

    private static (ColRefTable Columns, ColRefId Id) MaxColumn()
    {
        var type = new SqlType(SqlTypeCategory.VarChar, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS", CollationSource.ColumnExplicit), IsMax: true);
        var table = new CatalogTable(
            "dbo",
            "MaxT",
            CatalogTableKind.Table,
            [new CatalogColumn("M", type, true, false, false, false)],
            [],
            "max.sql",
            1);
        var columns = new ColRefTable();
        return (columns, columns.AllocateBaseColumn(table, table.Columns[0], "t"));
    }

    private static ScaComp EqualText(ColRefId column, string value, SqlType type) =>
        new(ComparisonOperator.Equal, new ScaColRef(column), new ScaConst(value, type, false), false);

    [Fact]
    public void A_short_constant_against_a_max_column_builds_an_interval()
    {
        var (columns, id) = MaxColumn();
        var type = new SqlType(SqlTypeCategory.VarChar, Length: 1);
        var predicate = And(EqualText(id, "a", type), EqualText(id, "b", type));

        var property = ConstraintProperty.ExtractFromScalar(predicate, predicate.UsedColRefs(), null, columns);

        Assert.True(property.GetDomain(id).IsContradiction);
    }

    [Theory]
    [InlineData(SqlTypeCategory.VarChar, true)]
    [InlineData(SqlTypeCategory.Text, false)]
    [InlineData(SqlTypeCategory.NText, false)]
    [InlineData(SqlTypeCategory.Image, false)]
    [InlineData(SqlTypeCategory.Xml, false)]
    public void A_large_object_constant_builds_no_interval(SqlTypeCategory category, bool isMax)
    {
        var (columns, id) = MaxColumn();
        var type = new SqlType(category, IsMax: isMax);
        var predicate = And(EqualText(id, "a", type), EqualText(id, "b", type));

        var property = ConstraintProperty.ExtractFromScalar(predicate, predicate.UsedColRefs(), null, columns);

        Assert.False(property.GetDomain(id).IsContradiction);
    }

    [Theory]
    [InlineData(JoinKind.Inner, 2, true)]
    [InlineData(JoinKind.LeftSemi, 2, true)]
    [InlineData(JoinKind.LeftOuter, 2, false)]
    [InlineData(JoinKind.LeftAntiSemi, 2, false)]
    [InlineData(JoinKind.Inner, 1, false)]
    public void An_apply_adds_the_correlated_comparison_to_the_outer_side(JoinKind kind, int outerValue, bool contradiction)
    {
        var type = new SqlType(SqlTypeCategory.Int);
        var table = new CatalogTable(
            "dbo",
            "ApplyT",
            CatalogTableKind.Table,
            [new CatalogColumn("Inner", type, true, false, false, false), new CatalogColumn("Outer", type, true, false, false, false)],
            [],
            "apply.sql",
            1);
        var columns = new ColRefTable();
        var innerColumn = columns.AllocateBaseColumn(table, table.Columns[0], "i");
        var outerColumn = columns.AllocateBaseColumn(table, table.Columns[1], "o");
        var outer = ConstraintProperty.Empty.Constrain(outerColumn, ConstraintDomain.FromEquals(outerValue));
        var innerPredicate = And(
            new ScaComp(ComparisonOperator.Equal, new ScaColRef(innerColumn), new ScaColRef(outerColumn), false),
            new ScaComp(ComparisonOperator.Equal, new ScaColRef(innerColumn), new ScaConst(1, type, false), false));
        var inner = ConstraintProperty.ExtractFromScalar(innerPredicate, ColRefSet.Singleton(innerColumn), null, columns);

        var property = ConstraintProperty.DeriveApply(outer, inner, kind, ColRefSet.Singleton(outerColumn), ColRefSet.Singleton(innerColumn));

        Assert.Equal(contradiction, property.IsContradiction);
    }
}
