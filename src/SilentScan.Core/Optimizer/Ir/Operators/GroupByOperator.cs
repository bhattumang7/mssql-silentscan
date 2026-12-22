namespace SilentScan.Core.Optimizer.Ir.Operators;

public sealed class GroupByOperator(object arena, int classNo, uint lineNumber) : RelationalOperator(arena, lineNumber)
{
    public const int NoColumnError = 164;

    private const int GroupByState = 6;

    private const int ErrorSeverity = 15;

    private const byte AbandonBits = 0x18;

    private const byte XmlNodeCode = 0xf2;

    public override int ClassNo { get; } = classNo;

    public IList<ValueReference> Grouping { get; } = [];

    protected override void BindNode(BoundExpression node, SelectBinder binder, SelectFrame frame)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(frame);
        binder.QueryState.UsesAggregates = true;
        binder.BindOperator(node.Children[0]!, frame);
        if ((frame.Byte55 & AbandonBits) != 0)
        {
            return;
        }

        BindSelf(node, binder, frame);
    }

    private void BindSelf(BoundExpression node, SelectBinder binder, SelectFrame frame)
    {
        frame.State = GroupByState;
        frame.Grouping = node;
        foreach (var column in node.Children[1]!.Children)
        {
            BindGroupingColumn(column!, binder, frame);
        }
    }

    private void BindGroupingColumn(BoundExpression column, SelectBinder binder, SelectFrame frame)
    {
        binder.BindScalar(column, frame, true);
        if (binder.HasErrors)
        {
            return;
        }

        if (!ReferencesColumn(column))
        {
            binder.Report(new EngineError(NoColumnError, ErrorSeverity, 1) { Line = column.Operator.LineNumber });
            return;
        }

        var reference = ProjectElementBinding.SimpleColumn(column)
            ?? throw new NotSupportedException("IFind of a grouping expression");
        if (Grouping.Any(item => ReferenceEquals(ProjectElementBinding.SimpleColumn(((ComputedValueReference)item).Element!.Children[0]!), reference)))
        {
            return;
        }

        var value = new ComputedValueReference(reference.Name, reference.CollationWord, false);
        value.Element = new BoundExpression(new SelectElementOperator(Arena, column.Operator.LineNumber, value), column);
        Grouping.Add(value);
        var type = column.Operator.Type;
        TypeComparabilityCheck.Check(type, column.Operator.Coercibility, reference.Name, column.Operator.LineNumber, binder);
        if (type.Xvt == XmlNodeCode)
        {
            throw new NotSupportedException("ThrowInvalidXMLNodeUsage");
        }
    }

    private static bool ReferencesColumn(BoundExpression expression) =>
        expression.Operator is IdentifierOperator { Value.Kind: not ValueReferenceKind.Variable }
        || expression.Children.Any(child => child is not null && ReferencesColumn(child));
}
