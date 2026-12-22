namespace SilentScan.Core.Optimizer.Ir.Operators;

public sealed class DerivedTableOperator(object arena, string name, IReadOnlyList<string>? columnNames, uint lineNumber)
    : RelationalOperator(arena, lineNumber)
{
    private const byte AbandonBits = 0x18;

    public override int ClassNo => BoundClassCode.DerivedTable;

    public string Name { get; } = name;

    public IReadOnlyList<string>? ColumnNames { get; } = columnNames;

    protected override void BindNode(BoundExpression node, SelectBinder binder, SelectFrame frame)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(frame);
        binder.BindOperator(node.Children[0]!, frame);
        if ((frame.Byte55 & AbandonBits) != 0)
        {
            return;
        }

        var child = frame.NameSpace;
        binder.ValidateNamespace(child);
        frame.NameSpace = binder.DerivedSpace(
            child ?? throw new NotSupportedException("derived table over a missing name space"), Name, ColumnNames, LineNumber);
    }
}
