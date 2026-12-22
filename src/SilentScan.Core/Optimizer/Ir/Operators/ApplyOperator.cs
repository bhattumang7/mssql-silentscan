namespace SilentScan.Core.Optimizer.Ir.Operators;

public sealed class ApplyOperator(object arena, BoundJoinType joinType, uint lineNumber) : RelationalOperator(arena, lineNumber)
{
    private const int TableFunctionCallClass = 0x174;

    private const int ApplyReason = 0x2a;

    private const int FromState = 1;

    private const byte CorrelatedScopeBit = 4;

    public BoundJoinType JoinType { get; } = joinType;

    public int Mode { get; init; }

    public bool LeftAlreadyBound { get; init; }

    public int Source { get; init; }

    public override int ClassNo => BoundClassCode.Apply;

    protected override void BindNode(BoundExpression node, SelectBinder binder, SelectFrame frame)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(frame);
        var left = node.Children[0]!;
        var right = node.Children[1]!;
        if (right.Operator.ClassNo == TableFunctionCallClass)
        {
            throw new NotSupportedException("TransformToTFP");
        }

        var query = binder.QueryState;
        if (query.ViewBlockReason == -1)
        {
            query.ViewBlockReason = ApplyReason;
        }

        frame.State = FromState;
        var saved = query.InnerSide;
        if (Mode == 0 && !LeftAlreadyBound)
        {
            binder.BindOperator(left, frame);
            if (node.Children.Length > 2 && node.Children[2] is { } third)
            {
                binder.BindOperator(third, frame);
            }
        }

        if (frame.NameSpace is { } outerSide)
        {
            JoinBinding.CheckAndMarkDerivedTable(outerSide, binder, this);
        }

        var inner = new SelectFrame(binder.CorrelatedScope(frame, CorrelatedScopeBit)) { State = FromState, HasParent = true };
        if (JoinBinding.IsInnerSide(JoinType, true))
        {
            query.InnerSide = true;
        }

        binder.BindOperator(right, inner);
        query.InnerSide = saved;
        var rightSpace = inner.NameSpace;
        if (rightSpace is not null)
        {
            JoinBinding.CheckAndMarkDerivedTable(rightSpace, binder, this);
        }

        ClearScopes(rightSpace);
        if (Mode != 0)
        {
            return;
        }

        binder.ValidateNamespace(frame.NameSpace);
        binder.ValidateNamespace(rightSpace);
        var leftSpace = frame.NameSpace;
        var joined = binder.JoinSpaces(leftSpace, rightSpace, JoinType);
        DuplicateTableCheck.CheckForDuplicates(leftSpace!, rightSpace!, Source, binder);
        frame.NameSpace = joined;
    }

    private static void ClearScopes(ColumnNameSpace? space)
    {
        if (space is null)
        {
            return;
        }

        var count = space.ColumnCount();
        space.StartColumns();
        for (var index = 0; index < count; index++)
        {
            if (space.NextColumn() is { } column)
            {
                column.Owner = null;
            }
        }
    }
}
