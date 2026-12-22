namespace SilentScan.Core.Optimizer.Ir.Operators;

public sealed class FromListOperator(object arena, uint lineNumber) : RelationalOperator(arena, lineNumber)
{
    private const int FromState = 1;

    private const byte AbandonBits = 0x18;

    public override int ClassNo => BoundClassCode.FromList;

    protected override void BindNode(BoundExpression node, SelectBinder binder, SelectFrame frame)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(frame);
        frame.State = FromState;
        var left = node.Children[0]!;
        binder.BindOperator(left, frame);
        if ((frame.Byte55 & AbandonBits) != 0)
        {
            return;
        }

        JoinBinding.MarkJoinInput(left);
        for (var index = 1; index < node.Children.Length; index++)
        {
            var leftSpace = frame.NameSpace;
            frame.NameSpace = null;
            frame.State = FromState;
            var right = node.Children[index]!;
            binder.BindOperator(right, frame);
            JoinBinding.MarkJoinInput(right);
            var join = new BoundExpression(new JoinOperator(Arena, BoundJoinType.Inner, LineNumber), left, right, null);
            JoinBinding.BindSelf(join, new JoinFacts(BoundJoinType.Inner), binder, frame, leftSpace, frame.NameSpace);
            left = join;
        }

        node.Replacement = left;
    }
}
