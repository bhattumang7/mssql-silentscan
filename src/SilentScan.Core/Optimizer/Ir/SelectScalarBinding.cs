using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir;

public sealed class SelectScalarBinding(SelectBinder binder, SelectFrame frame, int context) : ScalarTreeBinding
{
    public const int NoContext = 0;

    public const int AggregateContext = 0x5a;

    public const int GroupByListContext = 0xd3;

    private const byte XmlCode = 0xf1;

    private const byte JsonCode = 0xf4;

    private int current = context;

    protected override BoundExpression PrepareBind(BoundExpression expression, ScalarBindScope scope) => expression;

    protected override BoundExpression BindChild(BoundExpression expression, int index, BoundExpression child, ScalarBindScope scope)
    {
        var saved = current;
        if (expression.Operator is BoundAggregate)
        {
            current = AggregateContext;
        }

        var bound = Bind(child, scope);
        current = saved;
        return bound;
    }

    protected override bool ChildNeedsXmlFinalize(BoundExpression expression, int index, BoundExpression child) =>
        child.Operator.Type.Xvt == XmlCode ? throw new NotSupportedException("FinalizeXmlScalarExpr") : false;

    protected override BoundExpression FinalizeXml(BoundExpression child, ScalarBindScope scope) =>
        throw new NotSupportedException("FinalizeXmlScalarExpr");

    protected override object? SimpleColumnOf(BoundExpression child) => ProjectElementBinding.SimpleColumn(child);

    protected override int SequenceKindOf(object column) => throw new NotSupportedException("graph sequence column");

    protected override BoundExpression GraphInternalColumn(object column) => throw new NotSupportedException("graph internal column");

    protected override void MarkSequenceColumn(object column, bool parameterSequence)
    {
        if (parameterSequence)
        {
            throw new NotSupportedException("parameter sequence column");
        }
    }

    protected override void BindSelf(BoundExpression expression, ScalarBindScope scope)
    {
        if (expression.Operator is IdentifierOperator { Value: MultiPartValueReference name } identifier)
        {
            binder.BindIdentifier(identifier, name, frame);
        }
    }

    protected override bool HasErrors() => binder.HasErrors;

    protected override void DeriveType(BoundExpression expression, ScalarBindScope scope, bool raise) =>
        binder.DeriveType(expression, raise);

    protected override BoundExpression CompleteBind(BoundExpression expression, ScalarBindScope scope)
    {
        if (expression.Operator is not BoundAggregate)
        {
            return expression;
        }

        if (!AggregateValidation.Validate(frame.State, current, expression.Operator.LineNumber, binder))
        {
            return expression;
        }

        var type = expression.Operator.Type.Xvt;
        if (type is XmlCode or JsonCode)
        {
            throw new NotSupportedException("aggregate of an xml or json result");
        }

        var grouping = binder.SetGrouped(frame, expression.Operator.LineNumber);
        return ((GroupByOperator)grouping.Operator).MoveAggregate(expression);
    }

    protected override BoundExpression NullExpression() => throw new NotSupportedException("untyped NULL expression");

    protected override BoundExpression? LookupGroupingColumn(object groupingScope, BoundExpression expression) =>
        throw new NotSupportedException("LookupGroupingExpr");

    protected override bool InTypeDeduction() => false;

    protected override BoundExpression Fold(BoundExpression expression)
    {
        if (expression.Children.Length > 0 && expression.Operator is not BoundAggregate
            && expression.Children.All(child => child?.Operator is BoundConstant))
        {
            throw new NotSupportedException("constant folding");
        }

        return expression;
    }

    protected override void PostBind(BoundExpression expression, ScalarBindScope scope)
    {
    }
}
