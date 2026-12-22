namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class BindSession
{
    private const int FirstEstimationFoldableId = 0x8a;

    private const int SecondEstimationFoldableId = 0xbe;

    private const int ThirdEstimationFoldableId = 0x150;

    public bool AllowsExternalEvaluation(BoundExpression expr)
    {
        ArgumentNullException.ThrowIfNull(expr);
        return expr.Operator switch
        {
            ConvertOperator or ArithmeticOperator or BoundComparison or BoundLogical or BoundIntrinsic => true,
            ConstantOperator or IdentifierOperator or BoundCase or BoundCollate or BoundAggregate => false,
            _ => throw Unsupported(nameof(AllowsExternalEvaluation)),
        };
    }

    public bool EvaluatesWhenNotEvaluable(BoundExpression expr)
    {
        ArgumentNullException.ThrowIfNull(expr);
        return expr.Operator is BoundIntrinsic
        {
            Entry.Id: FirstEstimationFoldableId or SecondEstimationFoldableId or ThirdEstimationFoldableId,
        };
    }

    public CompiledFold CompileFold(BoundExpression expr) =>
        ConstantEvaluator.Evaluate(expr) is null ? throw Unsupported(nameof(CompileFold)) : new CompiledFold(null, true);

    public EvaluatedFold EvaluateFold(BoundExpression expr, bool alternateLargeValueStore)
    {
        var result = ConstantEvaluator.Evaluate(expr) ?? throw Unsupported(nameof(EvaluateFold));
        return result.Error is { } error ? new EvaluatedFold(error, 0, null) : new EvaluatedFold(null, 0, result.Value);
    }

    public BoundExpression GenerateConstant(object? value, TypeInfo type) =>
        value is RuleConstant constant
            ? new BoundExpression(new BoundConstant(this, type, constant, 0) { TypeDerived = true })
            : throw Unsupported(nameof(GenerateConstant));

    public BoundExpression FoldOtherOperator(BoundExpression expr, QueryBindState query)
    {
        ArgumentNullException.ThrowIfNull(expr);
        if (expr.Operator is not (BoundComparison or BoundLogical))
        {
            return ConstantFold.Fold(expr.Operator, expr, query, this);
        }

        var derivation = new ScalarDerivation(this);
        var folded = derivation.FoldScalar(expr);
        derivation.ConsumeValue(folded);
        return derivation.NotEvaluated is { } missing ? throw new NotSupportedException(missing) : folded;
    }

    public bool IsEqualForConversion(TypeInfo child, TypeInfo target) => TypeInfoEquality.IsEqual(child, target, true);

    public BoundExpression TransformPlainConvert(BoundExpression expr)
    {
        ArgumentNullException.ThrowIfNull(expr);
        var convert = (ConvertOperator)expr.Operator;
        var child = expr.Children[0]!;
        var node = new ConvertNode(
            convert.Type,
            child.Operator.Type,
            (uint)expr.Children.Length,
            child.Operator is IdentifierOperator,
            convert.Option45);
        var transform = ConvertNodeTransform.Decide(node, this);
        if (transform.MarksQueryUdt || transform.Kind == ConvertTransformKind.UdtFunction)
        {
            throw Unsupported(nameof(TransformPlainConvert));
        }

        if (transform.Kind != ConvertTransformKind.Dropped)
        {
            return expr;
        }

        if (transform.ChildTakesCoercibility)
        {
            child.Operator.Coercibility = convert.Coercibility;
        }

        return child;
    }
}
