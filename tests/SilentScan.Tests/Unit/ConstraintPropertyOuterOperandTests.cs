using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class ConstraintPropertyOuterOperandTests
{
    private static readonly SqlType IntType = new(SqlTypeCategory.Int);

    private static (ColRefTable Columns, ColRefId Input, ColRefId Outer) Columns(SqlType type)
    {
        var table = new CatalogTable(
            "dbo",
            "T",
            CatalogTableKind.Table,
            [
                new CatalogColumn("A", type, true, false, false, false),
                new CatalogColumn("B", type, true, false, false, false),
            ],
            [],
            "t.sql",
            1);
        var columns = new ColRefTable();
        return (columns, columns.AllocateBaseColumn(table, table.Columns[0], "t"), columns.AllocateBaseColumn(table, table.Columns[1], "t"));
    }

    private static ScaComp Compare(ComparisonOperator op, ScalarOp left, ScalarOp right) => new(op, left, right);

    private static ScaConst Text(string value) => new(value, new SqlType(SqlTypeCategory.VarChar), false);

    [Fact]
    public void A_comparison_against_an_outer_column_is_recorded_and_only_the_input_column_is_not_null()
    {
        var (columns, input, outer) = Columns(IntType);

        var property = ConstraintProperty.ExtractFromScalar(
            Compare(ComparisonOperator.Equal, new ScaColRef(input), new ScaColRef(outer)), ColRefSet.Singleton(input), colRefs: columns);

        Assert.Equal(new ScaColRef(outer), Assert.Single(property.Comparisons[input]).Expr);
        Assert.False(property.GetDomain(input).AllowsNull);
        Assert.True(property.GetDomain(outer).AllowsNull);
    }

    [Theory]
    [InlineData("GETDATE", false)]
    [InlineData("RAND", false)]
    [InlineData("APP_NAME", true)]
    [InlineData("HASHBYTES", true)]
    [InlineData("CurrentTimestamp", false)]
    [InlineData("NEWID", true)]
    [InlineData("SCOPE.VALUE", false)]
    public void A_function_call_is_recorded_when_it_is_a_known_builtin(string function, bool recorded)
    {
        var type = function switch
        {
            "GETDATE" or "CurrentTimestamp" => new SqlType(SqlTypeCategory.DateTime),
            _ => new SqlType(SqlTypeCategory.UniqueIdentifier),
        };
        var (columns, input, _) = Columns(type);

        var property = ConstraintProperty.ExtractFromScalar(
            Compare(ComparisonOperator.Equal, new ScaColRef(input), new ScaIntrinsic(function, EquatableList<ScalarOp>.Empty)),
            ColRefSet.Singleton(input),
            colRefs: columns);

        Assert.Equal(recorded, property.Comparisons.ContainsKey(input));
    }

    [Theory]
    [InlineData("NEWID", "newid")]
    [InlineData("NEWID", "NEWID")]
    public void Two_calls_of_a_nondeterministic_function_are_the_same_expression(string first, string second)
    {
        var (columns, input, _) = Columns(new SqlType(SqlTypeCategory.UniqueIdentifier));
        var column = new ScaColRef(input);

        var property = ConstraintProperty.ExtractFromScalar(
            new ScaLogical(
                LogicalBoolOp.And,
                EquatableList.Of<ScalarOp>(
                    Compare(ComparisonOperator.Equal, column, new ScaIntrinsic(first, EquatableList<ScalarOp>.Empty)),
                    Compare(ComparisonOperator.NotEqual, column, new ScaIntrinsic(second, EquatableList<ScalarOp>.Empty)))),
            ColRefSet.Singleton(input),
            colRefs: columns);

        Assert.True(property.IsContradiction);
    }

    [Fact]
    public void A_comparison_between_two_outer_operands_records_nothing()
    {
        var (columns, input, outer) = Columns(IntType);

        var property = ConstraintProperty.ExtractFromScalar(
            Compare(ComparisonOperator.Equal, new ScaColRef(outer), new ScaParam("@p", IntType)), ColRefSet.Singleton(input), colRefs: columns);

        Assert.Empty(property.Comparisons);
        Assert.Empty(property.Domains);
    }

    [Theory]
    [InlineData(SqlTypeCategory.Bit, true)]
    [InlineData(SqlTypeCategory.Int, false)]
    public void Only_a_bit_null_constant_conjunct_is_a_contradiction(SqlTypeCategory category, bool expected)
    {
        var property = ConstraintProperty.ExtractFromScalar(new ScaConst(null, new SqlType(category), IsNull: true), ColRefSet.Empty);

        Assert.Equal(expected, property.IsContradiction);
    }

    [Theory]
    [InlineData(SqlTypeCategory.Date)]
    [InlineData(SqlTypeCategory.DateTime)]
    [InlineData(SqlTypeCategory.DateTime2)]
    [InlineData(SqlTypeCategory.SmallDateTime)]
    [InlineData(SqlTypeCategory.DateTimeOffset)]
    public void Date_bounds_in_different_formats_compare_by_value_across_a_year(SqlTypeCategory category)
    {
        var (columns, input, _) = Columns(new SqlType(category));

        var empty = ConstraintProperty.ExtractFromScalar(
            new ScaLogical(LogicalBoolOp.And, EquatableList.Of<ScalarOp>(
                Compare(ComparisonOperator.GreaterThan, new ScaColRef(input), Text("20250101")),
                Compare(ComparisonOperator.LessThan, new ScaColRef(input), Text("2024-12-31")))),
            ColRefSet.Singleton(input),
            colRefs: columns);
        var open = ConstraintProperty.ExtractFromScalar(
            new ScaLogical(LogicalBoolOp.And, EquatableList.Of<ScalarOp>(
                Compare(ComparisonOperator.GreaterThan, new ScaColRef(input), Text("2024-12-31")),
                Compare(ComparisonOperator.LessThan, new ScaColRef(input), Text("20250102")))),
            ColRefSet.Singleton(input),
            colRefs: columns);

        Assert.True(empty.IsContradiction);
        Assert.False(open.IsContradiction);
    }

    [Theory]
    [InlineData(SqlTypeCategory.DateTime, "2024-12-31T23:59:59.999", "2025-01-01")]
    [InlineData(SqlTypeCategory.SmallDateTime, "2024-12-31T23:59:29.999", "2025-01-01")]
    [InlineData(SqlTypeCategory.Date, "2025-01-01T13:00:00", "2025-01-01")]
    [InlineData(SqlTypeCategory.Time, "10:00", "10:00:00.000")]
    public void A_value_is_rounded_to_the_precision_of_the_type(SqlTypeCategory category, string written, string stored)
    {
        var type = new SqlType(category);

        Assert.Equal(TemporalConstant.TryCreate(type, stored)!.Ticks, TemporalConstant.TryCreate(type, written)!.Ticks);
    }

    [Fact]
    public void Offset_values_compare_by_instant()
    {
        var type = new SqlType(SqlTypeCategory.DateTimeOffset);

        Assert.Equal(
            TemporalConstant.TryCreate(type, "2025-01-01T01:00:00+02:00")!.Ticks,
            TemporalConstant.TryCreate(type, "2024-12-31T23:00:00+00:00")!.Ticks);
    }

    [Fact]
    public void A_residual_wanting_caller_keeps_like_and_column_comparisons_as_residual()
    {
        var (columns, input, outer) = Columns(new SqlType(SqlTypeCategory.VarChar, 10));
        var like = new ScaLike(new ScaColRef(input), Text("a%"), IsNot: false);
        var pair = Compare(ComparisonOperator.LessThan, new ScaColRef(input), new ScaColRef(outer));

        var property = ConstraintProperty.ExtractWithResidual(
            new ScaLogical(LogicalBoolOp.And, EquatableList.Of<ScalarOp>(like, pair)),
            ColRefSet.From([input, outer]),
            null,
            columns,
            out var residual);

        Assert.Equal(2, residual.Count);
        Assert.DoesNotContain(property.Domains, entry => entry.Value.HasIntervalObject);
    }
}
