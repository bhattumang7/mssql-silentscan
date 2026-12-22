namespace SilentScan.Core.Optimizer.Ir.Normalization;

public sealed class NormalizationRule
{
    public required int Number { get; init; }

    public required string Name { get; init; }

    public required Func<Normalizer, BoundExpression, bool> Matches { get; init; }

    public required Func<Normalizer, BoundExpression, double> Promise { get; init; }

    public Func<Normalizer, BoundExpression, ContextProperties, BoundExpression?>? Apply { get; init; }

    public bool ParallelDataWarehouseOnly { get; init; }

    public bool RunsFirst { get; init; } = true;

    public bool Ported => Apply is not null;

    public BoundExpression? Substitute(Normalizer normalizer, BoundExpression expression, ContextProperties context) =>
        Apply is { } apply
            ? apply(normalizer, expression, context)
            : throw new NotSupportedException($"normalization rule {Number} {Name}");
}
