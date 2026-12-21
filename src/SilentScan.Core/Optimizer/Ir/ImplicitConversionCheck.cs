namespace SilentScan.Core.Optimizer.Ir;

public interface IImplicitConversionEnvironment : ICastCheckEnvironment
{
    bool ConsultsEncryptionChange { get; }

    bool HasBindEnvironment { get; }

    bool HasExpression { get; }

    bool ExpressionNamesSimpleColumn { get; }

    bool CanCollateNonNChar(int collationWord);

    bool IsCodePageSupported(int codePage);

    bool IsLegacyLobTargetEligible(TypeInfo target);
}

public readonly record struct ImplicitConversionResult(bool Allowed, int ErrorNumber, EncryptionChangeReason EncryptionReason, bool MarksBinding);

public static class ImplicitConversionCheck
{
    public const int InvalidXmlNodeUsage = -1;

    public const int LegacyLobTargetRefused = -2;

    public const int IncompatibleTypes = 206;

    public const int ExplicitConversionOnly = 257;

    public const int ExplicitConversionOnlyForColumn = 260;

    public const int CollationConflictInConversion = 446;

    public const int CollationConflictBetweenTypes = 457;

    public const int CollationNotSupportedForNonUnicode = 459;

    public const int EncryptedCodePageMismatch = 468;

    public const int CollectionConversionRefused = 527;

    public const int CodePageNotSupported = 2775;

    public const int UnresolvedCollationInOperator = 4191;

    public const int UnresolvedCollation = 4192;

    public const int EncryptedChangeNeedsEnclave = 33543;

    public const int EncryptedChangeUnderlyingTypesDiffer = 33544;

    public const int EncryptedChangeNeedsBinaryCollation = 33289;

    private const byte NoTypeCode = 0xf2;

    private const byte MarkedFlag = 0x40;

    private static readonly int[] LegacyLobOrdinals = [22, 23, 24];

    public static ImplicitConversionResult Check(TypeInfo from, TypeInfo to, bool raise, bool print, IImplicitConversionEnvironment environment)
    {
        var reason = EncryptionChangeReason.None;
        if (environment.ConsultsEncryptionChange && EncryptionTypeChange.Check(from, to, environment.CodePageOfCollation, out reason))
        {
            return Allowed(false);
        }

        var cast = CastCheck.Check(from, to, true, environment);
        if (cast.Verdict != CastCheck.ImplicitAllowed)
        {
            return Refused(from, to, cast.Verdict, reason, raise || print, environment);
        }

        return CheckImplicit(from, to, raise || print, environment);
    }

    private static ImplicitConversionResult CheckImplicit(TypeInfo from, TypeInfo to, bool reports, IImplicitConversionEnvironment environment)
    {
        var unresolved = EncryptionTypeChange.IsNonUnicode(to.Xvt) && !IsCollectionOrUdt(to) && to.CollationWord == -1;
        if (unresolved)
        {
            return new ImplicitConversionResult(false, reports ? UnresolvedCollationError(environment) : 0, EncryptionChangeReason.None, false);
        }

        if (IsLegacyLob(to) && !environment.IsLegacyLobTargetEligible(to))
        {
            return new ImplicitConversionResult(false, reports ? LegacyLobTargetRefused : 0, EncryptionChangeReason.None, false);
        }

        var problem = 0;
        if (EncryptionTypeChange.IsNonUnicode(to.Xvt))
        {
            var collation = IsCollectionOrUdt(to) ? 0 : to.CollationWord;
            if (!environment.CanCollateNonNChar(collation))
            {
                problem = CollationNotSupportedForNonUnicode;
            }
            else if (!environment.IsCodePageSupported(environment.CodePageOfCollation(to.CollationWord)))
            {
                problem = CodePageNotSupported;
            }
        }

        if (EncryptionTypeChange.IsEncrypted(to) && IsMismatchedEncryptedCharacter(from, to, environment))
        {
            return new ImplicitConversionResult(false, reports ? EncryptedCodePageMismatch : 0, EncryptionChangeReason.None, false);
        }

        if (problem != 0)
        {
            return new ImplicitConversionResult(false, reports ? problem : 0, EncryptionChangeReason.None, false);
        }

        return Allowed(environment.HasBindEnvironment && MarksEncryptedPair(from, to));
    }

    private static ImplicitConversionResult Refused(TypeInfo from, TypeInfo to, int verdict, EncryptionChangeReason reason, bool reports, IImplicitConversionEnvironment environment)
    {
        if (!reports)
        {
            return new ImplicitConversionResult(false, 0, reason, false);
        }

        if (verdict == CastCheck.NotAllowed)
        {
            return new ImplicitConversionResult(false, NotAllowedError(from, reason), reason, false);
        }

        if (environment.HasExpression && environment.ExpressionNamesSimpleColumn)
        {
            return new ImplicitConversionResult(false, ExplicitConversionOnlyForColumn, reason, false);
        }

        var bothCollections = from.Xvt == TdsTypeCode.Xml && to.Xvt == TdsTypeCode.Xml && from.CollectionWord10 != 0 && to.CollectionWord10 != 0;
        return new ImplicitConversionResult(false, bothCollections ? CollectionConversionRefused : ExplicitConversionOnly, reason, false);
    }

    private static int NotAllowedError(TypeInfo from, EncryptionChangeReason reason)
    {
        if (from.Xvt == NoTypeCode)
        {
            return InvalidXmlNodeUsage;
        }

        return reason switch
        {
            EncryptionChangeReason.EnclaveNotAllowed => EncryptedChangeNeedsEnclave,
            EncryptionChangeReason.UnderlyingTypesDiffer => EncryptedChangeUnderlyingTypesDiffer,
            EncryptionChangeReason.CollationNotBinary => EncryptedChangeNeedsBinaryCollation,
            _ => IncompatibleTypes,
        };
    }

    private static int UnresolvedCollationError(IImplicitConversionEnvironment environment)
    {
        if (!environment.HasBindEnvironment)
        {
            return environment.HasExpression ? UnresolvedCollationInOperator : UnresolvedCollation;
        }

        return environment.HasExpression ? CollationConflictInConversion : CollationConflictBetweenTypes;
    }

    private static bool IsMismatchedEncryptedCharacter(TypeInfo from, TypeInfo to, IImplicitConversionEnvironment environment) =>
        EncryptionTypeChange.IsEncrypted(from)
        && EncryptionTypeChange.IsNonUnicode(to.UnencryptedXvt)
        && EncryptionTypeChange.IsNonUnicode(from.UnencryptedXvt)
        && !EncryptedCast.IsEqualCodePage(from, to, environment.CodePageOfCollation);

    private static bool MarksEncryptedPair(TypeInfo from, TypeInfo to) =>
        (IsMarked(from) && EncryptionTypeChange.IsEncrypted(to)) || (IsMarked(to) && EncryptionTypeChange.IsEncrypted(from));

    private static bool IsMarked(TypeInfo type) => (type.Flags & MarkedFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined;

    private static bool IsLegacyLob(TypeInfo type) => type.Ordinal is { } ordinal && Array.IndexOf(LegacyLobOrdinals, ordinal) >= 0;

    private static bool IsCollectionOrUdt(TypeInfo type) => type.Xvt is TdsTypeCode.UserDefined or TdsTypeCode.Xml;

    private static ImplicitConversionResult Allowed(bool marks) => new(true, 0, EncryptionChangeReason.None, marks);
}
