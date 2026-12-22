namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct ComparisonDeductionSettings(bool StatementRestrictsComparisons, bool CompilingTableConstraints, bool CompilingComputedColumns);

public readonly record struct ComparisonDeductionFacts(int Kind, TypeInfo ResultType, EnclaveOperand Left, EnclaveOperand Right, ComparisonDeductionSettings Settings);

public interface IEnclaveQueryMarks<in TExpr>
{
    void RequireEnclaveQuery();

    void RegisterForEnclave(TExpr expression);
}

public static class ComparisonEncryptionDeduction
{
    public static void Deduce<TExpr, TReference>(
        EncryptionClassRegistry<TExpr, TReference> registry,
        TExpr expression,
        TExpr left,
        TExpr right,
        ComparisonDeductionFacts facts,
        IEnclaveQueryMarks<TExpr> marks,
        Func<int, int> codePageOfCollation)
        where TExpr : class
        where TReference : class
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(marks);
        ArgumentNullException.ThrowIfNull(codePageOfCollation);
        registry.DeduceChildren(expression);
        var unified = registry.Unify(left, right);
        var settings = facts.Settings;
        var restricted = settings.StatementRestrictsComparisons || settings.CompilingTableConstraints || settings.CompilingComputedColumns;
        var strongest = EncryptionDeduction.ForCompare(
            facts.Kind,
            facts.Left.IsNullConstant,
            facts.Right.IsNullConstant,
            restricted,
            registry.SecureEnclaveRulesEnabled && registry.RichQueriesEnabled);
        registry.Register(unified, strongest);
        var evaluation = new EnclaveExpression(ScalarClassNo.Comparison, facts.Kind, 0, facts.ResultType, [facts.Left, facts.Right]);
        var replacement = new EnclaveOverride(facts.Kind, facts.Left.Type, facts.Right.Type);
        if (EnclaveEvaluation.Required(evaluation, true, false, replacement, codePageOfCollation))
        {
            marks.RequireEnclaveQuery();
            marks.RegisterForEnclave(left);
            marks.RegisterForEnclave(right);
        }

        if (EnclaveEvaluation.CompareRequired(facts.Left.Type) || EnclaveEvaluation.CompareRequired(facts.Right.Type))
        {
            marks.RequireEnclaveQuery();
        }

        registry.Register(expression, EncryptionMetadata.Plaintext);
    }
}
