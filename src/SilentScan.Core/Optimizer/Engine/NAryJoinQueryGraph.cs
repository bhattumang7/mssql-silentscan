namespace SilentScan.Core.Optimizer.Engine;

internal sealed class NAryJoinQueryGraph
{
    private const double CardOne = 1.0;
    private const int MaxSingleRowSeeds = 6;

    private readonly double[] _cards;
    private readonly List<int[]> _edges;
    private readonly List<int>[] _nodeEdges;

    public NAryJoinQueryGraph(double[] cards, IEnumerable<int[]> edges)
    {
        ArgumentNullException.ThrowIfNull(cards);
        ArgumentNullException.ThrowIfNull(edges);

        _cards = cards;
        _edges = [.. edges];
        _nodeEdges = new List<int>[cards.Length];
        for (var node = 0; node < cards.Length; node++)
        {
            _nodeEdges[node] = [];
        }

        for (var edge = 0; edge < _edges.Count; edge++)
        {
            foreach (var node in _edges[edge].Distinct())
            {
                _nodeEdges[node].Add(edge);
            }
        }
    }

    public int NodeCount => _cards.Length;

    public List<int[]> GenerateOrders()
    {
        var orders = new List<int[]>();
        GenerateFromSmallestInput(orders);
        orders.Add(OriginalOrder());
        return orders;
    }

    public int[] OriginalOrder() => [.. Enumerable.Range(0, NodeCount)];

    public int[] ExtendToCompletion(int start)
    {
        var order = new List<int>(NodeCount) { start };
        var joined = new HashSet<int> { start };
        var remaining = new SortedSet<int>(Enumerable.Range(0, NodeCount));
        remaining.Remove(start);
        while (remaining.Count > 0)
        {
            var next = NextNode(joined, remaining);
            remaining.Remove(next);
            joined.Add(next);
            order.Add(next);
        }

        return [.. order];
    }

    private void GenerateFromSmallestInput(List<int[]> orders)
    {
        var smallestCard = _cards[0];
        var smallestIndex = 0;
        var singleRowSeeds = 0;
        for (var node = 1; node < NodeCount; node++)
        {
            var card = _cards[node];
            if (card < smallestCard)
            {
                smallestCard = card;
                smallestIndex = node;
            }

            if (card > CardOne)
            {
                continue;
            }

            orders.Add(ExtendToCompletion(node));
            singleRowSeeds++;
            if (singleRowSeeds >= MaxSingleRowSeeds)
            {
                break;
            }
        }

        if (CardOne < smallestCard || smallestIndex < 1)
        {
            orders.Add(ExtendToCompletion(smallestIndex));
        }
    }

    private int NextNode(HashSet<int> joined, SortedSet<int> remaining)
    {
        var best = -1;
        var bestCard = 0.0;
        foreach (var node in remaining)
        {
            if (!IsConnected(node, joined))
            {
                continue;
            }

            if (best < 0 || bestCard > _cards[node])
            {
                best = node;
                bestCard = _cards[node];
            }
        }

        return best >= 0 ? best : remaining.Min;
    }

    private bool IsConnected(int node, HashSet<int> joined) =>
        _nodeEdges[node].Any(edge => _edges[edge].Any(joined.Contains));
}
