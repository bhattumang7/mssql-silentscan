using SilentScan.Core.Optimizer.Engine.Cardinality;

namespace SilentScan.Tests.Unit;

public class TrimCandidateHeapTests
{
    [Fact]
    public void RemovesSmallestDensityFirstWithTheEngineTieOrder()
    {
        var heap = new TrimCandidateHeap();
        heap.Insert(1, 5.0);
        heap.Insert(2, 5.0);
        heap.Insert(3, 2.0);
        heap.Insert(4, 5.0);
        var order = new List<int>();

        while (heap.TryRemove(out var position))
        {
            order.Add(position);
        }

        Assert.Equal([3, 2, 4, 1], order);
    }
}
