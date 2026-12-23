namespace SilentScan.Core.Optimizer.Costing;

public static class LoopJoinChildContext
{
    public static LoopJoinContext Outer(LoopJoinContext parent, LoopJoinCachedInfo info)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(info);
        return new LoopJoinContext
        {
            GoalRewinds = info.GoalRewinds,
            GoalRebinds = info.GoalRebinds,
            Ordered = info.ContextOrdered,
            Executions = Math.Min(info.ContextExecutions, parent.ExecutionRows),
            ExecutionRows = parent.ExecutionRows,
        };
    }

    public static LoopJoinContext Inner(LoopJoinContext parent, LoopJoinCachedInfo info, bool isApply)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(info);
        var rows = parent.ExecutionRows;
        var executions = parent.Executions;
        if (isApply)
        {
            if (parent.ExecutionRows > 1.0)
            {
                rows = info.OuterRows > 1.0
                    ? CorrelatedExecutionModel.Handle(parent.ExecutionRows * info.OuterRows)
                    : parent.ExecutionRows;
            }
            else
            {
                rows = info.OuterRows;
            }

            rows = 1.0 > rows ? 1.0 : rows;
            executions = info.ReferenceExecutions;
        }

        return new LoopJoinContext
        {
            GoalRewinds = info.RewindsAtGoal,
            GoalRebinds = info.RebindsAtGoal,
            Ordered = info.ReferencesOrdered,
            Executions = Math.Min(executions, rows),
            ExecutionRows = rows,
        };
    }

    public static LoopJoinContext? Rebind(LoopJoinContext? parent, bool childHasUnboundParameters)
    {
        if (parent is null)
        {
            return null;
        }

        var child = new LoopJoinContext
        {
            GoalRewinds = childHasUnboundParameters
                ? parent.GoalRewinds
                : CorrelatedExecutionModel.Handle(parent.GoalRewinds + parent.GoalRebinds),
            GoalRebinds = childHasUnboundParameters ? parent.GoalRebinds : 0.0,
            Ordered = parent.Ordered,
            Executions = parent.Executions,
            ExecutionRows = parent.ExecutionRows,
        };
        return child == new LoopJoinContext() ? null : child;
    }

    public static LoopJoinContext Spool(LoopJoinContext parent)
    {
        ArgumentNullException.ThrowIfNull(parent);
        return new LoopJoinContext
        {
            Ordered = parent.Ordered,
            Executions = parent.Executions,
            ExecutionRows = parent.ExecutionRows,
        };
    }
}
