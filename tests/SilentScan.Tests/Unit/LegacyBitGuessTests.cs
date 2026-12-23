using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class LegacyBitGuessTests
{
    [Theory]
    [InlineData(false, false, ComparisonOperator.NotEqual, 0.5)]
    [InlineData(true, false, ComparisonOperator.NotEqual, 0.67)]
    [InlineData(false, true, ComparisonOperator.Equal, 0.5)]
    [InlineData(true, true, ComparisonOperator.Equal, 0.33)]
    [InlineData(false, true, ComparisonOperator.NotEqual, 0.5)]
    public void LegacyBitComparisonTakesTheBitGuess(bool nullable, bool againstColumn, ComparisonOperator op, double expected)
    {
        var bitType = new SqlType(SqlTypeCategory.Bit);
        var table = new CatalogTable(
            "dbo", "Bg", CatalogTableKind.Table,
            [new CatalogColumn("a", bitType, nullable, false, false, false), new CatalogColumn("c", bitType, false, false, false, false)],
            [], "t.sql", 1);
        var colRefs = new ColRefTable();
        var a = colRefs.AllocateBaseColumn(table, table.Columns[0], "t");
        var c = colRefs.AllocateBaseColumn(table, table.Columns[1], "t");
        var stats = new EngineStatsState(
            1000.0,
            1000.0,
            new Dictionary<ColRefId, ColRefStatInfo>
            {
                [a] = new(a, null, "a", null, 1.0, 0.0, 1.0, false, false),
                [c] = new(c, null, "c", null, 1.0, 0.0, 1.0, false, false),
            },
            [],
            [],
            ConstraintProperty.Empty);
        ScalarOp other = againstColumn ? new ScaColRef(c) : new ScaParam("@v", bitType);
        var predicate = new ScaComp(op, new ScaColRef(a), other, false);

        var selectivity = SingleTableCeCalculator.EstimateSelectivity(stats, predicate, colRefs, CardinalityModelOptions.Legacy(170));

        Assert.Equal(expected, selectivity, 8);
    }
}
