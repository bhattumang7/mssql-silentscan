namespace SilentScan.Core.Optimizer.Ir;

public sealed record WindowShape(
    EquatableList<ScalarOp> Partitions,
    EquatableList<ScalarOp> Order,
    bool HasFrame,
    bool HasName)
{
    public bool HasOrder => Order.Count > 0;
}

public sealed record AggregateCall(
    EquatableList<ScalarOp> Arguments,
    bool Star,
    EquatableList<ScalarOp>? WithinGroup,
    bool WithinGroupDescending,
    WindowShape? Window,
    bool? IgnoresNulls);
