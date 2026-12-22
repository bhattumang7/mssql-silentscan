namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class ScalarDerivation
{
    private const int WrongArgumentCount = 174;

    private const int InvalidOperandType = 8117;

    private const int CollationConflictInClause = 446;

    private const int NotSupportedInNativeModule = 12334;

    private const int UserTypeNotComparable = 6210;

    private const int FirstWindowOnlyKind = 44;

    private const int LastWindowOnlyKind = 47;

    private const int LastKindRefusingNull = 0x17;

    private const int KindsRefusingNull = 0xa14000;

    private const ushort StatisticsLength = 8;

    public bool DeriveAggregate(BoundExpression node, BoundAggregate aggregate, bool raise)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(aggregate);
        if (LeaveUnknown(node))
        {
            return true;
        }

        var kind = aggregate.Kind;
        if (kind is AggregateKinds.StatisticsBuild or AggregateKinds.StreamingStatisticsBuild)
        {
            var statistics = TypeInfoConstruction.Create(TdsTypeCode.VarBinary, false) with { Length = StatisticsLength };
            return Settle(aggregate, statistics, 0);
        }

        var expected = kind is AggregateKinds.ApproximatePercentileContinuous or AggregateKinds.ApproximatePercentileDiscrete ? 3 : 1;
        if (node.Children.Length < 1)
        {
            if (raise)
            {
                _session.Report(new EngineError(WrongArgumentCount, 15, 1));
            }

            return false;
        }

        var argument = node.Children[0]!.Operator.Type;
        var approximate = kind is >= FirstWindowOnlyKind and <= LastWindowOnlyKind && Settings.ApproximateDistinctChecksComparability;
        if ((aggregate.Distinct || approximate) && !IsComparable(argument))
        {
            if (raise)
            {
                var character = ClauseExpressionCheck.IsSortedByCollation(argument);
                _session.Report(character
                    ? new EngineError(CollationConflictInClause, 16, 11)
                    : new EngineError(InvalidOperandType, 16, 2));
            }

            return false;
        }

        if (argument.Xvt == UntypedCode && kind <= LastKindRefusingNull && (KindsRefusingNull & (1 << kind)) != 0)
        {
            if (raise)
            {
                _session.Report(new EngineError(InvalidOperandType, 16, 3, "NULL"));
            }

            return false;
        }

        if (argument.Xvt == TdsTypeCode.UserDefined && DeriveUserTypeAggregate(aggregate, argument, (byte)expected) is { } settled)
        {
            return settled;
        }

        if (kind is AggregateKinds.Min or AggregateKinds.Max && Settings.NativelyCompiledModule && IsOutOfRowOrdinal(argument.Ordinal ?? 0))
        {
            _session.Report(new EngineError(NotSupportedInNativeModule, 16, 0x6c));
        }

        var (first, count) = AggregateKinds.RulesOf(kind, expected);
        var derived = DeriveByRules(node, kind, first, count, raise);
        if (derived && aggregate.Grouped && ReturnsJsonValue(node, aggregate))
        {
            aggregate.SetType(TypeInfoConstruction.Init(TdsTypeCode.Json) with { Flags = aggregate.Type.Flags });
        }

        return derived;
    }

    private static bool ReturnsJsonValue(BoundExpression node, BoundAggregate aggregate)
    {
        var value = aggregate.Kind switch
        {
            AggregateKinds.JsonArrayAggregate => 0,
            AggregateKinds.JsonObjectAggregate => 1,
            _ => -1,
        };
        return value >= 0 && (aggregate.ReturnsJson || node.Children[value]!.Operator.Type.Xvt == TdsTypeCode.Json);
    }

    private bool? DeriveUserTypeAggregate(BoundAggregate aggregate, TypeInfo argument, byte label)
    {
        var sameType = argument with { Flags = (byte)(argument.Flags & ~NotNullFlag) };
        switch (aggregate.Kind)
        {
            case AggregateKinds.Min or AggregateKinds.Max:
                if (IsComparable(argument))
                {
                    return Settle(aggregate, sameType, label);
                }

                _session.Report(new EngineError(UserTypeNotComparable, 16, 1));
                break;
            case AggregateKinds.Count:
                return Settle(aggregate, TypeInfoConstruction.Create(TdsTypeCode.SqlInt, true), label);
            case >= AggregateKinds.LastValue and <= 17:
                return Settle(aggregate, sameType, label);
            case AggregateKinds.CountBig:
                return Settle(aggregate, TypeInfoConstruction.Create(TdsTypeCode.BigInt, true), label);
        }

        aggregate.Coercibility = 0;
        return null;
    }

    private static bool Settle(BoundOperator op, TypeInfo type, byte coercibility)
    {
        op.SetType(type);
        op.Coercibility = coercibility;
        op.TypeDerived = true;
        return true;
    }

    private bool IsComparable(TypeInfo type) =>
        ComparableTypes.IsComparable(type, Settings.ComparesVectorsUnderInternalSecurity, _ => true);

    private static bool IsOutOfRowOrdinal(int ordinal) => ordinal is >= 12 and <= 17 or >= 22 and <= 24 or 26 or 27 or 29 or 30;
}
