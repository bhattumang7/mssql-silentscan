namespace SilentScan.Core.Optimizer.Ir.Operators;

public sealed class QuerySpecificationOperator(object arena, uint lineNumber) : RelationalOperator(arena, lineNumber)
{
    public const int InputSlot = 0;

    public const int SelectListSlot = 1;

    public const int DistinctOrderByError = 145;

    private const int FromState = 1;

    private const int SelectListState = 2;

    private const int ErrorSeverity = 15;

    private const byte TopBit = 1;

    public override int ClassNo => BoundClassCode.QuerySpecification;

    public bool Distinct { get; init; }

    public bool HasTop { get; init; }

    public bool HiddenOrderByItems { get; init; }

    protected override void BindNode(BoundExpression node, SelectBinder binder, SelectFrame frame)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(frame);
        var child = new SelectFrame(frame.Outer) { State = FromState };
        var input = node.Children[InputSlot]!;
        var list = node.Children[SelectListSlot]!;
        binder.BindOperator(input, child);
        child.State = SelectListState;
        if (HasTop)
        {
            child.Byte56 |= TopBit;
        }

        var values = new List<ValueReference>();
        var columns = new ColumnHash(binder.ColumnNames);
        foreach (var element in list.Children)
        {
            var value = binder.BindElement(element!, child);
            values.Add(value);
            columns.Add(value);
        }

        var space = binder.SelectListSpace(columns, values);
        if (HasTop)
        {
            BindTop();
        }

        frame.NameSpace = space;
        if (child.Grouping is { } grouping && !binder.HasErrors)
        {
            TransformAggregateList(input, list);
            TransformGroupByList(grouping);
        }

        var result = new BoundExpression(new ProjectOperator(Arena, BoundClassCode.Project, LineNumber), input, list);
        if (Distinct)
        {
            var query = binder.QueryState;
            if (query.ViewBlockReason == -1)
            {
                query.ViewBlockReason = 0;
            }

            if (HiddenOrderByItems)
            {
                binder.Report(new EngineError(DistinctOrderByError, ErrorSeverity, 1));
                throw new EngineErrorException(DistinctOrderByError);
            }

            result = binder.GenDistinct(result, values);
        }

        node.Replacement = result;
    }

    private static void BindTop() => throw new NotSupportedException(nameof(BindTop));

    private static void TransformAggregateList(BoundExpression input, BoundExpression list)
    {
        var having = input.Operator is SelectOperator { FiltersGroups: true } ? input.Children[1] : null;
        if (HasAggregate(list) || (having is not null && HasAggregate(having)))
        {
            throw new NotSupportedException("TransformAggregateList: aggregate columns of the group by");
        }
    }

    private static bool HasAggregate(BoundExpression expression) =>
        expression.Operator is BoundAggregate || expression.Children.Any(child => child is not null && HasAggregate(child));

    private void TransformGroupByList(BoundExpression grouping) =>
        grouping.Children[1] = new BoundExpression(new ElementListOperator(Arena, LineNumber));
}
