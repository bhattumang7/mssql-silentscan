namespace SilentScan.Core.Optimizer.Ir.Normalization;

public sealed class ContextProperties(ColRefSet required, bool duplicateInsensitive, Func<ColRefSet> nullRejected)
{
    private readonly Lazy<ColRefSet> rejected = new(nullRejected);

    public ColRefSet Required { get; } = required;

    public bool DuplicateInsensitive { get; } = duplicateInsensitive;

    public ColRefSet NullRejected => rejected.Value;

    public static ContextProperties Root(ColRefSet required) => new(required, false, static () => ColRefSet.Empty);
}
