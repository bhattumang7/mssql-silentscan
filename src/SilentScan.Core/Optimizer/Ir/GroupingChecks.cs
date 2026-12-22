namespace SilentScan.Core.Optimizer.Ir;

public sealed class GroupingBindScope
{
    public int ClauseKind { get; init; }

    public BoundExpression? GroupingExpression { get; init; }

    public bool HasQword68 { get; init; }

    public byte Byte70 { get; init; }
}

public readonly record struct GroupingError(int Number, int Severity, int State, uint Line, string ObjectName, string ColumnName);

public interface IGroupingEnvironment
{
    bool UdfInliningGroupByFixActive { get; }

    bool SessionGroupByFixBit { get; }

    GroupingBindScope? ScopeOf(ValueReference reference);

    IReadOnlyList<ValueReference>? GroupByListOf(BoundOperator groupBy);

    ValueReference? FindInProjectList(BoundExpression projectList, BoundExpression expression);

    bool AlgebraicallyMatches(BoundExpression expression, BoundExpression candidate);

    bool ChecksGroupingBelow(BoundOperator child);

    string ObjectNameOf(ValueReference reference);

    void Report(GroupingError finding);
}

public static class GroupingChecks
{
    private const int SubqueryClassNo = 0x5b;

    private const int SecondSubqueryClassNo = 0x5c;

    private const int SelectClause = 2;

    private const int HavingClause = 7;

    private const int OrderClause = 8;

    private const int SelectListError = 8120;

    private const int HavingError = 8121;

    private const int OrderError = 8127;

    private const int ErrorSeverity = 16;

    private const int ErrorState = 1;

    public static bool IsInvalidGrouping(GroupingBindScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return scope.HasQword68 || scope.Byte70 != 0;
    }

    public static void Check(GroupingBindScope scope, BoundExpression expression, IGroupingEnvironment environment)
    {
        if (IsInvalidGrouping(scope))
        {
            ReportErrors(expression, environment);
        }
    }

    public static void ReportErrors(BoundExpression expression, IGroupingEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(environment);
        if (expression.Operator.ClassNo is SubqueryClassNo or SecondSubqueryClassNo)
        {
            return;
        }

        if (ProjectElementBinding.SimpleColumn(expression) is { } column)
        {
            ReportColumnError(column, expression, environment);
            return;
        }

        foreach (var child in expression.Children)
        {
            var fixActive = environment.UdfInliningGroupByFixActive && environment.SessionGroupByFixBit;
            if (child is not null && (environment.ChecksGroupingBelow(child.Operator) || fixActive))
            {
                ReportErrors(child, environment);
            }
        }
    }

    public static void ReportColumnError(ValueReference reference, BoundExpression expression, IGroupingEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(environment);
        if (environment.ScopeOf(reference) is not { GroupingExpression: not null } scope
            || scope.ClauseKind is not (SelectClause or HavingClause or OrderClause)
            || FindGroupingExpression(scope, expression, environment) is not null)
        {
            return;
        }

        var number = scope.ClauseKind switch
        {
            HavingClause => HavingError,
            SelectClause => SelectListError,
            _ => OrderError,
        };
        environment.Report(new GroupingError(
            number,
            ErrorSeverity,
            ErrorState,
            expression.Operator.LineNumber,
            environment.ObjectNameOf(reference),
            reference.Name));
    }

    public static ValueReference? FindGroupingExpression(GroupingBindScope scope, BoundExpression expression, IGroupingEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return scope.GroupingExpression is { } grouping ? FindInGroupByList(grouping, expression, environment) : null;
    }

    public static ValueReference? FindInGroupByList(BoundExpression grouping, BoundExpression expression, IGroupingEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(grouping);
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(environment);
        if (environment.GroupByListOf(grouping.Operator) is not { } list)
        {
            var projectList = grouping.Children[1] ?? throw new ArgumentException("The grouping has no project list.", nameof(grouping));
            return environment.FindInProjectList(projectList, expression);
        }

        foreach (var item in list)
        {
            var candidate = (item as ComputedValueReference)?.Element?.Children[0]
                ?? throw new ArgumentException("A grouping item has no element expression.", nameof(grouping));
            if (environment.AlgebraicallyMatches(expression, candidate))
            {
                return item;
            }
        }

        return null;
    }
}

public sealed class GroupingColumnUse
{
    public uint Positions { get; set; }

    public bool Repeated { get; set; }
}

public interface IGroupingColumnEnvironment
{
    ValueReference RegistrationKeyOf(ValueReference reference);

    void MarkRepeated(ValueReference reference);
}

public sealed class GroupingColumnRegistry
{
    private readonly Dictionary<ValueReference, GroupingColumnUse> uses = new(ReferenceEqualityComparer.Instance);

    public GroupingColumnUse? UseOf(ValueReference key) => uses.GetValueOrDefault(key);

    public void Register(ValueReference reference, int position, IGroupingColumnEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(environment);
        var key = environment.RegistrationKeyOf(reference);
        if (uses.TryGetValue(key, out var use))
        {
            use.Positions |= 1u << position;
            use.Repeated = true;
            environment.MarkRepeated(reference);
            return;
        }

        uses.Add(key, new GroupingColumnUse { Positions = 1u << position });
    }
}
