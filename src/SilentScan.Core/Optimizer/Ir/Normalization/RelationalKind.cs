using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir.Normalization;

public enum RelationalKind
{
    Get,
    Select,
    Project,
    SequenceProject,
    Join,
    NaryJoin,
    FullOuterJoin,
    LeftOuterJoin,
    RightOuterJoin,
    LeftSemiJoin,
    RightSemiJoin,
    LeftAntiSemiJoin,
    RightAntiSemiJoin,
    Apply,
    GroupBy,
    Union,
    UnionAll,
    SwitchUnion,
    Top,
    GroupByTop,
    Spool,
    Cube,
    Rollup,
    ConstantTable,
    Pivot,
    Unpivot,
    Iterate,
    RecursiveReference,
    TableFunction,
    StreamingTableFunction,
    CorrelatedFunction,
    RestrictionRemap,
    Choose,
    ViewAnchor,
    RemoteUpdate,
    RemoteDelete,
    RemoteInsert,
    Update,
    Delete,
    Insert,
    VerifyConstraint,
    IndexCreate,
}

public static class RelationalKinds
{
    public static RelationalKind Of(BoundExpression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        return expression.Operator switch
        {
            GetOperator => RelationalKind.Get,
            SelectOperator => RelationalKind.Select,
            ProjectOperator => RelationalKind.Project,
            GroupByOperator => RelationalKind.GroupBy,
            JoinOperator { JoinType: BoundJoinType.Inner } => RelationalKind.Join,
            JoinOperator { JoinType: BoundJoinType.LeftOuter } => RelationalKind.LeftOuterJoin,
            JoinOperator { JoinType: BoundJoinType.RightOuter } => RelationalKind.RightOuterJoin,
            JoinOperator { JoinType: BoundJoinType.FullOuter } => RelationalKind.FullOuterJoin,
            _ => throw new NotSupportedException($"normalization of {expression.Operator.GetType().Name}"),
        };
    }

    public static int RelationalChildren(RelationalKind kind) => kind switch
    {
        RelationalKind.Get => 0,
        RelationalKind.Select or RelationalKind.Project or RelationalKind.GroupBy => 1,
        RelationalKind.Join or RelationalKind.LeftOuterJoin or RelationalKind.RightOuterJoin or RelationalKind.FullOuterJoin => 2,
        _ => throw new NotSupportedException($"inputs of {kind}"),
    };
}
