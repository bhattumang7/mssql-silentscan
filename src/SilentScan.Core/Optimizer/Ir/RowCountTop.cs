namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct SetOptionState(
    uint SessionMask,
    uint SessionValues,
    long RowCountLimit,
    bool HasStatementOverride,
    uint DatabaseValues,
    int CompatibilityLevel);

public interface IRowCountTopEnvironment
{
    SetOptionState Options { get; }

    IReadOnlyList<object> CopySortColumns(IReadOnlyList<object> sortColumns, object arena);

    BoundExpression BuildBigIntZero(object arena);
}

public sealed class RowCountTopOperator : BoundOperator
{
    public const int TopClassNo = 0xd2;

    private const byte ConstructedArgumentFlags = 4;

    public RowCountTopOperator(object arena, IReadOnlyList<object>? sortColumns)
        : base(arena, EmptyType, 0, 0) => SortColumns = sortColumns;

    public override int ClassNo => TopClassNo;

    public IReadOnlyList<object>? SortColumns { get; }

    public byte ArgumentFlags { get; } = ConstructedArgumentFlags;

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment) =>
        throw new NotSupportedException();

    public override void AfterCopy(BoundExpression node) => throw new NotSupportedException();
}

public readonly record struct RowCountTopResult(BoundExpression Expression, BoundExpression? Added);

public static class RowCountTop
{
    private const uint RowCountOption = 0x80000;

    private const int FirstLevelWithoutRowCountTop = 110;

    private const byte BlockingOptionBit = 0x10;

    private const byte BlockingContextBit = 1;

    private const uint BlockingHintBit = 0x200;

    private const int ConstantTableClassNo = 0xd1;

    public static bool EnabledByOptions(SetOptionState state)
    {
        var values = state.SessionValues;
        if ((state.SessionMask & RowCountOption) == 0 && state.HasStatementOverride)
        {
            values = (state.SessionValues & state.SessionMask) | (~state.SessionMask & state.DatabaseValues);
        }

        if ((values & RowCountOption) != 0 && state.RowCountLimit <= 0)
        {
            return true;
        }

        return state.CompatibilityLevel < FirstLevelWithoutRowCountTop;
    }

    public static bool Needed(QueryOperatorState query, BoundExpression input, SetOptionState options)
    {
        var needed = EnabledByOptions(options)
            && (query.OptionByte & BlockingOptionBit) == 0
            && (query.ContextByte & BlockingContextBit) == 0
            && (query.HintWord is not { } hint || (hint & BlockingHintBit) == 0)
            && !query.PersistColumn
            && !query.Repartitioning
            && !query.HasLinkedObject
            && !query.HasContextLinkedObject;
        return input.Operator.ClassNo != ConstantTableClassNo && needed;
    }

    public static RowCountTopResult AddIfNeeded(
        QueryOperatorState query,
        BoundExpression input,
        IReadOnlyList<object>? sortColumns,
        IRowCountTopEnvironment environment)
    {
        if (!Needed(query, input, environment.Options))
        {
            return new RowCountTopResult(input, null);
        }

        var arena = query.Arena;
        var copied = sortColumns is null ? null : environment.CopySortColumns(sortColumns, arena);
        var top = new RowCountTopOperator(arena, copied);
        var count = environment.BuildBigIntZero(arena);
        var added = new BoundExpression(top, input, count, null);
        return new RowCountTopResult(added, added);
    }
}
