namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct ConvertDeductionSettings(bool StatementKeepsSidesApart, bool SessionKeepsSidesApart);

public static class ConvertEncryptionDeduction
{
    public static void Deduce<TExpr, TReference>(
        EncryptionClassRegistry<TExpr, TReference> registry,
        TExpr expression,
        TExpr child,
        TypeInfo childType,
        TypeInfo targetType,
        ConvertDeductionSettings settings,
        Func<int, int> codePageOfCollation)
        where TExpr : class
        where TReference : class
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(codePageOfCollation);
        registry.DeduceChildren(expression);
        var registered = registry.Register(expression, EncryptionMetadata.Randomized);
        var changesEncryption = EncryptionTypeChange.Check(childType, targetType, codePageOfCollation, out _);
        if (changesEncryption && (settings.StatementKeepsSidesApart || settings.SessionKeepsSidesApart))
        {
            return;
        }

        registry.Unify(registered, child);
    }
}
