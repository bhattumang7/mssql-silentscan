namespace SilentScan.Core.Optimizer.Ir;

public interface IAssignmentEnvironment : IImplicitConversionEnvironment, ISafeConversionEnvironment
{
    bool CollectionsEqual(TypeInfo first, TypeInfo second);

    bool CharacterCollationsDiffer(TypeInfo first, TypeInfo second);
}

public readonly record struct AssignmentCheckResult(int ErrorNumber, int LeftLength, int RightLength);

public static class AssignmentTypeCheck
{
    public const int SameKindMismatch = 4187;

    public const int Mismatch = 425;

    public const int Truncation = 426;

    public const int CollationConflict = 549;

    private const byte EncryptedFlag = 0x10;

    private static readonly byte[] NumericOrTimeTypes = [0x6a, 0x6c, 0x29, 0x2a, 0x2b];

    public static AssignmentCheckResult Check(TypeInfo left, TypeInfo right, IAssignmentEnvironment environment)
    {
        if (right.Xvt == 0)
        {
            return default;
        }

        if (!Compatible(left, right, environment))
        {
            var sameKind = left.Xvt == right.Xvt && Array.IndexOf(NumericOrTimeTypes, left.Xvt) >= 0;
            return new AssignmentCheckResult(sameKind ? SameKindMismatch : Mismatch, 0, 0);
        }

        var leftLarge = CastCheck.IsLargeObject(left);
        var rightLarge = CastCheck.IsLargeObject(right);
        var truncates = !leftLarge && !rightLarge && SafeConversion.MaxLength(left) > SafeConversion.MaxLength(right)
            || leftLarge && !rightLarge;
        if (truncates && !IsEncrypted(left) && !IsEncrypted(right))
        {
            return new AssignmentCheckResult(Truncation, SafeConversion.MaxLength(left), SafeConversion.MaxLength(right));
        }

        return environment.CharacterCollationsDiffer(left, right) ? new AssignmentCheckResult(CollationConflict, 0, 0) : default;
    }

    private static bool Compatible(TypeInfo left, TypeInfo right, IAssignmentEnvironment environment)
    {
        if (!IsEncrypted(left) && !IsEncrypted(right))
        {
            if (left.Xvt != right.Xvt)
            {
                return false;
            }

            if (left.Xvt == TdsTypeCode.UserDefined && !environment.AreUdtsEquivalent(left, right))
            {
                return false;
            }

            if (Array.IndexOf(NumericOrTimeTypes, left.Xvt) >= 0 && !SafeConversion.Check(left, right, environment))
            {
                return false;
            }

            if (left.Xvt == TdsTypeCode.Xml && !environment.CollectionsEqual(left, right))
            {
                return false;
            }
        }

        return ImplicitConversionCheck.Check(left, right, false, false, environment).Allowed;
    }

    private static bool IsEncrypted(TypeInfo type) => (type.Flags & EncryptedFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined;
}
