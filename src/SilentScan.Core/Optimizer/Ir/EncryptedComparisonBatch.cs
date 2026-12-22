namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct EncryptedComparison(TypeInfo Column, TypeInfo Variable, int Kind, bool CompareToNull);

public readonly record struct BatchError(int Statement, int Number);

public static class EncryptedComparisonBatch
{
    public const int IncompatibleOperatorTypes = 402;

    public static IReadOnlyList<BatchError> Check(IReadOnlyList<IReadOnlyList<EncryptedComparison>> statements, IComparisonEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(statements);
        for (var index = 0; index < statements.Count; index++)
        {
            foreach (var comparison in statements[index])
            {
                var error = Deduce(comparison);
                if (error != 0)
                {
                    return [new BatchError(index, error)];
                }
            }
        }

        var errors = new List<BatchError>();
        for (var index = 0; index < statements.Count; index++)
        {
            foreach (var comparison in statements[index])
            {
                var check = ComparisonOperandCheck.CheckEncryptedPair(comparison.Column, TypedLikeColumn(comparison), true, environment);
                if (check.Outcome == ComparisonCheckOutcome.IncompatibleTypes)
                {
                    errors.Add(new BatchError(index, IncompatibleOperatorTypes));
                    break;
                }
            }
        }

        return errors;
    }

    public static int Deduce(EncryptedComparison comparison)
    {
        var column = EncryptionMetadata.FromType(comparison.Column);
        var variable = EncryptionSupport.DescriptorOfVariable(EncryptionSupport.ForDeclaredVariable(comparison.Variable, false, false));
        var strongest = EncryptionDeduction.ForCompare(comparison.Kind, false, comparison.CompareToNull, false, true);
        return EncryptionDeduction.CompareOperands(column, variable, strongest);
    }

    public static TypeInfo TypedLikeColumn(EncryptedComparison comparison) =>
        comparison.Column with
        {
            UnencryptedXvt = comparison.Variable.Xvt,
            EncryptionWord1C = comparison.Variable.Length,
            EncryptionByte1E = comparison.Variable.Precision,
            EncryptionByte1F = comparison.Variable.Scale,
            CollationWord = comparison.Variable.CollationWord,
        };
}
