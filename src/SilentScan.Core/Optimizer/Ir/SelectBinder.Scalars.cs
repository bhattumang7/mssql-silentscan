namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class SelectBinder
{
    internal BoundExpression BindScalar(BoundExpression expression, SelectFrame frame, int context) =>
        new SelectScalarBinding(this, frame, context).Bind(expression, new ScalarBindScope());

    internal uint PropertyFlags => derivation.Query.PropertyFlags;

    internal BoundExpression Reduce(BoundExpression expression) => derivation.Reduce(expression);

    internal void DeriveType(BoundExpression expression, bool raise)
    {
        if (expression.Operator.TypeDerived)
        {
            return;
        }

        if (!expression.Operator.DeriveType(expression, derivation, raise) && !HasErrors)
        {
            throw new NotSupportedException("type derivation failed without an error");
        }
    }
}
