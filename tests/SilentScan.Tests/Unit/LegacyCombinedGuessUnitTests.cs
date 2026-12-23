using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class LegacyCombinedGuessUnitTests
{
    private static readonly SqlType Int = new(SqlTypeCategory.Int);

    [Theory]
    [InlineData("two_columns", 115.4782)]
    [InlineData("one_column_twice", 115.4782)]
    [InlineData("with_equality", 44.45698)]
    [InlineData("negated_equality", 44.45698)]
    [InlineData("not_in", 28.86955)]
    [InlineData("alone", 822.1721)]
    public void CountsTheGuessedComparisonsOfAConjunctionTogether(string shape, double expected)
    {
        var options = CardinalityModelOptions.Legacy(170);
        var table = new CatalogTable(
            "dbo",
            "T",
            CatalogTableKind.Table,
            [
                new CatalogColumn("n", Int, false, false, false, false),
                new CatalogColumn("z", Int, false, false, false, false),
            ],
            [],
            "t.sql",
            1,
            RowCount: 1000);
        var colRefs = new ColRefTable();
        var n = colRefs.AllocateBaseColumn(table, table.Columns[0], "t");
        var z = colRefs.AllocateBaseColumn(table, table.Columns[1], "t");
        var stats = new EngineStatsState(
            1000.0,
            1000.0,
            new Dictionary<ColRefId, ColRefStatInfo>
            {
                [n] = new(n, null, "n", null, 4.0, 0.0, 4.0, false, false),
                [z] = new(z, null, "z", null, 4.0, 0.0, 4.0, false, false),
            },
            [],
            [],
            ConstraintProperty.Empty);

        var v = new ScaParam("@v", Int);
        var w = new ScaParam("@w", Int);
        var differs = new ScaComp(ComparisonOperator.NotEqual, new ScaColRef(n), v, false);
        var equals = new ScaComp(ComparisonOperator.Equal, new ScaColRef(z), w, false);
        ScalarOp predicate = shape switch
        {
            "two_columns" => And(differs, new ScaComp(ComparisonOperator.NotEqual, new ScaColRef(z), w, false)),
            "one_column_twice" => And(differs, new ScaComp(ComparisonOperator.NotEqual, new ScaColRef(n), w, false)),
            "with_equality" => And(differs, equals),
            "negated_equality" => And(
                new ScaLogical(LogicalBoolOp.Not, EquatableList.Of<ScalarOp>(new ScaComp(ComparisonOperator.Equal, new ScaColRef(n), v, false))),
                equals),
            "not_in" => And(new ScaInList(new ScaColRef(n), EquatableList.Of<ScalarOp>(v, w), IsNot: true), equals),
            _ => differs,
        };

        var actual = SingleTableCeCalculator.EstimateSelectivity(stats, predicate, colRefs, options) * 1000.0;

        Assert.Equal(expected, actual, 3);
    }

    private static ScaLogical And(ScalarOp first, ScalarOp second) =>
        new ScaLogical(LogicalBoolOp.And, EquatableList.Of(first, second));
}
