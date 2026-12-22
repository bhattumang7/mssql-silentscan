namespace SilentScan.Core.Optimizer.Ir;

public sealed class BoundAggregate(object arena, int kind, bool distinct) : BoundOperator(arena, EmptyType, 1, 0)
{
    public override int ClassNo => ScalarClassNo.Aggregate;

    public int Kind { get; } = kind;

    public bool Distinct { get; } = distinct;

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment)
    {
        var copy = new BoundAggregate(arena, Kind, Distinct);
        copy.CopyHeaderFrom(this);
        return copy;
    }

    public override void AfterCopy(BoundExpression node)
    {
    }

    public override bool DeriveType(BoundExpression node, ScalarDerivation derivation, bool raise)
    {
        ArgumentNullException.ThrowIfNull(derivation);
        return derivation.DeriveAggregate(node, this, raise);
    }
}
