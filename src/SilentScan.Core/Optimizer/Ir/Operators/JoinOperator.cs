namespace SilentScan.Core.Optimizer.Ir.Operators;

public enum BoundJoinType
{
    Inner = 1,
    TargetSource = 3,
    LeftOuter = 6,
    RightOuter = 7,
    FullOuter = 8,
}

public sealed class JoinOperator(object arena, BoundJoinType joinType, uint lineNumber) : RelationalOperator(arena, lineNumber)
{
    private const int FromState = 1;

    private const int PredicateState = 0xb;

    private const int ForcedOrderReason = 0xb;

    private const int MatchSource = 1;

    private const byte AbandonBits = 0x18;

    private const byte HintedPredicateBit = 0x20;

    public BoundJoinType JoinType { get; } = joinType;

    public int Source { get; init; }

    public bool OrderForced { get; init; }

    public byte Byte38 { get; init; }

    public override int ClassNo => JoinType switch
    {
        BoundJoinType.LeftOuter => BoundClassCode.LeftOuterJoin,
        BoundJoinType.RightOuter => BoundClassCode.RightOuterJoin,
        BoundJoinType.FullOuter => BoundClassCode.FullOuterJoin,
        _ => BoundClassCode.Join,
    };

    protected override void BindNode(BoundExpression node, SelectBinder binder, SelectFrame frame)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(frame);
        var query = binder.QueryState;
        if (OrderForced)
        {
            query.ViewBlockReason = query.ViewBlockReason == -1 ? ForcedOrderReason : query.ViewBlockReason;
            query.SchemaBlockReason = query.SchemaBlockReason == -1 ? ForcedOrderReason : query.SchemaBlockReason;
        }

        frame.State = FromState;
        var saved = query.InnerSide;
        if (JoinBinding.IsInnerSide(JoinType, false))
        {
            query.InnerSide = true;
        }

        binder.BindOperator(node.Children[0]!, frame);
        if ((frame.Byte55 & AbandonBits) != 0)
        {
            return;
        }

        query.InnerSide = saved;
        var left = Side(binder, frame, node.Operator);
        frame.NameSpace = null;
        frame.State = FromState;
        if (JoinBinding.IsInnerSide(JoinType, true))
        {
            query.InnerSide = true;
        }

        binder.BindOperator(node.Children[1]!, frame);
        query.InnerSide = saved;
        var right = Side(binder, frame, node.Operator);
        JoinBinding.BindSelf(node, new JoinFacts(JoinType) { Source = Source }, binder, frame, left, right);
        var before = frame.Byte54;
        frame.State = PredicateState;
        if (Source == MatchSource)
        {
            throw new NotSupportedException("AllowNodeTablesBelowJoinsInMatch");
        }

        var predicate = binder.BindScalar(node.Children[2]!, frame, SelectScalarBinding.NoContext);
        node.Children[2] = predicate;
        binder.CheckGroupingAt(predicate, frame);
        frame.Byte54 = (byte)((frame.Byte54 & ~HintedPredicateBit) | (before & HintedPredicateBit));
    }

    private static ColumnNameSpace? Side(SelectBinder binder, SelectFrame frame, BoundOperator join)
    {
        var space = frame.NameSpace;
        if (space is null)
        {
            binder.ValidateNamespace(space);
        }
        else
        {
            JoinBinding.CheckAndMarkDerivedTable(space, binder, join);
        }

        return space;
    }
}
