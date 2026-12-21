namespace SilentScan.Core.Optimizer.Ir;

public interface IAssignmentEnvironment : IImplicitConversionEnvironment, ISafeConversionEnvironment
{
    bool CollectionsEqual(TypeInfo first, TypeInfo second);

    bool CharacterCollationsDiffer(TypeInfo first, TypeInfo second);
}

public readonly record struct AssignmentCheckResult(int ErrorNumber, int ColumnLength, int VariableLength);

public static class AssignmentTypeCheck
{
    public const int SameKindMismatch = 4187;

    public const int Mismatch = 425;

    public const int Truncation = 426;

    public const int CollationConflict = 549;

    private const byte EncryptedFlag = 0x10;

    private static readonly byte[] NumericOrTimeTypes = [0x6a, 0x6c, 0x29, 0x2a, 0x2b];

    public static AssignmentCheckResult Check(TypeInfo column, TypeInfo variable, IAssignmentEnvironment environment)
    {
        if (variable.Xvt == 0)
        {
            return default;
        }

        if (!Compatible(column, variable, environment))
        {
            var sameKind = column.Xvt == variable.Xvt && Array.IndexOf(NumericOrTimeTypes, column.Xvt) >= 0;
            return new AssignmentCheckResult(sameKind ? SameKindMismatch : Mismatch, 0, 0);
        }

        var columnLarge = CastCheck.IsLargeObject(column);
        var variableLarge = CastCheck.IsLargeObject(variable);
        var truncates = !columnLarge && !variableLarge && SafeConversion.MaxLength(column) > SafeConversion.MaxLength(variable)
            || columnLarge && !variableLarge;
        if (truncates && !IsEncrypted(column) && !IsEncrypted(variable))
        {
            return new AssignmentCheckResult(Truncation, SafeConversion.MaxLength(column), SafeConversion.MaxLength(variable));
        }

        return environment.CharacterCollationsDiffer(column, variable) ? new AssignmentCheckResult(CollationConflict, 0, 0) : default;
    }

    private static bool Compatible(TypeInfo column, TypeInfo variable, IAssignmentEnvironment environment)
    {
        if (!IsEncrypted(column) && !IsEncrypted(variable))
        {
            if (column.Xvt != variable.Xvt)
            {
                return false;
            }

            if (column.Xvt == TdsTypeCode.UserDefined && !environment.AreUdtsEquivalent(column, variable))
            {
                return false;
            }

            if (Array.IndexOf(NumericOrTimeTypes, column.Xvt) >= 0 && !SafeConversion.Check(column, variable, environment))
            {
                return false;
            }

            if (column.Xvt == TdsTypeCode.Xml && !environment.CollectionsEqual(column, variable))
            {
                return false;
            }
        }

        return ImplicitConversionCheck.Check(column, variable, false, false, environment).Allowed;
    }

    private static bool IsEncrypted(TypeInfo type) => (type.Flags & EncryptedFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined;
}
