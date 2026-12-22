namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct EncryptionMetadata(long Identity, int KeyId, ushort KeyWord, byte Kind, byte Algorithm, byte Detail, byte Flags, byte EffectiveKind)
{
    public const byte FlaggedBit = 0x01;

    public const byte RichBit = 0x04;

    public const byte PlaintextKind = 0;

    public const byte DeterministicKind = 1;

    public const byte RandomizedKind = 2;

    private const byte EncryptedFlag = 0x10;

    private const byte WeakFlag = 0x40;

    private const byte EnclaveBit = 0x80;

    private const byte RandomizedWithOperations = 4;

    public static EncryptionMetadata Plaintext { get; } = new(-1, 0, 0, PlaintextKind, 0, 0, FlaggedBit, PlaintextKind);

    public static EncryptionMetadata Randomized { get; } = Plaintext with { Kind = RandomizedKind, EffectiveKind = RandomizedKind };

    public static EncryptionMetadata Deterministic { get; } = Plaintext with { Kind = DeterministicKind, EffectiveKind = DeterministicKind };

    public static EncryptionMetadata RandomizedForQueries { get; } = Randomized with { Flags = FlaggedBit | RichBit, EffectiveKind = RandomizedWithOperations };

    public static EncryptionMetadata RandomizedForRichComparison { get; } = Randomized with { Flags = FlaggedBit | RichBit, EffectiveKind = 5 };

    public static EncryptionMetadata Variable { get; } = Randomized;

    public bool IsFlagged => (Flags & FlaggedBit) != 0;

    public bool IsEncrypted => !IsFlagged && Kind != PlaintextKind;

    public static EncryptionMetadata FromType(TypeInfo type)
    {
        var encrypted = (type.Flags & EncryptedFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined;
        var kind = (byte)((type.EncryptionByte1A >> 4) & 7);
        var flags = (byte)(((type.Flags & WeakFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined ? FlaggedBit : 0) | ((type.EncryptionByte1A & EnclaveBit) != 0 ? RichBit : 0));
        var effective = (flags & RichBit) != 0 && kind == RandomizedKind ? RandomizedWithOperations : kind;
        return new EncryptionMetadata(
            encrypted ? unchecked((long)type.Qword8) : -1,
            encrypted ? type.Word2 : 0,
            type.EncryptionWord18,
            kind,
            (byte)(type.EncryptionByte1A & 0xf),
            1,
            flags,
            (byte)effective);
    }
}

public readonly record struct EncryptionMeet(int Code, EncryptionMetadata Result)
{
    public const int Success = 1;

    public const int WeakOrderViolated = 2;

    private const int KindDiffers = 4;

    private const int KeyWordDiffers = 8;

    private const int DetailDiffers = 0x10;

    private const int IdentityDiffers = 0x20;

    private const int AlgorithmDiffers = 0x40;

    private const int KeyIdDiffers = 0x80;

    public bool Succeeded => Code == Success;

    public static EncryptionMeet Of(EncryptionMetadata a, EncryptionMetadata b, bool richRules)
    {
        if (richRules && ((a.Flags | b.Flags) & EncryptionMetadata.RichBit) != 0)
        {
            return OfRich(a, b);
        }

        if (a.Kind != EncryptionMetadata.PlaintextKind)
        {
            return a.Kind == b.Kind && IsExact(a, b) ? new EncryptionMeet(Success, a) : Weak(a, b);
        }

        if (b.Kind != EncryptionMetadata.PlaintextKind || a.IsFlagged != b.IsFlagged)
        {
            return Weak(a, b);
        }

        return new EncryptionMeet(Success, a);
    }

    public static bool IsWeaker(int level, int other) => level != other && level switch
    {
        5 => other == 2,
        0 => true,
        1 => other is 2 or 4 or 5,
        4 => other is 1 or 2 or 5,
        _ => false,
    };

    private static EncryptionMeet OfRich(EncryptionMetadata a, EncryptionMetadata b)
    {
        if (RichEqual(a, b))
        {
            return new EncryptionMeet(Success, a);
        }

        if (!a.IsFlagged && !b.IsFlagged)
        {
            return new EncryptionMeet(Mismatch(a, b), EncryptionMetadata.Plaintext);
        }

        if (!a.IsFlagged)
        {
            return IsWeaker(b.EffectiveKind, a.EffectiveKind) ? new EncryptionMeet(WeakOrderViolated, EncryptionMetadata.Plaintext) : new EncryptionMeet(Success, a);
        }

        if (!b.IsFlagged)
        {
            return IsWeaker(a.EffectiveKind, b.EffectiveKind) ? new EncryptionMeet(WeakOrderViolated, EncryptionMetadata.Plaintext) : new EncryptionMeet(Success, b);
        }

        var (x, y) = a.EffectiveKind is 4 or 5 ? (a.EffectiveKind, b.EffectiveKind) : (b.EffectiveKind, a.EffectiveKind);
        var level = x switch
        {
            5 => y == 2 ? 5 : y,
            4 => y < 2 ? 0 : 4,
            _ => y is 0 or 4 ? 0 : x,
        };
        var kind = (byte)(level < 2 ? level : 2);
        return new EncryptionMeet(Success, EncryptionMetadata.Plaintext with { Kind = kind, EffectiveKind = (byte)level });
    }

    private static bool RichEqual(EncryptionMetadata a, EncryptionMetadata b) =>
        a.Kind == 0
            ? b.Kind == 0 && a.IsFlagged == b.IsFlagged
            : a.Kind == b.Kind && IsExact(a, b);

    private static bool IsExact(EncryptionMetadata a, EncryptionMetadata b) =>
        a.Algorithm == b.Algorithm && a.KeyWord == b.KeyWord && a.Detail == b.Detail && a.Identity == b.Identity && a.KeyId == b.KeyId && a.IsFlagged == b.IsFlagged;

    private static EncryptionMeet Weak(EncryptionMetadata a, EncryptionMetadata b)
    {
        if (!a.IsFlagged)
        {
            if (!b.IsFlagged)
            {
                return new EncryptionMeet(Mismatch(a, b), EncryptionMetadata.Plaintext);
            }

            return b.Kind >= a.Kind ? new EncryptionMeet(Success, a) : new EncryptionMeet(WeakOrderViolated, EncryptionMetadata.Plaintext);
        }

        if (!b.IsFlagged)
        {
            return a.Kind < b.Kind ? new EncryptionMeet(WeakOrderViolated, EncryptionMetadata.Plaintext) : new EncryptionMeet(Success, b);
        }

        var weakest = Math.Min(a.Kind, b.Kind);
        return new EncryptionMeet(Success, EncryptionMetadata.Plaintext with { Kind = (byte)weakest, EffectiveKind = (byte)weakest });
    }

    private static int Mismatch(EncryptionMetadata a, EncryptionMetadata b) =>
        (a.Kind != b.Kind ? KindDiffers : 0)
        | (a.KeyWord != b.KeyWord ? KeyWordDiffers : 0)
        | (a.Algorithm != b.Algorithm ? AlgorithmDiffers : 0)
        | (a.KeyId != b.KeyId ? KeyIdDiffers : 0)
        | (a.Detail != b.Detail ? DetailDiffers : 0)
        | (a.Identity != b.Identity ? IdentityDiffers : 0);
}

public static class EncryptionDeduction
{
    public const int Less = 1;

    public const int Equal = 2;

    public const int LessOrEqual = 3;

    public const int Greater = 4;

    public const int GreaterOrEqual = 6;

    public const int Like = 0x1ad;

    public const int NotEqual = 5;

    public const int IsNotNull = 0x25;

    public const int IsNull = 0x42;

    public const int Grouped = 0xc0;

    public static EncryptionMetadata ForCompare(int kind, bool leftIsNull, bool rightIsNull, bool optionsRestrict, bool richEnabled)
    {
        var anyNull = leftIsNull || rightIsNull;
        return kind switch
        {
            Equal or NotEqual => anyNull ? EncryptionMetadata.Randomized
                : !optionsRestrict && richEnabled ? EncryptionMetadata.RandomizedForRichComparison
                : EncryptionMetadata.Deterministic,
            IsNotNull or IsNull or Grouped => anyNull ? EncryptionMetadata.Randomized : EncryptionMetadata.Deterministic,
            8 or 0x10 or 0x18 or 0x20 or 0x40 => EncryptionMetadata.Randomized,
            1 or 3 or 4 or 6 or 0x100 or 0x200 or 0x400 => !optionsRestrict && richEnabled ? EncryptionMetadata.RandomizedForQueries : EncryptionMetadata.Plaintext,
            _ => EncryptionMetadata.Plaintext,
        };
    }

    public const int UnificationError = 33277;

    public static int CompareOperands(EncryptionMetadata column, EncryptionMetadata variable, EncryptionMetadata strongest)
    {
        var unified = EncryptionMeet.Of(column, variable, true);
        if (!unified.Succeeded)
        {
            return UnificationError;
        }

        return EncryptionMeet.Of(unified.Result, strongest, true).Succeeded ? 0 : UnificationError;
    }
}
