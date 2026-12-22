namespace SilentScan.Core.Optimizer.Ir;

public static class ConversionErrorReport
{
    private const byte EncryptedFlag = 0x10;

    private const int TypeNameCapacity = 0x403;

    private const byte IncompatibleState = 2;

    private const byte ExplicitOnlyState = 3;

    private const byte UnresolvedCollationState = 21;

    private const byte PlainState = 1;

    public static EngineError Create(int number, TypeInfo source, TypeInfo target, string? table, string? column, uint line)
    {
        int? state = number switch
        {
            ImplicitConversionCheck.IncompatibleTypes or ImplicitConversionCheck.CollectionConversionRefused => IncompatibleState,
            ImplicitConversionCheck.ExplicitConversionOnly or ImplicitConversionCheck.ExplicitConversionOnlyForColumn => ExplicitOnlyState,
            ImplicitConversionCheck.EncryptedChangeNeedsEnclave or ImplicitConversionCheck.EncryptedChangeUnderlyingTypesDiffer => IncompatibleState,
            ImplicitConversionCheck.CollationConflictInConversion or ImplicitConversionCheck.CollationConflictBetweenTypes
                or ImplicitConversionCheck.UnresolvedCollationInOperator or ImplicitConversionCheck.UnresolvedCollation => UnresolvedCollationState,
            ImplicitConversionCheck.EncryptedChangeNeedsBinaryCollation or ImplicitConversionCheck.CollationNotSupportedForNonUnicode => PlainState,
            _ => null,
        };
        var namesTypes = number is ImplicitConversionCheck.IncompatibleTypes or ImplicitConversionCheck.CollectionConversionRefused
            or ImplicitConversionCheck.ExplicitConversionOnly or ImplicitConversionCheck.ExplicitConversionOnlyForColumn;
        var named = namesTypes && HasPlainName(source) && HasPlainName(target);
        object?[] arguments = named ? [NameOf(source), NameOf(target)] : [];
        if (named && number == ImplicitConversionCheck.ExplicitConversionOnlyForColumn)
        {
            arguments = [.. arguments, table, column];
        }

        return new EngineError(number, state is null ? null : 16, state, arguments) { Line = line };
    }

    private static bool HasPlainName(TypeInfo type) =>
        type.Xvt is not (TdsTypeCode.UserDefined or TdsTypeCode.Table) && (type.Flags & EncryptedFlag) == 0;

    private static string NameOf(TypeInfo type) =>
        ScalarTypeNames.Instance.Format(type, TypeNameCapacity, false, false, false, true, false);
}
