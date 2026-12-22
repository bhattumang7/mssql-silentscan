namespace SilentScan.Core.Optimizer.Ir;

public sealed record QueryDependency(uint Type, uint Second, uint First, uint Reserved, ulong Identifier, string? Name, uint Last, byte Marks);

public sealed class QueryDependencyList
{
    private const byte ThreadMark = 8;

    private readonly List<QueryDependency> items = [];

    public IReadOnlyList<QueryDependency> Items => items;

    public QueryDependency Register(uint type, uint first, uint second, ulong identifier, string? name, uint last, bool threadMarked)
    {
        var dependency = new QueryDependency(type, second, first, 0, identifier, name, last, threadMarked ? ThreadMark : (byte)0);
        items.Add(dependency);
        return dependency;
    }
}
