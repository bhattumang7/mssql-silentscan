namespace SilentScan.Core.Optimizer.Ir.Operators;

public sealed class StarElementOperator(object arena, uint lineNumber, IReadOnlyList<string> prefix)
    : BoundOperator(arena, EmptyType, 0, lineNumber)
{
    public override int ClassNo => BoundClassCode.StarElement;

    public IReadOnlyList<string> Prefix { get; } = prefix;

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment) =>
        new StarElementOperator(arena, LineNumber, Prefix);

    public override void AfterCopy(BoundExpression node)
    {
    }
}
