namespace SilentScan.Core.Optimizer.Ir.Operators;

public sealed class GetOperator(object arena, ObjectNameParts name, ObjectNameParts? correlation, string qualifiedName, uint lineNumber)
    : RelationalOperator(arena, lineNumber)
{
    public override int ClassNo => BoundClassCode.Get;

    public ObjectNameParts Name { get; } = name;

    public ObjectNameParts? Correlation { get; } = correlation;

    public string QualifiedName { get; } = qualifiedName;

    public TableBinding? Table { get; set; }

    protected override void BindNode(BoundExpression node, SelectBinder binder, SelectFrame frame) =>
        binder.BindGet(node, this, frame);
}
