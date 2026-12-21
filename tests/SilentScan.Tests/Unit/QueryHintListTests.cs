using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class QueryHintListTests
{
    [Fact]
    public void AddingTwoTableHintsForOneObjectRaises8720()
    {
        var list = new QueryHintList(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(0, list.Add(QueryHintKind.TableHint, "t"));
        Assert.Equal(8720, list.Add(QueryHintKind.TableHint, "T"));
        Assert.Equal(1, list.TableHintCount);
    }

    [Fact]
    public void DifferentObjectsAndOtherHintKindsAreNotChecked()
    {
        var list = new QueryHintList(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(0, list.Add(QueryHintKind.TableHint, "a"));
        Assert.Equal(0, list.Add(QueryHintKind.TableHint, "b"));
        Assert.Equal(0, list.Add(QueryHintKind.Other, "a"));
        Assert.Equal(0, list.Add(QueryHintKind.Other, "a"));
    }
}
