using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record RelPlannedAccess(DeliveredPlan Plan) : RelOp;

public sealed record RelJoinIdx(EquatableList<JoinColPredicate> Predicates, double Rows) : RelOp
{
    public ColRefSet? BuildColumns { get; init; }
}

public sealed record RelUnionArms(EquatableList<ColRefId> OutputCols) : RelOp;
