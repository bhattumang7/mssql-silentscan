namespace SilentScan.Core.Optimizer.Ir;

public sealed record WindowShape(
    EquatableList<ScalarOp> Partitions,
    EquatableList<ScalarOp> Order,
    bool HasFrame,
    bool HasName)
{
    public NamedWindow? Named { get; init; }

    public bool HasOrder => Named?.Written.Order ?? Order.Count > 0;
}

public sealed record AggregateCall(
    EquatableList<ScalarOp> Arguments,
    bool Star,
    EquatableList<ScalarOp>? WithinGroup,
    bool WithinGroupDescending,
    WindowShape? Window,
    bool? IgnoresNulls)
{
    public bool All { get; init; }

    public bool ReturnsJson { get; init; }
}
