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

    private bool negate;

    protected override BoundExpression PrepareBind(BoundExpression expression, ScalarBindScope scope) => expression;

    protected override BoundExpression BindChild(BoundExpression expression, int index, BoundExpression child, ScalarBindScope scope)
    {
        var saved = current;
        var savedNegate = negate;
        negate = expression.Operator is BoundLogical logical && (logical.Kind == BoundLogical.NotKind ? !savedNegate : savedNegate);
        if (expression.Operator is BoundAggregate)
        {
            current = AggregateContext;
        }

        var bound = Bind(child, scope);
        current = saved;
        negate = savedNegate;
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
    }

    protected override void BindSelf(BoundExpression expression, ScalarBindScope scope)
    {
        switch (expression.Operator)
        {
            case IdentifierOperator { Value: MultiPartValueReference name } identifier:
                binder.BindIdentifier(identifier, name, frame);
                break;
            case BoundIntrinsic intrinsic:
                binder.BindBuiltinSelf(expression, intrinsic);
                break;
        }
    }

    protected override bool HasErrors() => binder.HasErrors;

    protected override void DeriveType(BoundExpression expression, ScalarBindScope scope, bool raise) =>
        binder.DeriveType(expression, raise);

    protected override BoundExpression CompleteBind(BoundExpression expression, ScalarBindScope scope)
    {
        switch (expression.Operator)
        {
            case BoundComparison comparison when negate:
                comparison.Negate();
                return expression;
            case BoundLogical logical:
                return TransformLogical(expression, logical);
            case BoundIntrinsic intrinsic:
                return binder.TransformBuiltin(expression, intrinsic);
            case BoundConvert convert:
                return SelectBinder.TransformConversion(expression, convert);
            case BoundCase or IdentifierOperator when expression.Operator.Type.Xvt == XmlCode:
                throw new NotSupportedException("transform of an xml result");
            case not BoundAggregate:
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

    private BoundExpression TransformLogical(BoundExpression expression, BoundLogical logical)
    {
        if (logical.Kind == BoundLogical.NotKind)
        {
            return expression.Children[0]!;
        }

        if (negate)
        {
            logical.Negate();
        }

        bool Nested(BoundExpression? child) => child?.Operator is BoundLogical inner && inner.Kind == logical.Kind;
        return expression.Children.Any(Nested)
            ? new BoundExpression(logical, [.. expression.Children.SelectMany(child => Nested(child) ? child!.Children : [child])])
            : expression;
    }

    protected override BoundExpression NullExpression() => throw new NotSupportedException("untyped NULL expression");

    protected override BoundExpression? LookupGroupingColumn(object groupingScope, BoundExpression expression) =>
        throw new NotSupportedException("LookupGroupingExpr");

    protected override bool InTypeDeduction() => false;

    protected override BoundExpression Fold(BoundExpression expression) => binder.Reduce(expression);

    protected override void PostBind(BoundExpression expression, ScalarBindScope scope)
    {
    }
}
