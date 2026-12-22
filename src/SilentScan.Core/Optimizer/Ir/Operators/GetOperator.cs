namespace SilentScan.Core.Optimizer.Ir.Operators;

public sealed class GetOperator(object arena, ObjectNameParts name, ObjectNameParts? correlation, string qualifiedName, uint lineNumber)
    : RelationalOperator(arena, lineNumber)
{
    public override int ClassNo => BoundClassCode.Get;

    public ObjectNameParts Name { get; } = name;

    public ObjectNameParts? Correlation { get; } = correlation;

    public string QualifiedName { get; } = qualifiedName;

    public TableBinding? Table { get; set; }

    public TableHintState? Hints { get; init; }

    protected override void BindNode(BoundExpression node, SelectBinder binder, SelectFrame frame) =>
        binder.BindGet(node, this, frame);

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment)
    {
        var table = map switch
        {
            null => Table?.Copy(),
            TargetCopyMap target => Table is null ? null : target.CopyTable(Table),
            _ => throw new NotSupportedException("the copy of a table source through another value reference map"),
        };
        var copy = new GetOperator(arena, Name, Correlation, QualifiedName, LineNumber) { Table = table, Hints = Hints };
        copy.CopyHeaderFrom(this);
        return copy;
    }

    public override void AfterCopy(BoundExpression node)
    {
        if (Table is not null)
        {
            Table.HostExpression = node;
        }
    }
}
