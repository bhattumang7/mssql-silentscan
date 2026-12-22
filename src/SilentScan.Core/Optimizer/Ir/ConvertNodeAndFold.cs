namespace SilentScan.Core.Optimizer.Ir;

public interface IConvertAndFoldEnvironment : IConvertBindEnvironment, IConvertDispatchEnvironment, IConvertFoldEnvironment
{
    BoundExpression FoldOtherOperator(BoundExpression expr, QueryBindState query);
}

public static class ConvertNodeAndFold
{
    public static BoundExpression Generate(ConvertRequest request, QueryBindState query, IConvertAndFoldEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var generated = ConvertNodeBinding.Generate(request, environment);
        var transformed = ConvertNodeDispatch.Transform(generated, query, 0, environment);
        return transformed.Operator is ConvertOperator convert
            ? ConvertNodeFold.Fold(convert, transformed, query, environment)
            : environment.FoldOtherOperator(transformed, query);
    }
}
