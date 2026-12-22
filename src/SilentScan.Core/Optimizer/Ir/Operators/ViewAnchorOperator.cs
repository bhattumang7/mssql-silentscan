namespace SilentScan.Core.Optimizer.Ir.Operators;

public sealed class ViewAnchorOperator(object arena, TableBinding table, ViewAnchorState state, Func<ViewResolution> resolve, uint lineNumber)
    : RelationalOperator(arena, lineNumber)
{
    public override int ClassNo => BoundClassCode.ViewAnchor;

    public TableBinding Table { get; } = table;

    public ViewAnchorState Anchor { get; } = state;

    public ViewResolution Resolve() => resolve();

    protected override void BindNode(BoundExpression node, SelectBinder binder, SelectFrame frame) =>
        throw new NotSupportedException("binding a bound view anchor");
}
