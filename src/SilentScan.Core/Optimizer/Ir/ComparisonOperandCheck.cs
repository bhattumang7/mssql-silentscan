namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct ComparisonOperand(TypeInfo Type, bool IsIdentifier, byte CollationLabel, bool IdentifierAnswersSlotA0);

public interface IComparisonEnvironment : IImplicitConversionEnvironment
{
    bool UsesAlternateCollationRule { get; }
}

public enum ComparisonCheckOutcome
{
    Continue = 0,
    ResultIsBit = 1,
    IncompatibleTypes = 2,
    CollationConflict = 3,
}

public readonly record struct ComparisonCheckResult(ComparisonCheckOutcome Outcome, int ErrorNumber, bool MarksBinding);

public static class ComparisonOperandCheck
{
    public const int IncompatibleOperatorTypes = 402;

    public const int CollationConflictInOperator = 33542;

    public const int EncryptedOperandMatchesNoRule = 33276;

    private const byte EncryptedFlag = 0x10;

    private const byte MarkedFlag = 0x40;

    private const int EncryptionKindMask = 7;

    private const int DeterministicLabel = 2;

    private const int RandomizedLabel = 0xc;

    private const int Utf8Bit = 0x80;

    private const uint BinaryFlags = 0x10800;

    private const uint CollationBits = 0xffffff;

    public static ComparisonCheckResult Check(ComparisonOperand left, ComparisonOperand right, bool raise, IComparisonEnvironment environment)
    {
        var pre = CheckEncryptedPair(left.Type, right.Type, raise, environment);
        if (pre.Outcome != ComparisonCheckOutcome.Continue)
        {
            return pre;
        }

        var useBinary = !environment.UsesAlternateCollationRule;
        if (!IsValidCollation(left, right, useBinary))
        {
            return new ComparisonCheckResult(ComparisonCheckOutcome.CollationConflict, raise ? CollationConflictInOperator : 0, false);
        }

        return new ComparisonCheckResult(ComparisonCheckOutcome.Continue, 0, false);
    }

    public static ComparisonCheckResult CheckEncryptedPair(TypeInfo left, TypeInfo right, bool raise, IImplicitConversionEnvironment environment)
    {
        if (IsEncrypted(left) || IsEncrypted(right))
        {
            var forward = ImplicitConversionCheck.Check(left, right, false, false, new CompileTimeView(environment));
            var backward = forward.Allowed || ImplicitConversionCheck.Check(right, left, false, false, new CompileTimeView(environment)).Allowed;
            if (!forward.Allowed && !backward)
            {
                return new ComparisonCheckResult(ComparisonCheckOutcome.IncompatibleTypes, raise ? IncompatibleOperatorTypes : 0, false);
            }
        }

        var marks = (IsEncrypted(left) && IsMarked(right)) || (IsEncrypted(right) && IsMarked(left));
        return marks
            ? new ComparisonCheckResult(ComparisonCheckOutcome.ResultIsBit, 0, true)
            : new ComparisonCheckResult(ComparisonCheckOutcome.Continue, 0, false);
    }

    public static bool IsValidCollation(ComparisonOperand left, ComparisonOperand right, bool binaryRule)
    {
        if (!IsDeterministicEncrypted(left.Type) || !IsDeterministicEncrypted(right.Type))
        {
            return true;
        }

        if (!HasReadableLabel(left) || !HasReadableLabel(right))
        {
            return true;
        }

        if (left.CollationLabel == DeterministicLabel && right.CollationLabel == RandomizedLabel
            && IsCharacterOrEncryptedCharacter(left.Type) && !IsAcceptableSort(left.Type, binaryRule))
        {
            return false;
        }

        return !(left.CollationLabel == RandomizedLabel && right.CollationLabel == DeterministicLabel
            && IsCharacterOrEncryptedCharacter(right.Type) && !IsAcceptableSort(right.Type, binaryRule));
    }

    public static bool IsWindowsSortUnencrypted(TypeInfo type)
    {
        var sortId = CollationClassification.SortIdOf(type);
        var row = CollationClassification.RowOf(sortId);
        var unicode = type.Xvt is TdsTypeCode.NText or TdsTypeCode.NVarChar or TdsTypeCode.NChar;
        var flags = unicode || sortId == 0 ? (uint)type.CollationWord & CollationBits : row.Flags;
        if (!EncryptionTypeChange.IsNonUnicode(type.UnencryptedXvt))
        {
            return (flags & BinaryFlags) == 0;
        }

        var native = row.HasFirstPointer && row.HasSecondPointer && (row.Flags & BinaryFlags) == 0;
        return !native && (flags & BinaryFlags) == 0;
    }

    private static bool IsAcceptableSort(TypeInfo type, bool binaryRule)
    {
        if (!binaryRule)
        {
            return IsWindowsSortUnencrypted(type);
        }

        var collation = type.Xvt is TdsTypeCode.UserDefined or TdsTypeCode.Xml ? 0 : type.CollationWord;
        return CollationClassification.IsBinarySortTwo(type) || (collation & Utf8Bit) != 0;
    }

    private static bool HasReadableLabel(ComparisonOperand operand) => operand.IsIdentifier && operand.IdentifierAnswersSlotA0;

    private static bool IsCharacterOrEncryptedCharacter(TypeInfo type) =>
        type.IsCharacter || (IsEncrypted(type) && new TypeInfo(type.UnencryptedXvt, 0, 0, 0, 0, 0).IsCharacter);

    private static bool IsDeterministicEncrypted(TypeInfo type) =>
        IsEncrypted(type) && (type.EncryptionByte1A & 0x80) != 0 && ((type.EncryptionByte1A >> 4) & EncryptionKindMask) == DeterministicLabel;

    private static bool IsEncrypted(TypeInfo type) => (type.Flags & EncryptedFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined;

    private static bool IsMarked(TypeInfo type) => (type.Flags & MarkedFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined;

    private sealed class CompileTimeView(IImplicitConversionEnvironment inner) : IImplicitConversionEnvironment
    {
        public bool ConsultsEncryptionChange => false;

        public bool HasBindEnvironment => false;

        public bool HasExpression => false;

        public bool ExpressionNamesSimpleColumn => false;

        public bool AreUdtsEquivalent(TypeInfo source, TypeInfo target) => inner.AreUdtsEquivalent(source, target);

        public int VectorDimensionCapacity(TypeInfo vector) => inner.VectorDimensionCapacity(vector);

        public int CodePageOfCollation(int collationWord) => inner.CodePageOfCollation(collationWord);

        public bool CanCollateNonNChar(int collationWord) => inner.CanCollateNonNChar(collationWord);

        public bool IsCodePageSupported(int codePage) => inner.IsCodePageSupported(codePage);

        public bool IsLegacyLobTargetEligible(TypeInfo target) => inner.IsLegacyLobTargetEligible(target);
    }
}
