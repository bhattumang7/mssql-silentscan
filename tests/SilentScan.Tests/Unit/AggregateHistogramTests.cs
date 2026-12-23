using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class AggregateHistogramTests
{
    [Theory]
    [InlineData(AggregateKinds.Sum, 1.0)]
    [InlineData(AggregateKinds.Count, 0.0)]
    [InlineData(AggregateKinds.StandardDeviation, 0.0)]
    public void OneGroupOverNoRowsGivesNullsOnlyForTheKindsThatReturnNull(int kind, double nullRows)
    {
        var type = AggregateKeyType.From(new SqlType(SqlTypeCategory.Int))!;
        var input = new WalkHistogram(new WalkKey(0L, 0), 1.0, 1.0, 1.0, [], 0.0, 0.0, 0.0, WalkKeyKind.Numeric);

        var histogram = AggregateHistogram.Create(new AggregateRequest(kind, false, 0.0, 1.0, type, true, false), input);

        Assert.NotNull(histogram);
        Assert.Equal(nullRows, histogram.NullRows);
    }
}
