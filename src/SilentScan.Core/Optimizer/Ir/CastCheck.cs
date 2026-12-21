using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public interface ICastCheckEnvironment
{
    bool AreUdtsEquivalent(TypeInfo source, TypeInfo target);

    int VectorDimensionCapacity(TypeInfo vector);

    int CodePageOfCollation(int collationWord);
}

public enum CastCheckError
{
    None = 0,
    VectorBaseTypeMismatch = 1,
    VectorDimensionMismatch = 2,
}

public readonly record struct CastCheckResult(int Verdict, EncryptedCastRaise EncryptionReason, CastCheckError Error);

public static class CastCheck
{
    public const int NotAllowed = 0;

    public const int ExplicitOnly = 1;

    public const int ImplicitAllowed = 2;

    private const byte NullTypeCode = 0x1f;

    private const byte VectorTypeCode = TdsTypeCode.VarBinary;

    private const uint VectorMarker = 0xff;

    private const uint IdentifiedTypeThreshold = 0x100;

    private const byte EncryptedFlag = 0x10;

    private const int OrdinalCount = 37;

    private static readonly string[] CastRows =
    [
        "2222222222222222222222222022022222202",
        "0222222220222222222222000020000000000",
        "0222222220222222222222000020000000000",
        "0222222220222222222220000020000000000",
        "0222222220222222222220000020000000000",
        "0222222220222222222222000020000000000",
        "0222222220222222222222000020000000000",
        "0222222220222222222222000020000000000",
        "0222222220222222222222000020000000000",
        "0000000002002222220000000020000000000",
        "0222222220222222222222000020000000000",
        "0222222220222222222222000020000000000",
        "0220022222222222222222020022020111100",
        "0222222222221221222221222022020222202",
        "0222222222221221222221202022020222202",
        "0220022222222222222222020022020111100",
        "0222222222221221222221222022020222202",
        "0222222222221221222221202022020222202",
        "0111111110111221222211000020000222200",
        "0111111110111221222211000020000222200",
        "0222222220222222222222000020000000000",
        "0220022220222202202222020000000000000",
        "0000000000000220220000202000020000000",
        "0000000000002002000002020000000000000",
        "0000000000000220220000202000020000000",
        "0000000000000000000000000200000000000",
        "0111111111111111111110000020000111100",
        "0000000000001111110000000000020000000",
        "0000000000000000000000000000000000000",
        "0000000000001111110000000002020000000",
        "0000000000000000000000000000002000000",
        "0000000000001221222200000020000202200",
        "0000000000001221222200000020000022200",
        "0000000000001221222200000020000222200",
        "0000000000001221222200000020000222200",
        "0000000000000000000000000000000000000",
        "0000000000000110110000000000000000002",
    ];

    public static CastCheckResult Check(TypeInfo from, TypeInfo to, bool raise, ICastCheckEnvironment environment)
    {
        if (IsEncrypted(from) || IsEncrypted(to))
        {
            var verdict = EncryptedCast.Check(from, to, raise, environment.CodePageOfCollation, out var reason);
            return new CastCheckResult(verdict, reason, CastCheckError.None);
        }

        if (from.Xvt == TdsTypeCode.Xml)
        {
            return CheckFromCollection(from, to, environment);
        }

        if (from.Xvt == TdsTypeCode.UserDefined)
        {
            return CheckFromUserDefined(from, to, environment);
        }

        return CheckGeneral(from, to, environment);
    }

    public static bool IsLargeObject(TypeInfo type) =>
        type.Length == TypeInfo.UnlimitedLength
        || (type.Ordinal is { } ordinal && ConversionTables.IsLargeObject(ordinal));

    public static bool IsVector(TypeInfo type) => type.Xvt == VectorTypeCode && type.Dword4 == VectorMarker;

    private static CastCheckResult CheckFromCollection(TypeInfo from, TypeInfo to, ICastCheckEnvironment environment)
    {
        if (to.Xvt == TdsTypeCode.Xml)
        {
            if (from.CollectionWord10 == 0 || to.CollectionWord10 == 0 || TypeInfoEquality.IsEqualCollection(from, to))
            {
                return Plain(Lookup(from.Xvt, to.Xvt));
            }

            return Plain(ExplicitOnly);
        }

        if (to.Xvt == TdsTypeCode.UserDefined)
        {
            return from.CollectionWord10 != 0 ? Plain(NotAllowed) : CheckIdentifiedTypes(from, to);
        }

        return CheckGeneral(from, to, environment);
    }

    private static CastCheckResult CheckFromUserDefined(TypeInfo from, TypeInfo to, ICastCheckEnvironment environment)
    {
        if (to.Xvt == TdsTypeCode.UserDefined)
        {
            return Plain(environment.AreUdtsEquivalent(from, to) ? ImplicitAllowed : NotAllowed);
        }

        return to.Xvt == TdsTypeCode.Xml ? CheckIdentifiedTypes(from, to) : CheckGeneral(from, to, environment);
    }

    private static CastCheckResult CheckIdentifiedTypes(TypeInfo from, TypeInfo to)
    {
        if (to.Xvt == TdsTypeCode.Xml && to.CollectionWord10 != 0)
        {
            return Plain(NotAllowed);
        }

        if (from.Xvt == TdsTypeCode.UserDefined && from.Dword4 <= IdentifiedTypeThreshold)
        {
            return Plain(NotAllowed);
        }

        if (to.Xvt == TdsTypeCode.UserDefined && to.Dword4 <= IdentifiedTypeThreshold)
        {
            return Plain(NotAllowed);
        }

        return Plain(Lookup(from.Xvt, to.Xvt));
    }

    private static CastCheckResult CheckGeneral(TypeInfo from, TypeInfo to, ICastCheckEnvironment environment)
    {
        if (IsLargeObject(from) && to.Xvt == TdsTypeCode.SqlVariant)
        {
            return Plain(NotAllowed);
        }

        if (IsVector(from))
        {
            return CheckFromVector(from, to, environment);
        }

        if (IsVector(to))
        {
            return Plain(IsNullOrStringOrJson(from) ? ImplicitAllowed : NotAllowed);
        }

        return Plain(Lookup(from.Xvt, to.Xvt));
    }

    private static CastCheckResult CheckFromVector(TypeInfo from, TypeInfo to, ICastCheckEnvironment environment)
    {
        if (!IsVector(to))
        {
            return Plain(IsStringOrWideString(to) || to.Xvt == TdsTypeCode.Json ? ImplicitAllowed : NotAllowed);
        }

        if (VectorBaseScale(from) != VectorBaseScale(to))
        {
            return new CastCheckResult(ImplicitAllowed, EncryptedCastRaise.None, CastCheckError.VectorBaseTypeMismatch);
        }

        return environment.VectorDimensionCapacity(from) == environment.VectorDimensionCapacity(to)
            ? Plain(ImplicitAllowed)
            : new CastCheckResult(ImplicitAllowed, EncryptedCastRaise.None, CastCheckError.VectorDimensionMismatch);
    }

    private static int VectorBaseScale(TypeInfo type) => type.Xvt is TdsTypeCode.UserDefined or TdsTypeCode.Xml ? 0 : type.Scale;

    private static bool IsNullOrStringOrJson(TypeInfo type) =>
        type.Xvt is 0x00 or NullTypeCode or TdsTypeCode.Json || IsStringOrWideString(type);

    private static bool IsStringOrWideString(TypeInfo type) =>
        type.Ordinal is { } ordinal && (ConversionTables.IsString(ordinal) || ConversionTables.IsWideString(ordinal));

    private static CastCheckResult Plain(int verdict) => new(verdict, EncryptedCastRaise.None, CastCheckError.None);

    private static int Lookup(byte fromXvt, byte toXvt)
    {
        var from = new TypeInfo(fromXvt, 0, 0, 0, 0, 0).Ordinal;
        var to = new TypeInfo(toXvt, 0, 0, 0, 0, 0).Ordinal;
        return from is { } f && to is { } t && f < OrdinalCount && t < OrdinalCount ? CastRows[f][t] - '0' : NotAllowed;
    }

    private static bool IsEncrypted(TypeInfo type) => (type.Flags & EncryptedFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined;
}
