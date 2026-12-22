namespace SilentScan.Core.Optimizer.Ir;

public interface ISequencePayloadOperator
{
    bool HasSequencePayload { get; }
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

public abstract class ProjectReduction
{
    private const int SequenceProjectClassNo = 0x1e;

    private const int ProjectListChild = 1;

    public static EngineExpr ReduceList(EngineExpr projectList, ColRefSet required)
    {
        ArgumentNullException.ThrowIfNull(projectList);

        if (projectList.ChildCount == 0)
        {
            return projectList;
        }

        var kept = new List<EngineExpr>();
        foreach (var element in projectList.Children)
        {
            if (((IColumnOperator)element.Operator).Column is { } column && required.Contains(column))
            {
                kept.Add(element);
            }
        }

        return kept.Count == projectList.ChildCount
            ? projectList
            : new EngineExpr(projectList.Operator, EquatableList.From(kept));
    }

    public EngineExpr? Reduce(EngineExpr expr, ColRefSet required, ref bool removedProject)
    {
        ArgumentNullException.ThrowIfNull(expr);

        var hasPayload = ((ISequencePayloadOperator)expr.Operator).HasSequencePayload;
        var list = expr.Children[ProjectListChild];
        var reduced = ReduceList(list, required);
        if (!hasPayload && ReferenceEquals(reduced, list))
        {
            return null;
        }

        var input = expr.Children[0];
        if (reduced.ChildCount == 0)
        {
            removedProject = true;
            return input;
        }

        var projecting = expr.Operator.ClassNo == SequenceProjectClassNo ? CreateSequenceProject() : CreateProject();
        return new EngineExpr(projecting, EquatableList.Of(input, reduced));
    }

    protected abstract ScalarOp CreateProject();

    protected abstract ScalarOp CreateSequenceProject();
}
