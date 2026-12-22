using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Ir.Operators;

public static class JoinBinding
{
    private const byte ConstantCoercibility = 1;

    private const int InnerHintReason = 0xc;

    private const int OuterJoinReason = 0xd;

    public const int NoHint = 7;

    public static void BindSelf(
        BoundExpression join,
        JoinFacts facts,
        SelectBinder binder,
        SelectFrame frame,
        ColumnNameSpace? left,
        ColumnNameSpace? right)
    {
        ArgumentNullException.ThrowIfNull(join);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(frame);
        join.Children[2] ??= True(binder.Arena);
        binder.ValidateNamespace(left);
        binder.ValidateNamespace(right);
        var joined = binder.JoinSpaces(left, right, facts.JoinType);
        DuplicateTableCheck.CheckForDuplicates(left!, right!, facts.Source, binder);
        frame.NameSpace = joined;
        var type = facts.JoinType;
        if ((type == BoundJoinType.LeftOuter && !facts.PreservesNothing)
            || type is BoundJoinType.RightOuter or BoundJoinType.FullOuter)
        {
            binder.QueryState.NullExtendingJoin = true;
        }

        int? reason = type switch
        {
            BoundJoinType.Inner => facts.Hint != NoHint ? InnerHintReason : null,
            BoundJoinType.TargetSource => null,
            _ => OuterJoinReason,
        };
        if (reason is { } code && binder.QueryState.ViewBlockReason == -1)
        {
            binder.QueryState.ViewBlockReason = code;
        }
    }

    public static bool IsInnerSide(BoundJoinType type, bool secondInput) => type switch
    {
        BoundJoinType.LeftOuter => secondInput,
        BoundJoinType.RightOuter => !secondInput,
        BoundJoinType.FullOuter => true,
        _ => false,
    };

    public static void MarkJoinInput(BoundExpression? input)
    {
        var node = input;
        while (node is not null
            && (node.Operator.ClassNo == BoundClassCode.Project || node.Operator is ApplyOperator { Mode: not 0 }))
        {
            node = node.Children[0];
        }

        if (node?.Operator is SelectOperator selection)
        {
            selection.MarkedUnderJoin = true;
        }
    }

    public static void CheckAndMarkDerivedTable(ColumnNameSpace space, SelectBinder binder, BoundOperator join)
    {
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(join);
        if (binder.MatchWithJoinChecked
            && space is BoundDerivedTableNameSpace derived
            && binder.QueryState.ClassNo != BoundClassCode.MergeQuery
            && join is not JoinOperator { ClassNo: BoundClassCode.LeftOuterJoin, Byte38: not 0 })
        {
            derived.UnderJoin = true;
        }
    }

    private static BoundExpression True(object arena)
    {
        var type = SqlTypeInfo.ToOperandType(new SqlType(SqlTypeCategory.Bit), null, false)
            ?? throw new InvalidOperationException("bit has no type");
        return new BoundExpression(new BoundConstant(arena, type, new RuleConstant(false, false, 1), ConstantCoercibility));
    }
}

public sealed record JoinFacts(BoundJoinType JoinType)
{
    public int Source { get; init; }

    public int Hint { get; init; } = JoinBinding.NoHint;

    public bool PreservesNothing { get; init; }
}
