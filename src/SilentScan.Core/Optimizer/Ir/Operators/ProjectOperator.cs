namespace SilentScan.Core.Optimizer.Ir.Operators;

public sealed class ProjectOperator(object arena, int classNo, uint lineNumber) : RelationalOperator(arena, lineNumber)
{
    public override int ClassNo { get; } = classNo;

    protected override void BindNode(BoundExpression node, SelectBinder binder, SelectFrame frame) =>
        throw new NotSupportedException("rebinding a projection");
}

public sealed class ElementListOperator(object arena, uint lineNumber) : BoundOperator(arena, EmptyType, 0, lineNumber)
{
    public override int ClassNo => BoundClassCode.ElementList;

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment) =>
        new ElementListOperator(arena, LineNumber);

    public override void AfterCopy(BoundExpression node)
    {
    }
}

public sealed class ConstantListOperator(object arena, uint lineNumber) : BoundOperator(arena, EmptyType, 0, lineNumber)
{
    public override int ClassNo => BoundClassCode.ConstantList;

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment) =>
        new ConstantListOperator(arena, LineNumber);

    public override void AfterCopy(BoundExpression node)
    {
    }
}

public sealed class ExpressionListOperator(object arena, uint lineNumber) : BoundOperator(arena, EmptyType, 0, lineNumber)
{
    public override int ClassNo => BoundClassCode.ExpressionList;

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment) =>
        new ExpressionListOperator(arena, LineNumber);

    public override void AfterCopy(BoundExpression node)
    {
    }
}

public sealed class SelectElementOperator(object arena, uint lineNumber, ComputedValueReference value)
    : ProjectElementOperator(arena, lineNumber, value)
{
    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment) =>
        throw new NotSupportedException($"{nameof(Copy)} of {nameof(SelectElementOperator)}");

    public override void AfterCopy(BoundExpression node) =>
        throw new NotSupportedException($"{nameof(AfterCopy)} of {nameof(SelectElementOperator)}");
}
