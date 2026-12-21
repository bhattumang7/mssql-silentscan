namespace SilentScan.Core.Optimizer.Ir;

public enum QueryHintKind
{
    Other = 0,
    TableHint = 0xb,
}

public sealed class QueryHintList
{
    public const int TableHintRepeated = 8720;

    private readonly List<string> tableHintTargets = [];

    private readonly IEqualityComparer<string> names;

    public QueryHintList(IEqualityComparer<string> names)
    {
        this.names = names;
    }

    public int TableHintCount => tableHintTargets.Count;

    public int Add(QueryHintKind kind, string objectName)
    {
        if (kind != QueryHintKind.TableHint)
        {
            return 0;
        }

        if (tableHintTargets.Contains(objectName, names))
        {
            return TableHintRepeated;
        }

        tableHintTargets.Add(objectName);
        return 0;
    }
}
