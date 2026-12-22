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

    private readonly List<BoundExpression> aggregates = [];

    public IReadOnlyList<BoundExpression> Aggregates => aggregates;

    public BoundExpression MoveAggregate(BoundExpression aggregate)
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        var element = aggregates.Find(item => Matches(item.Children[0]!, aggregate));
        if (element is null)
        {
            var created = new ComputedValueReference(string.Empty, 0, false);
            element = new BoundExpression(new SelectElementOperator(Arena, aggregate.Operator.LineNumber, created), aggregate);
            created.Element = element;
            aggregates.Add(element);
        }

        var value = ((SelectElementOperator)element.Operator).Value;
        var reference = new IdentifierOperator(Arena, BoundOperator.EmptyType, aggregate.Operator.LineNumber, value);
        reference.SetType(element.Children[0]!.Operator.Type);
        reference.Coercibility = element.Children[0]!.Operator.Coercibility;
        return new BoundExpression(reference);
    }

    private static bool Matches(BoundExpression left, BoundExpression right)
    {
        if (left.Operator is IdentifierOperator first)
        {
            return right.Operator is IdentifierOperator second && ReferenceEquals(first.Value, second.Value);
        }

        if (left.Operator.ClassNo != right.Operator.ClassNo)
        {
            return false;
        }

        var same = (left.Operator, right.Operator) switch
        {
            (BoundAggregate one, BoundAggregate other) => one.Kind == other.Kind && one.Distinct == other.Distinct && one.Type == other.Type,
            (BoundConstant one, BoundConstant other) => one.Type == other.Type && one.Value == other.Value,
            _ => throw new NotSupportedException($"FMatchExpr of {left.Operator.GetType().Name}"),
        };
        return same
            && left.Children.Length == right.Children.Length
            && left.Children.Zip(right.Children).All(pair => ReferenceEquals(pair.First, pair.Second)
                || (pair.First is not null && pair.Second is not null && Matches(pair.First, pair.Second)));
    }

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
        column = binder.BindScalar(column, frame, SelectScalarBinding.GroupByListContext);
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
