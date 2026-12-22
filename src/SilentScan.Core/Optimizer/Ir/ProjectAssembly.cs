namespace SilentScan.Core.Optimizer.Ir;

public abstract class ProjectAssembly
{
    public EngineExpr Pull(EngineExpr tree, ColRefSet? columns, bool first, bool second)
    {
        ArgumentNullException.ThrowIfNull(tree);

        var map = new ColumnExpressionMap();
        var pulled = PullInto(tree, map, first, second);
        if (columns is not { IsEmpty: false } requested)
        {
            return pulled;
        }

        var elements = new List<EngineExpr>();
        foreach (var column in requested.ToList())
        {
            if (map.Entries.TryGetValue(column, out var expression))
            {
                elements.Add(new EngineExpr(CreateElement(column), EquatableList.Of(expression)));
            }
        }

        if (elements.Count == 0)
        {
            return pulled;
        }

        var list = new EngineExpr(CreateList(), EquatableList.From(elements));
        return new EngineExpr(CreateProject(), EquatableList.Of(pulled, list));
    }

    protected abstract EngineExpr PullInto(EngineExpr tree, ColumnExpressionMap map, bool first, bool second);

    protected abstract ScalarOp CreateElement(ColRefId column);

    protected abstract ScalarOp CreateList();

    protected abstract ScalarOp CreateProject();
}
