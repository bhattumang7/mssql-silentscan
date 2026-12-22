namespace SilentScan.Core.Optimizer.Ir.Operators;

public sealed class SelectQueryOperator(object arena, uint lineNumber) : RelationalOperator(arena, lineNumber)
{
    private const int QueryState = 9;

    private const byte ClearedQueryBit = 0x10;

    public override int ClassNo => BoundClassCode.SelectQuery;

    public IReadOnlyList<BoundOutputColumn> Output { get; private set; } = [];

    protected override void BindNode(BoundExpression node, SelectBinder binder, SelectFrame frame)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(frame);
        frame.State = QueryState;
        frame.Byte54 = (byte)(frame.Byte54 & ~ClearedQueryBit);
        binder.BindOperator(node.Children[0]!, frame);
        if (binder.HasErrors)
        {
            return;
        }

        var space = frame.NameSpace ?? throw new NotSupportedException("VerifyOutput without a name space");
        OutputChecks.VerifyOutput(space, binder);
        Output = OutputChecks.SnapshotMetadata(space);
    }
}
