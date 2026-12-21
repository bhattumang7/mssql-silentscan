using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public interface IConversionNeedEnvironment : ICastCheckEnvironment
{
    bool CollectionsEqual(TypeInfo first, TypeInfo second);
}

public static class ConversionNeed
{
    private const byte EncryptedFlag = 0x10;

    private const byte NoTrimFlag = 2;

    private const byte CollectionFlag = 8;

    private const byte ComparedFlagMask = 0xbe;

    private const ushort Unlimited = 0xffff;

    private const uint CollationCategory = 1;

    private const uint LongBinaryMarker = 0xff;

    private const int ImplicitCastVerdict = 2;

    private const int NoCollation = -1;

    public static bool Needed(TypeInfo source, TypeInfo target, bool exact, uint category, IConversionNeedEnvironment environment)
    {
        var sourceEncrypted = IsEncrypted(source);
        var targetEncrypted = IsEncrypted(target);
        if (sourceEncrypted || targetEncrypted)
        {
            return EncryptedPath(source, target, sourceEncrypted, targetEncrypted, category, environment);
        }

        var ordinal = target.Ordinal;
        if (ordinal is null)
        {
            return true;
        }

        return target.Xvt switch
        {
            0x00 or 0x1f => source.Xvt is not (0 or 0x1f) || Compatible(source, target, category),
            0x6a or 0x6c => NumericCase(source, target, category),
            TdsTypeCode.Binary => StrictCompare(source, target) || Compatible(source, target, category),
            TdsTypeCode.SqlChar => StrictCompare(source, target) || CollationRule(source, target, category, environment),
            TdsTypeCode.NChar => source.Xvt != target.Xvt || source.Length != target.Length || Compatible(source, target, category),
            TdsTypeCode.VarBinary => VarBinaryCase(source, target, exact, category),
            TdsTypeCode.VarChar => VarCharCase(source, target, exact, category, environment),
            TdsTypeCode.NVarChar => WideVarCharCase(source, target, category),
            TdsTypeCode.Text => source.Xvt != target.Xvt || CollationRule(source, target, category, environment),
            TdsTypeCode.UserDefined => UdtCase(source, target, category, environment),
            TdsTypeCode.Xml => source.Xvt != target.Xvt || !environment.CollectionsEqual(source, target) || ((source.Flags ^ target.Flags) & CollectionFlag) != 0 || Compatible(source, target, category),
            0x29 or 0x2a or 0x2b => source.Xvt != target.Xvt || source.Scale != target.Scale || Compatible(source, target, category),
            TdsTypeCode.Table => source.Dword4 != target.Dword4 || source.Word2 != target.Word2 || Compatible(source, target, category),
            0x01 or 0xf2 => true,
            _ => source.Xvt != target.Xvt || Compatible(source, target, category),
        };
    }

    private static bool EncryptedPath(TypeInfo source, TypeInfo target, bool sourceEncrypted, bool targetEncrypted, uint category, IConversionNeedEnvironment environment)
    {
        if (sourceEncrypted != targetEncrypted)
        {
            return true;
        }

        if (IsUntrimmedStringOrBinary(source) || IsUntrimmedStringOrBinary(target))
        {
            return true;
        }

        if (source.Length != target.Length && (source.Length > target.Length || target.Length == Unlimited))
        {
            return true;
        }

        return CastCheck.Check(source, target, false, environment).Verdict != ImplicitCastVerdict || Compatible(source, target, category);
    }

    private static bool NumericCase(TypeInfo source, TypeInfo target, uint category) =>
        source.Xvt is not (0x6a or 0x6c)
        || source.Precision != target.Precision
        || source.Scale != target.Scale
        || Compatible(source, target, category);

    private static bool StrictCompare(TypeInfo source, TypeInfo target) =>
        source.Xvt != target.Xvt || source.Length != target.Length || ((source.Flags ^ target.Flags) & ComparedFlagMask) != 0;

    private static bool VarBinaryCase(TypeInfo source, TypeInfo target, bool exact, uint category)
    {
        if (!exact && source.Xvt == TdsTypeCode.Binary)
        {
            return true;
        }

        if (source.Xvt == TdsTypeCode.VarBinary && source.Dword4 == LongBinaryMarker)
        {
            if (target.Xvt != TdsTypeCode.VarBinary || target.Dword4 != LongBinaryMarker
                || source.Scale != target.Scale
                || SafeConversion.MaxLength(source) != SafeConversion.MaxLength(target))
            {
                return true;
            }
        }
        else if (target.Xvt == TdsTypeCode.VarBinary && target.Dword4 == LongBinaryMarker)
        {
            return true;
        }

        if (source.Xvt is TdsTypeCode.Binary or TdsTypeCode.VarBinary)
        {
            var la = source.Length;
            var lb = target.Length;
            if (la == lb || (la < lb && lb != Unlimited))
            {
                if ((target.Flags & NoTrimFlag) != 0 || lb == Unlimited)
                {
                    return Compatible(source, target, category);
                }
            }
        }

        return StrictCompare(source, target) || Compatible(source, target, category);
    }

    private static bool VarCharCase(TypeInfo source, TypeInfo target, bool exact, uint category, IConversionNeedEnvironment environment)
    {
        if (!exact && source.Xvt == TdsTypeCode.SqlChar)
        {
            return true;
        }

        var strict = true;
        if (source.Xvt is TdsTypeCode.SqlChar or TdsTypeCode.VarChar)
        {
            var la = source.Length;
            var lb = target.Length;
            strict = la > lb || (la < lb && lb == Unlimited);
        }

        if (!strict)
        {
            var lb = target.Length;
            var bounded = (target.Flags & NoTrimFlag) == 0 && lb != Unlimited;
            if (!bounded)
            {
                if (TypeInfoEquality.IsEqualCollation(source, target))
                {
                    return Compatible(source, target, category);
                }

                strict = !SameCodePage(source, target, environment);
                if (!strict)
                {
                    return Compatible(source, target, category);
                }
            }
        }

        return StrictCompare(source, target) || CollationRule(source, target, category, environment);
    }

    private static bool WideVarCharCase(TypeInfo source, TypeInfo target, uint category)
    {
        if (source.Xvt is not (TdsTypeCode.NChar or TdsTypeCode.NVarChar))
        {
            return true;
        }

        if (source.Length > target.Length)
        {
            return true;
        }

        if (source.Length < target.Length && target.Length == Unlimited)
        {
            return true;
        }

        return Compatible(source, target, category);
    }

    private static bool UdtCase(TypeInfo source, TypeInfo target, uint category, IConversionNeedEnvironment environment)
    {
        if (source.Xvt != TdsTypeCode.UserDefined)
        {
            return true;
        }

        if (source.Word2 == target.Word2)
        {
            return TypeIdOf(source) != TypeIdOf(target) || Compatible(source, target, category);
        }

        return !environment.AreUdtsEquivalent(source, target) || Compatible(source, target, category);
    }

    private static uint TypeIdOf(TypeInfo type) =>
        type.Xvt is TdsTypeCode.UserDefined or TdsTypeCode.Table ? type.Dword4 : type.Xvt;

    private static bool CollationRule(TypeInfo source, TypeInfo target, uint category, IConversionNeedEnvironment environment)
    {
        if (TypeInfoEquality.IsEqualCollation(source, target) || SameCodePage(source, target, environment))
        {
            return Compatible(source, target, category);
        }

        return true;
    }

    private static bool SameCodePage(TypeInfo source, TypeInfo target, IConversionNeedEnvironment environment) =>
        source.CollationWord != NoCollation && target.CollationWord != NoCollation
        && environment.CodePageOfCollation(source.CollationWord) == environment.CodePageOfCollation(target.CollationWord);

    private static bool Compatible(TypeInfo source, TypeInfo target, uint category)
    {
        if (category != CollationCategory || !IsNarrowOrWideCharacter(source))
        {
            return false;
        }

        return !TypeInfoEquality.IsEqualCollation(source, target);
    }

    private static bool IsNarrowOrWideCharacter(TypeInfo type) =>
        type.Ordinal is { } o && (ConversionTables.IsString(o) || ConversionTables.IsWideString(o)) || type.Xvt is TdsTypeCode.Text or TdsTypeCode.NText;

    private static bool IsUntrimmedStringOrBinary(TypeInfo type) =>
        (type.Flags & NoTrimFlag) == 0 && type.Xvt is TdsTypeCode.Binary or TdsTypeCode.SqlChar or TdsTypeCode.VarBinary or TdsTypeCode.VarChar;

    private static bool IsEncrypted(TypeInfo type) => (type.Flags & EncryptedFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined;
}
