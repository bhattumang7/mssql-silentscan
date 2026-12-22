namespace SilentScan.Core.Optimizer.Ir.Operators;

public sealed class DmlQueryOperator(object arena, int classNo, uint lineNumber) : RelationalOperator(arena, lineNumber)
{
    private const int QueryState = 9;

    public override int ClassNo { get; } = classNo;

    protected override void BindNode(BoundExpression node, SelectBinder binder, SelectFrame frame)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(frame);
        frame.State = QueryState;
        binder.BindOperator(node.Children[0]!, frame);
        if (((ModificationOperator)node.Children[0]!.Operator).Target?.Remote is not null)
        {
            throw new NotSupportedException("an external target of a data modification statement");
        }
    }
}

public abstract class ModificationOperator(object arena, uint lineNumber) : RelationalOperator(arena, lineNumber)
{
    protected const byte ModifyBit = 0x40;

    public TableBinding? Target { get; protected set; }
}

public sealed class DeleteOperator(object arena, uint lineNumber) : ModificationOperator(arena, lineNumber)
{
    public override int ClassNo => BoundClassCode.Delete;

    protected override void BindNode(BoundExpression node, SelectBinder binder, SelectFrame frame)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(frame);
        frame.Byte55 |= ModifyBit;
        binder.EnterModification(false);
        var targetNode = node.Children[0]!;
        var source = node.Children[1];
        var predicate = node.Children[2];
        var bound = binder.BindFromAndTarget(source, targetNode, frame);
        var target = binder.CopyTarget(bound, frame);
        var tree = bound.Tree;
        if (predicate is not null)
        {
            var filter = binder.BindModificationFilter(predicate, frame);
            tree = new BoundExpression(new SelectOperator(Arena, false, filter.Operator.LineNumber), tree, filter);
        }

        var grouped = binder.AddModificationTop(tree);
        var table = binder.ChooseTargetTable(target.Space, targetNode.Operator.ClassNo == BoundClassCode.ViewAnchor);
        binder.CheckDeletedTable(table);
        var capturesHistory = binder.CapturesHistory(table);
        var readCursor = target.ReadCursorOf(table);
        binder.SetUpTargetTable(table, readCursor, capturesHistory, null, ((GetOperator)targetNode.Operator).Hints);
        binder.FillModificationTop(grouped, readCursor);
        binder.SetTargetTable(table);
        binder.ApplySecurityPolicy();
        SelectBinder.RequireNoHistoryCapture(capturesHistory);
        binder.CheckReadOnlyTarget(table);
        binder.StopAfterStatement();
        Target = table;
        frame.Byte55 = (byte)(frame.Byte55 & ~ModifyBit);
        node.Replacement = new BoundExpression(this, grouped, new BoundExpression(new ConstantListOperator(Arena, LineNumber)));
    }
}

public sealed class UpdateOperator(object arena, uint lineNumber) : ModificationOperator(arena, lineNumber)
{
    private const int AssignedValueState = 4;

    public override int ClassNo => BoundClassCode.Update;

    protected override void BindNode(BoundExpression node, SelectBinder binder, SelectFrame frame)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(frame);
        frame.Byte55 |= ModifyBit;
        binder.EnterModification(false);
        var targetNode = node.Children[0]!;
        BoundExpression[] assignments = [.. node.Children[1]!.Children.Select(child => child!)];
        var source = node.Children[2];
        var predicate = node.Children[3];
        var bound = binder.BindFromAndTarget(source, targetNode, frame);
        var target = binder.CopyTarget(bound, frame);
        var tree = bound.Tree;
        if (predicate is not null)
        {
            var filter = binder.BindModificationFilter(predicate, frame);
            tree = new BoundExpression(new SelectOperator(Arena, false, filter.Operator.LineNumber), tree, filter);
        }

        var grouped = binder.AddModificationTop(tree);
        var columns = binder.BindAssignedColumns(assignments, target);
        var table = binder.ResolveAssignedTable(columns, targetNode.Operator.ClassNo == BoundClassCode.ViewAnchor);
        binder.CheckUpdatedTable(table);
        binder.SetTargetTable(table);
        var capturesHistory = binder.CapturesHistory(table);
        var readCursor = target.ReadCursorOf(table);
        binder.SetUpTargetTable(table, readCursor, capturesHistory, tree, ((GetOperator)targetNode.Operator).Hints);
        binder.FillModificationTop(grouped, readCursor);
        frame.State = AssignedValueState;
        var projected = binder.BindAssignedValues(assignments, columns, grouped, frame);
        binder.ProcessTargetColumns(projected, columns, table);
        binder.ApplySecurityPolicy();
        binder.CheckAssignedCount(columns.Count);
        SelectBinder.RequireNoHistoryCapture(capturesHistory);
        binder.RequireNoGeneratedColumnMaintenance(table);
        Target = table;
        frame.Byte55 = (byte)(frame.Byte55 & ~ModifyBit);
        node.Replacement = new BoundExpression(
            this,
            projected,
            new BoundExpression(new ConstantListOperator(Arena, LineNumber)),
            new BoundExpression(new ExpressionListOperator(Arena, LineNumber)));
    }
}
