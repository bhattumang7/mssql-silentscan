using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public static class CastRequirements
{
    private const int OrdinalCount = 37;

    private const byte NarrowTextType = 0x23;

    private const byte WideTextType = 0x63;

    private static readonly byte[] CollationSensitiveTargets = [0x30, 0x34, 0x38, 0x7f, 0x3b, 0x3e, 0x3c, 0x7a, 0x24];

    private static readonly string[] DiscardRows =
    [
        "0000000000000000000000000000000000000",
        "0111110110110000000010000000000000000",
        "0115110110110000000010000000000000000",
        "0111110110110000000010000000000000000",
        "0111110110110000000010000000000000000",
        "0115510110110000000010000000000000000",
        "0000000000000000000000000000000000000",
        "0111110110110000000010000000000000000",
        "0115510110110000000010000000000000000",
        "0000000000000000000000000000000000000",
        "0115510110110000000010000000000000000",
        "0115510110110000000010000000000000000",
        "0000000000001001000000000000000000000",
        "0000000000000400400000000000000000000",
        "0000000000000040040000000000000000000",
        "0000000000001001000000000000000000000",
        "0000000000000400400000000000000000000",
        "0000000000000040040000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0115110110110000000010000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
    ];

    public static bool ConversionDependsOnSourceCollation(TypeInfo source, TypeInfo target)
    {
        if (IsCharacterOrEncryptedCharacter(source) && target.Xvt == TdsTypeCode.SqlVariant)
        {
            return true;
        }

        return EncryptionTypeChange.IsNonUnicodeOrEncryptedNonUnicode(source)
            && (IsCharacterOrEncryptedCharacter(target) || Array.IndexOf(CollationSensitiveTargets, target.Xvt) >= 0);
    }

    public static bool ConvertsWithoutError(TypeInfo source, TypeInfo target, ISafeConversionEnvironment environment)
    {
        if (SafeConversion.Check(source, target, environment))
        {
            return true;
        }

        if (!source.IsCharacter || !target.IsCharacter)
        {
            return false;
        }

        if (CastCheck.IsLargeObject(target))
        {
            return true;
        }

        if (SafeConversion.MaxDataLength(target) < SafeConversion.MaxDataLength(source))
        {
            return false;
        }

        if (source.Xvt is not (NarrowTextType or TdsTypeCode.VarChar or TdsTypeCode.SqlChar))
        {
            return true;
        }

        if (target.Xvt is not (WideTextType or TdsTypeCode.NVarChar or TdsTypeCode.NChar))
        {
            return true;
        }

        return SafeConversion.MaxLength(target) >= 2 * SafeConversion.MaxLength(source);
    }

    public static bool SafeToDiscardForRemote(TypeInfo source, TypeInfo target, Func<TypeInfo, TypeInfo, bool> stringPairRule)
    {
        if (source.Ordinal is not { } from || target.Ordinal is not { } to || from >= OrdinalCount || to >= OrdinalCount)
        {
            return false;
        }

        return DiscardRows[from][to] switch
        {
            '1' => true,
            '4' => stringPairRule(source, target),
            _ => false,
        };
    }

    private static bool IsCharacterOrEncryptedCharacter(TypeInfo type) =>
        type.IsCharacter || ((type.Flags & 0x10) != 0 && type.Xvt != TdsTypeCode.UserDefined && new TypeInfo(type.UnencryptedXvt, 0, 0, 0, 0, 0).IsCharacter);
}
