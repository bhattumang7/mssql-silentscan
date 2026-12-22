namespace SilentScan.Core.Optimizer.Ir;

public interface IColumnOperator
{
    ColRefId? Column { get; }
}

public sealed class ColumnExpressionMap
{
    private readonly Dictionary<ColRefId, EngineExpr> _entries = [];

    public IReadOnlyDictionary<ColRefId, EngineExpr> Entries => _entries;

    public bool Enter(ColRefId column, EngineExpr expression) => _entries.TryAdd(column, expression);

    public void AddProjectElements(EngineExpr projectList, Func<EngineExpr, bool> isKeptAsElement, ICollection<EngineExpr> kept)
    {
        ArgumentNullException.ThrowIfNull(projectList);
        ArgumentNullException.ThrowIfNull(isKeptAsElement);
        ArgumentNullException.ThrowIfNull(kept);

        foreach (var element in projectList.Children)
        {
            if (isKeptAsElement(element))
            {
                kept.Add(element);
                continue;
            }

            var column = ((IColumnOperator)element.Operator).Column
                ?? throw new InvalidOperationException("A project element defines no column.");
            Enter(column, element.Children[0]);
        }
    }

    public void AppendFrom(ColumnExpressionMap source)
    {
        ArgumentNullException.ThrowIfNull(source);

        foreach (var (column, expression) in source._entries)
        {
            Enter(column, expression);
        }
    }
}
