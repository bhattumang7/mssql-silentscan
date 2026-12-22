namespace SilentScan.Core.Optimizer.Ir;

public static class ConstantEncryptionDeduction
{
    public static TExpr Deduce<TExpr, TReference>(EncryptionClassRegistry<TExpr, TReference> registry, TExpr expression, bool isNull)
        where TExpr : class
        where TReference : class
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(expression);
        return registry.Register(expression, isNull ? EncryptionMetadata.Randomized : EncryptionMetadata.Plaintext);
    }
}
