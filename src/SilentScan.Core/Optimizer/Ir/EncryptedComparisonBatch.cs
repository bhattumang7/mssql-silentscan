namespace SilentScan.Core.Optimizer.Ir;

public enum ComparedValueSource
{
    Variable = 0,
    ParameterizedLiteral = 1,
    PlainLiteral = 2,
}

public readonly record struct EncryptedComparison(TypeInfo Column, TypeInfo Variable, int Kind, bool CompareToNull, ComparedValueSource Source = ComparedValueSource.Variable);

public readonly record struct BatchStatement(bool Decoded, IReadOnlyList<EncryptedComparison> Comparisons);

public readonly record struct BatchError(int Statement, int Number, int Comparison = 0);

public static class EncryptedComparisonBatch
{
    public const int IncompatibleOperatorTypes = 402;

    public const int SuppliedValueMismatch = 206;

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

    public static IReadOnlyList<BatchError> Evaluate(IReadOnlyList<BatchStatement> statements, IComparisonEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(statements);
        var first = 0;
        while (first < statements.Count && statements[first].Decoded)
        {
            if (RunDecoded(first, statements[first]) is { } leading)
            {
                return [leading];
            }

            first++;
        }

        var printed = new List<BatchError>();
        var rejectedStatements = new Dictionary<int, int>();
        for (var index = first; index < statements.Count; index++)
        {
            var statement = statements[index];
            if (statement.Decoded)
            {
                continue;
            }

            if (FirstComparison(statement, IsRejectedBeforeDeduction) is >= 0 and var early)
            {
                printed.Add(new BatchError(index, IncompatibleOperatorTypes, early));
                continue;
            }

            var rejected = FirstComparison(statement, comparison => IsRejectedByTypeCheck(comparison, environment));
            if (rejected >= 0)
            {
                rejectedStatements[index] = rejected;
            }

            var deduced = FirstComparison(statement, comparison => Deduce(comparison) != 0);
            if (deduced >= 0)
            {
                printed.Add(new BatchError(index, EncryptionDeduction.UnificationError, deduced));
                return printed;
            }
        }

        if (printed.Count > 0)
        {
            return printed;
        }

        for (var index = first; index < statements.Count; index++)
        {
            if (rejectedStatements.TryGetValue(index, out var comparison))
            {
                printed.Add(new BatchError(index, IncompatibleOperatorTypes, comparison));
            }
            else if (statements[index].Decoded && printed.Count == 0 && RunDecoded(index, statements[index]) is { } later)
            {
                return [later];
            }
        }

        return printed;
    }

    private static BatchError? RunDecoded(int index, BatchStatement statement)
    {
        var deduced = FirstComparison(statement, comparison => Deduce(comparison) != 0);
        if (deduced >= 0)
        {
            return new BatchError(index, EncryptionDeduction.UnificationError, deduced);
        }

        var supplied = FirstComparison(statement, comparison => comparison.Source == ComparedValueSource.ParameterizedLiteral && !comparison.CompareToNull);
        return supplied >= 0 ? new BatchError(index, SuppliedValueMismatch, supplied) : null;
    }

    private static int FirstComparison(BatchStatement statement, Func<EncryptedComparison, bool> test)
    {
        for (var comparison = 0; comparison < statement.Comparisons.Count; comparison++)
        {
            if (test(statement.Comparisons[comparison]))
            {
                return comparison;
            }
        }

        return -1;
    }

    private static bool IsRejectedBeforeDeduction(EncryptedComparison comparison) =>
        (comparison.Source == ComparedValueSource.PlainLiteral && !comparison.CompareToNull) || IsLikeOnNonString(comparison);

    private static bool IsRejectedByTypeCheck(EncryptedComparison comparison, IComparisonEnvironment environment)
    {
        if (comparison.Source == ComparedValueSource.PlainLiteral)
        {
            return !comparison.CompareToNull;
        }

        if (IsLikeOnNonString(comparison))
        {
            return true;
        }

        return ComparisonOperandCheck.CheckEncryptedPair(comparison.Column, TypedLikeColumn(comparison), true, environment).Outcome == ComparisonCheckOutcome.IncompatibleTypes;
    }

    private static bool IsLikeOnNonString(EncryptedComparison comparison) =>
        comparison.Kind == EncryptionDeduction.Like && !(IsCharacter(comparison.Column.UnencryptedXvt) && IsCharacter(comparison.Variable.Xvt));

    private static bool IsCharacter(byte xvt) => xvt is TdsTypeCode.VarChar or TdsTypeCode.SqlChar or TdsTypeCode.NVarChar or TdsTypeCode.NChar;

    public static int Deduce(EncryptedComparison comparison)
    {
        if (comparison.Source == ComparedValueSource.PlainLiteral || IsLikeOnNonString(comparison))
        {
            return 0;
        }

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
