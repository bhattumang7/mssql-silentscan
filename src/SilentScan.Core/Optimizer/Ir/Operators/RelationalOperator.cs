namespace SilentScan.Core.Optimizer.Ir.Operators;

public abstract class RelationalOperator(object arena, uint lineNumber) : BoundOperator(arena, EmptyType, 0, lineNumber)
{
    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment) =>
        throw new NotSupportedException($"{nameof(Copy)} of {GetType().Name}");

    public override void AfterCopy(BoundExpression node) =>
        throw new NotSupportedException($"{nameof(AfterCopy)} of {GetType().Name}");

    public ColumnNameSpace? NameSpace { get; private set; }

    public void Bind(BoundExpression node, SelectBinder binder, SelectFrame frame)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(frame);
        BindNode(node, binder, frame);
        NameSpace = frame.NameSpace;
        if (node.Operator is RelationalOperator current && !ReferenceEquals(current, this))
        {
            current.NameSpace = frame.NameSpace;
        }
    }

    protected abstract void BindNode(BoundExpression node, SelectBinder binder, SelectFrame frame);
}
