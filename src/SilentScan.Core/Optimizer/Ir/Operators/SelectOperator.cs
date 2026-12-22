namespace SilentScan.Core.Optimizer.Ir.Operators;

public sealed class SelectOperator(object arena, bool filtersGroups, uint lineNumber) : RelationalOperator(arena, lineNumber)
{
    private const int FilterState = 5;

    private const int GroupFilterState = 7;

    private const int GroupFilterReason = 0x15;

    private const byte AbandonBits = 0x18;

    public override int ClassNo => BoundClassCode.Select;

    public bool FiltersGroups { get; } = filtersGroups;

    public bool MarkedUnderJoin { get; set; }

    protected override void BindNode(BoundExpression node, SelectBinder binder, SelectFrame frame)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(frame);
        binder.BindOperator(node.Children[0]!, frame);
        var query = binder.QueryState;
        if (FiltersGroups && query.ViewBlockReason == -1)
        {
            query.ViewBlockReason = GroupFilterReason;
        }

        if ((frame.Byte55 & AbandonBits) != 0)
        {
            return;
        }

        frame.State = FiltersGroups ? GroupFilterState : FilterState;
        var predicate = binder.BindScalar(node.Children[1]!, frame, SelectScalarBinding.NoContext);
        node.Children[1] = predicate;
        binder.CheckGroupingAt(predicate, frame);
    }
}
