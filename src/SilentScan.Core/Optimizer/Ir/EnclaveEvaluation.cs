namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct EnclaveOperand(TypeInfo Type, bool IsNullConstant);

public sealed record EnclaveExpression(int ClassNo, int Kind, int IntrinsicId, TypeInfo ResultType, IReadOnlyList<EnclaveOperand> Operands);

public readonly record struct EnclaveOverride(int Kind, TypeInfo First, TypeInfo Second);

public static class EnclaveEvaluation
{
    public const int PairwiseIntrinsic = 0x1ad;

    private const int ConvertClass = 0x60;

    private const int ComparisonClass = 0x64;

    private const int TupleComparisonClass = 0x70;

    private const int IntrinsicClass = 0x58;

    private const int ArithmeticClass = 0x57;

    private const int ModuloCode = 6;

    private const int DeterministicKind = 2;

    private const byte EncryptedFlag = 0x10;

    private const byte MarkedFlag = 0x40;

    private const byte EnclaveBit = 0x80;

    public static bool Required(
        EnclaveExpression expression,
        bool allowMarked,
        bool ignoreEnclaveBit,
        EnclaveOverride? replacement,
        Func<int, int> codePageOfCollation)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (expression.ClassNo == ConvertClass
            && EncryptionTypeChange.Check(expression.Operands[0].Type, expression.ResultType, codePageOfCollation, out _))
        {
            return true;
        }

        if (expression.ClassNo == ComparisonClass || replacement is not null)
        {
            return RequiredForComparison(expression, allowMarked, ignoreEnclaveBit, replacement);
        }

        if (expression.ClassNo == TupleComparisonClass)
        {
            for (var index = 0; index < expression.Operands.Count; index += 2)
            {
                if (RequiredForPair(expression.Operands[index].Type, expression.Operands[index + 1].Type, allowMarked, ignoreEnclaveBit))
                {
                    return true;
                }
            }

            return false;
        }

        if (expression.ClassNo == IntrinsicClass && expression.Operands.Count >= 2)
        {
            var first = expression.Operands[0].Type;
            if (expression.IntrinsicId == PairwiseIntrinsic)
            {
                return RequiredForPair(first, expression.Operands[1].Type, allowMarked, ignoreEnclaveBit);
            }

            if (expression.IntrinsicId is 0x1a or 0x21 or 0x2d)
            {
                return IsEncrypted(first) && (ignoreEnclaveBit || HasEnclaveBit(first)) && EncryptionKind(first) == DeterministicKind;
            }
        }

        return expression.ClassNo == ArithmeticClass && expression.Kind == ModuloCode && CompareRequired(expression.Operands[0].Type);
    }

    public static bool CompareRequired(TypeInfo type) =>
        IsEncrypted(type) && HasEnclaveBit(type) && EncryptionKind(type) == DeterministicKind;

    public static bool RequiredForPair(TypeInfo first, TypeInfo second, bool allowMarked, bool ignoreEnclaveBit)
    {
        var firstMarked = (first.Flags & MarkedFlag) != 0;
        var secondMarked = (second.Flags & MarkedFlag) != 0;
        if ((firstMarked && first.Xvt != TdsTypeCode.UserDefined) || (secondMarked && second.Xvt != TdsTypeCode.UserDefined))
        {
            if (!allowMarked)
            {
                return false;
            }

            if (firstMarked && first.Xvt != TdsTypeCode.UserDefined)
            {
                if (secondMarked && second.Xvt != TdsTypeCode.UserDefined)
                {
                    return true;
                }

                return IsEnclaveOperand(second, ignoreEnclaveBit);
            }

            return IsEnclaveOperand(first, ignoreEnclaveBit);
        }

        if (!IsEncrypted(first) || !IsEncrypted(second))
        {
            return false;
        }

        if (EncryptionKind(first) != DeterministicKind || EncryptionKind(second) != DeterministicKind)
        {
            return false;
        }

        if (!ignoreEnclaveBit && (!HasEnclaveBit(first) || !HasEnclaveBit(second)))
        {
            return false;
        }

        return first.EncryptionWord18 == second.EncryptionWord18;
    }

    private static bool RequiredForComparison(EnclaveExpression expression, bool allowMarked, bool ignoreEnclaveBit, EnclaveOverride? replacement)
    {
        var kind = replacement?.Kind ?? expression.Kind;
        if (kind is 2 or 5 or 0x25 or 0x42)
        {
            if (expression.Operands[0].IsNullConstant || expression.Operands[1].IsNullConstant)
            {
                return false;
            }
        }
        else if (kind == 0xc0)
        {
            return false;
        }

        var first = replacement?.First ?? expression.Operands[0].Type;
        var second = replacement?.Second ?? expression.Operands[1].Type;
        return RequiredForPair(first, second, allowMarked, ignoreEnclaveBit);
    }

    private static bool IsEnclaveOperand(TypeInfo type, bool ignoreEnclaveBit) =>
        IsEncrypted(type) && EncryptionKind(type) == DeterministicKind && (ignoreEnclaveBit || HasEnclaveBit(type));

    private static bool IsEncrypted(TypeInfo type) => (type.Flags & EncryptedFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined;

    private static bool HasEnclaveBit(TypeInfo type) => (type.EncryptionByte1A & EnclaveBit) != 0;

    private static int EncryptionKind(TypeInfo type) => (type.EncryptionByte1A >> 4) & 7;
}
