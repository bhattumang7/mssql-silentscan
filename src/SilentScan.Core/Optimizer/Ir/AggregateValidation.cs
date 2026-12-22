namespace SilentScan.Core.Optimizer.Ir;

public static class AggregateValidation
{
    public const int NestedAggregate = 130;

    public const int AggregateInGroupByList = 144;

    public const int AggregateInWhere = 147;

    public const int AggregateInJoinPredicate = 1015;

    private const int ErrorSeverity = 15;

    private const int SelectState = 2;

    private const int WhereState = 5;

    private const int GroupByState = 6;

    private const int HavingState = 7;

    private const int OrderState = 8;

    private const int QueryState = 9;

    private const int JoinPredicateState = 0xb;

    public static bool Validate(int state, int context, uint line, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        var number = context switch
        {
            SelectScalarBinding.AggregateContext => NestedAggregate,
            SelectScalarBinding.GroupByListContext => AggregateInGroupByList,
            _ => state switch
            {
                SelectState or GroupByState or HavingState or OrderState or QueryState => 0,
                WhereState => AggregateInWhere,
                JoinPredicateState => AggregateInJoinPredicate,
                _ => throw new NotSupportedException($"FValidateAggregate in state {state}"),
            },
        };
        if (number == 0)
        {
            return true;
        }

        errors.Report(new EngineError(number, ErrorSeverity, 1) { Line = line });
        return false;
    }
}
