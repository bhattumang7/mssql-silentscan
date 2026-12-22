using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ConvertOperatorByteTests
{
    [Fact]
    public void ANewConvertHasTheByteSet() => Assert.True(new FakeConvert(new TypeInfo(TdsTypeCode.SqlInt, 0, 4, 10, 0, 0)).Option4C);
}
