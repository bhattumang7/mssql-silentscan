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
        var child = new SelectFrame(frame.Outer) { State = FromState, HasParent = true };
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
        List<BoundExpression> elements = [.. list.Children.Select(element => element!)];
        for (var index = 0; index < elements.Count; index++)
        {
            if (elements[index].Operator is StarElementOperator star)
            {
                elements.RemoveAt(index);
                elements.InsertRange(index, binder.ExpandStar(star, child));
                index--;
                continue;
            }

            var value = binder.BindElement(elements[index], child);
            values.Add(value);
            columns.Add(value);
        }

        list.Replacement = new BoundExpression(list.Operator, [.. elements]);
        var space = binder.SelectListSpace(columns, values);
        if (HasTop)
        {
            BindTop();
        }

        frame.NameSpace = space;
        if (child.Grouping is { } grouping && !binder.HasErrors)
        {
            TransformGroupByList(grouping);
            if (ReferenceEquals(grouping, child.CreatedGrouping))
            {
                grouping.Children[0] = input;
                input = grouping;
            }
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

    private void TransformGroupByList(BoundExpression grouping) =>
        grouping.Children[1] = new BoundExpression(
            new ElementListOperator(Arena, LineNumber),
            [.. ((GroupByOperator)grouping.Operator).Aggregates]);
}
