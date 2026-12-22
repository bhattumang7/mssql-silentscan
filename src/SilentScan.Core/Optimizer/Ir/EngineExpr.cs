namespace SilentScan.Core.Optimizer.Ir;

public sealed record EngineExpr(ScalarOp Operator, EquatableList<EngineExpr> Children)
{
    public int ChildCount => Children.Count;

    public byte ResultTypeCode { get; init; }
}
