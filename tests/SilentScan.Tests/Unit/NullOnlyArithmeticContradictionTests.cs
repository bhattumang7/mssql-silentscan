using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class NullOnlyArithmeticContradictionTests
{
    [Fact]
    public void ANullTestBesideAComparisonOfArithmeticOnTheSameColumnIsAContradiction()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var column = new ColRefId(0);
        var predicate = new ScaLogical(
            LogicalBoolOp.And,
            EquatableList.Of<ScalarOp>(
                new ScaIsNull(new ScaColRef(column), false),
                new ScaComp(
                    ComparisonOperator.GreaterThan,
                    new ScaArithmetic("Multiply", new ScaColRef(column), new ScaConst(2L, intType, false)),
                    new ScaConst(100L, intType, false),
                    false)));

        var property = ConstraintProperty.ExtractFromScalar(predicate, ColRefSet.Singleton(column));

        Assert.True(property.IsContradiction);
    }
}
