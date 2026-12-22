using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class SelectBinder
{
    public bool UdfInliningGroupByFixActive => false;

    public bool SessionGroupByFixBit => false;

    public GroupingBindScope? ScopeOf(ValueReference reference) =>
        activeGrouping is null || reference.Owner is null ? null : new GroupingBindScope { ClauseKind = clause, GroupingExpression = activeGrouping };

    public IReadOnlyList<ValueReference>? GroupByListOf(BoundOperator groupBy) => [.. ((GroupByOperator)groupBy).Grouping];

    public ValueReference? FindInProjectList(BoundExpression projectList, BoundExpression expression) =>
        throw new NotSupportedException(nameof(FindInProjectList));

    public bool AlgebraicallyMatches(BoundExpression expression, BoundExpression candidate) =>
        ProjectElementBinding.SimpleColumn(expression) is { } left
        && ProjectElementBinding.SimpleColumn(candidate) is { } right
        && ReferenceEquals(left, right);

    public bool ChecksGroupingBelow(BoundOperator child) => child is not BoundAggregate;

    public string ObjectNameOf(ValueReference reference)
    {
        if (reference is ComputedValueReference { Qualifier: { } qualifier })
        {
            return qualifier[^1];
        }

        var table = (reference as TableColumnValueReference)?.Table ?? throw new NotSupportedException(nameof(ObjectNameOf));
        if (table.GetExposedName() is not { } name)
        {
            return table.DisplayName;
        }

        return string.IsNullOrEmpty(name.Schema) ? name.ObjectName ?? string.Empty : $"{name.Schema}.{name.ObjectName}";
    }

    internal void CheckGroupingAt(BoundExpression predicate, SelectFrame frame)
    {
        if (frame.Grouping is { } grouping)
        {
            CheckGrouping([predicate], grouping, frame.State);
        }
    }

    private static bool ReferencesColumn(BoundExpression expression) =>
        expression.Operator is IdentifierOperator { Value.Owner: not null }
        || expression.Children.Any(child => child is not null && ReferencesColumn(child));

    internal BoundExpression SetGrouped(SelectFrame frame, uint line)
    {
        query.UsesAggregates = true;
        if (frame.Grouping is { } existing)
        {
            return existing;
        }

        if (frame.UngroupedColumn)
        {
            throw new NotSupportedException("SetGrouped: deferred grouping errors of an earlier column, whose writer is not read");
        }

        var grouping = new BoundExpression(
            new GroupByOperator(Arena, BoundClassCode.GroupBy, line),
            null,
            new BoundExpression(new ElementListOperator(Arena, line)));
        frame.Grouping = grouping;
        frame.CreatedGrouping = grouping;
        return grouping;
    }

    private void CheckGrouping(IEnumerable<BoundExpression> expressions, BoundExpression grouping, int kind)
    {
        clause = kind;
        activeGrouping = grouping;
        foreach (var expression in expressions.Where(expression => ChecksGroupingBelow(expression.Operator)))
        {
            GroupingChecks.ReportErrors(expression, this);
        }

        activeGrouping = null;
    }
}
