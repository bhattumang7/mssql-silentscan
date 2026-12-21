using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public interface IImplicitCastEnvironment : IImplicitConversionEnvironment
{
    bool AnsiPaddingOn { get; }

    bool QueryRestrictsEncryptedTargets { get; }

    bool LargeLiteralOptionOn { get; }

    bool RemoteFlagOn { get; }

    bool ConversionDependsOnSourceCollation(TypeInfo source, TypeInfo target);

    bool NeedsConversion(TypeInfo source, TypeInfo target, bool ansiPadding);

    bool ConvertsWithoutError(TypeInfo source, TypeInfo target);

    bool SafeToDiscardForRemote(TypeInfo source, TypeInfo target);

    bool UdtNeedsTwoSteps(TypeInfo source, TypeInfo target);
}

public readonly record struct CastTarget(TypeInfo Type, byte Options, byte Coercibility, int Style);

public enum CastOutcome
{
    Unchanged = 0,
    Refused = 1,
    NullRetyped = 2,
    ConversionAdded = 3,
}

public readonly record struct CastInsertion(
    CastOutcome Outcome,
    int ErrorNumber,
    TypeInfo Target,
    uint ConversionFlags,
    int Style,
    bool MarksDateParsing,
    bool NeedsUdtIntermediate,
    byte Coercibility);

public static class ImplicitCastInsertion
{
    public const int CollationDependentConversion = 456;

    public const int NonUnicodeTargetFromText = 457;

    public const int EncryptedTargetLengthMismatch = 518;

    public const byte ExpressionCoercibility = 3;

    private const byte NullTypeCode = 0x1f;

    private const byte EncryptedFlag = 0x10;

    private const byte NoTrimFlag = 2;

    private const byte NoErrorFlag = 1;

    private const byte RemoteFlag = 0x20;

    private const byte PaddedFlag = 4;

    private const byte CharFlag = 1;

    private const ushort UnlimitedLength = 0xffff;

    private const ushort LargeLiteralLength = 8000;

    private const uint ConvertFlagCoerce = 1;

    private const uint ConvertFlagRemote = 2;

    private const uint ConvertFlagLargeLiteral = 0x10;

    private const int DefaultDateStyle = 0x79;

    private const byte WeakCoercibility = 1;

    private const byte ImplicitCoercibility = 4;

    private static readonly byte[] DateTypes = [0x28, 0x29, 0x2a, 0x2b, 0x3a, 0x3d];

    private static readonly byte[] VariableTimeTypes = [0x29, 0x2a, 0x2b];

    private static readonly byte[] StringOrBinaryTypes = [TdsTypeCode.Binary, TdsTypeCode.SqlChar, TdsTypeCode.VarBinary, TdsTypeCode.VarChar];

    private static readonly byte[] StringOrWideOrBinaryTypes = [TdsTypeCode.Binary, TdsTypeCode.SqlChar, TdsTypeCode.NChar, TdsTypeCode.VarBinary, TdsTypeCode.VarChar, TdsTypeCode.NVarChar];

    public static CastInsertion Plan(
        TypeInfo source,
        byte sourceCoercibility,
        CastTarget target,
        bool raise,
        bool exactEquality,
        bool keepPadding,
        IImplicitCastEnvironment environment)
    {
        var coercibility = sourceCoercibility;
        var ati = target.Type;
        if (coercibility == ExpressionCoercibility && environment.ConversionDependsOnSourceCollation(source, ati))
        {
            return Refuse(raise, CollationDependentConversion, source, target);
        }

        if (target.Coercibility == ExpressionCoercibility && IsNonUnicodeTarget(ati) && IsTextOrDateSource(source))
        {
            return Refuse(raise, NonUnicodeTargetFromText, source, target);
        }

        var restricted = RestrictedEncryptedTarget(source, ati, environment);
        if (restricted is { } early)
        {
            return early with { Target = ati, Coercibility = coercibility };
        }

        var allowed = ImplicitConversionCheck.Check(source, ati, raise, false, environment);
        if (!allowed.Allowed)
        {
            return new CastInsertion(raise ? CastOutcome.Unchanged : CastOutcome.Refused, allowed.ErrorNumber, ati, 0, 0, false, false, coercibility);
        }

        if (IsUnnecessary(source, ati, exactEquality, environment))
        {
            return new CastInsertion(CastOutcome.Unchanged, 0, ati, 0, 0, false, false, target.Coercibility);
        }

        var marksDates = IsStringOrWide(source) && Array.IndexOf(DateTypes, ati.Xvt) >= 0;
        if (source.Xvt == NullTypeCode)
        {
            return new CastInsertion(CastOutcome.NullRetyped, 0, ati, 0, 0, marksDates, false, target.Coercibility);
        }

        var converted = ati;
        if (!environment.ConvertsWithoutError(source, converted))
        {
            converted = converted with { Flags = (byte)(converted.Flags & ~NoErrorFlag) };
        }

        var udtStep = (converted.Xvt == TdsTypeCode.UserDefined || source.Xvt == TdsTypeCode.UserDefined) && environment.UdtNeedsTwoSteps(source, converted);
        converted = TrimAdjusted(source, converted, keepPadding, environment);
        var flags = ConversionFlagsFor(source, converted, target, exactEquality, environment);
        var style = StyleFor(source, converted, target);
        if ((source.Flags & RemoteFlag) != 0 && environment.RemoteFlagOn)
        {
            converted = converted with { Flags = (byte)(converted.Flags | RemoteFlag) };
        }

        return new CastInsertion(CastOutcome.ConversionAdded, 0, converted, flags, style, marksDates, udtStep, target.Coercibility);
    }

    private static CastInsertion Refuse(bool raise, int error, TypeInfo source, CastTarget target) =>
        raise
            ? new CastInsertion(CastOutcome.Unchanged, error, target.Type, 0, 0, false, false, ExpressionCoercibility)
            : new CastInsertion(CastOutcome.Refused, 0, target.Type, 0, 0, false, false, ExpressionCoercibility);

    private static CastInsertion? RestrictedEncryptedTarget(TypeInfo source, TypeInfo ati, IImplicitCastEnvironment environment)
    {
        if (!environment.QueryRestrictsEncryptedTargets)
        {
            return null;
        }

        if (!IsEncrypted(ati))
        {
            return null;
        }

        if (source.Xvt != TdsTypeCode.VarBinary)
        {
            return new CastInsertion(CastOutcome.Unchanged, EncryptedTargetLengthMismatch, ati, 0, 0, false, false, 0);
        }

        var sourceLength = (int)source.Length;
        var targetLength = ati.Length != UnlimitedLength && ConversionTables.IsLargeObject(ati.Ordinal ?? 0) ? UnlimitedLength : ati.Length;
        return sourceLength == targetLength
            ? new CastInsertion(CastOutcome.Unchanged, 0, ati, 0, 0, false, false, 0)
            : new CastInsertion(CastOutcome.Unchanged, EncryptedTargetLengthMismatch, ati, 0, 0, false, false, 0);
    }

    private static bool IsUnnecessary(TypeInfo source, TypeInfo ati, bool exactEquality, IImplicitCastEnvironment environment)
    {
        if (exactEquality)
        {
            return TypeInfoEquality.IsEqual(source, ati, false, false, true);
        }

        if (environment.NeedsConversion(source, ati, environment.AnsiPaddingOn))
        {
            return false;
        }

        return !IsCharacter(source) || !IsCharacter(ati) || TypeInfoEquality.IsEqualCollation(source, ati);
    }

    private static TypeInfo TrimAdjusted(TypeInfo source, TypeInfo target, bool keepPadding, IImplicitCastEnvironment environment)
    {
        if (keepPadding || !IsStringOrBinaryType(target.Xvt) || (IsEncrypted(target)))
        {
            return target;
        }

        var candidate = ((source.Flags & PaddedFlag) != 0 && IsStringOrBinaryType(source.Xvt))
            || (!environment.AnsiPaddingOn
                && ((source.Xvt == TdsTypeCode.SqlChar && (source.Flags & CharFlag) != 0)
                    || (source.Xvt == TdsTypeCode.Binary && !(target.Ordinal is { } o && ConversionTables.IsString(o)))));
        return candidate ? target with { Flags = (byte)(target.Flags & ~NoTrimFlag) } : target;
    }

    private static uint ConversionFlagsFor(TypeInfo source, TypeInfo target, CastTarget original, bool exactEquality, IImplicitCastEnvironment environment)
    {
        uint flags = 0;
        if (exactEquality && environment.LargeLiteralOptionOn && IsStringOrWideOrBinaryType(target.Xvt))
        {
            flags = 0x11;
        }

        if (original.Coercibility is WeakCoercibility or ImplicitCoercibility)
        {
            flags |= ConvertFlagCoerce;
        }

        if ((original.Options & PaddedFlag) != 0 && IsStringOrWideOrBinaryType(target.Xvt) && target.Length != UnlimitedLength
            && !(target.Ordinal is { } ordinal && ConversionTables.IsLargeObject(ordinal)) && target.Length == LargeLiteralLength)
        {
            flags |= ConvertFlagLargeLiteral;
        }

        if (environment.SafeToDiscardForRemote(source, target))
        {
            flags |= ConvertFlagRemote;
        }

        return flags;
    }

    private static int StyleFor(TypeInfo source, TypeInfo target, CastTarget original)
    {
        if (original.Style == 0 && IsStringOrWide(target) && (Array.IndexOf(VariableTimeTypes, source.Xvt) >= 0 || source.Xvt == 0x28))
        {
            return DefaultDateStyle;
        }

        return original.Style;
    }

    private static bool IsNonUnicodeTarget(TypeInfo type) =>
        EncryptionTypeChange.IsNonUnicode(type.Xvt) || (IsEncrypted(type) && EncryptionTypeChange.IsNonUnicode(type.UnencryptedXvt));

    private static bool IsTextOrDateSource(TypeInfo source) =>
        IsStringOrWide(source) || source.Xvt is TdsTypeCode.Text or TdsTypeCode.NText
        || (IsEncrypted(source) && (IsStringOrWide(new TypeInfo(source.UnencryptedXvt, 0, 0, 0, 0, 0)) || source.UnencryptedXvt is TdsTypeCode.Text or TdsTypeCode.NText))
        || Array.IndexOf(DateTypes, source.Xvt) >= 0;

    private static bool IsStringOrWide(TypeInfo type) => type.Ordinal is { } o && (ConversionTables.IsString(o) || ConversionTables.IsWideString(o));

    private static bool IsCharacter(TypeInfo type) =>
        type.IsCharacter || (IsEncrypted(type) && new TypeInfo(type.UnencryptedXvt, 0, 0, 0, 0, 0).IsCharacter);

    private static bool IsEncrypted(TypeInfo type) => (type.Flags & EncryptedFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined;

    private static bool IsStringOrBinaryType(byte xvt) => Array.IndexOf(StringOrBinaryTypes, xvt) >= 0;

    private static bool IsStringOrWideOrBinaryType(byte xvt) => Array.IndexOf(StringOrWideOrBinaryTypes, xvt) >= 0;
}
