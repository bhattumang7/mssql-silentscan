namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct DeferredCollationConflict(int FirstCollation, int SecondCollation, uint OperatorCode);

public readonly record struct CastCollationResult(bool Succeeded, int ErrorNumber, AlgTypeInfo Type, DeferredCollationConflict? Deferred);

public static class CastCollationDerivation
{
    public const int CollationConflict = 468;

    public const int UnresolvedCollation = 4191;

    private const byte CoercibleLabel = 1;

    private const byte ImplicitLabel = 2;

    private const byte NoCollationLabel = 3;

    private const byte ExplicitLabel = 4;

    private const byte ClearedFlags = 0xf8;

    private const int NoCollation = -1;

    public static CastCollationResult Derive(AlgTypeInfo current, IReadOnlyList<AlgTypeInfo> operands, bool rejectConflicts, bool raise, uint operatorCode)
    {
        ArgumentNullException.ThrowIfNull(operands);
        byte label = 0;
        var winner = -1;
        var challenger = -1;
        var challengedWinner = -1;
        var conflicting = false;
        for (var index = 0; index < operands.Count; index++)
        {
            var operand = operands[index];
            if (!TypeInfoConstruction.IsCharacterOrEncryptedCharacter(operand.Type))
            {
                continue;
            }

            if (operand.CharacterFlag > label)
            {
                label = operand.CharacterFlag;
                winner = index;
                conflicting = false;
            }
            else if (operand.CharacterFlag == label)
            {
                ArgumentOutOfRangeException.ThrowIfNegative(winner, nameof(operands));
                if (!TypeInfoEquality.IsEqualCollation(operand.Type, operands[winner].Type))
                {
                    conflicting = true;
                    challenger = index;
                    challengedWinner = winner;
                }
            }
        }

        var cleared = (byte)(current.ConversionFlags & ClearedFlags);
        if (label == 0)
        {
            var empty = new TypeInfo(0, 0, 0, 0, 0, 0) { Qword8 = ulong.MaxValue };
            return new CastCollationResult(true, 0, new AlgTypeInfo(empty, cleared, 0), null);
        }

        DeferredCollationConflict? deferred = null;
        switch (label)
        {
            case CoercibleLabel:
            case ImplicitLabel:
                if (conflicting)
                {
                    var raisesNow = rejectConflicts || EncryptionTypeChange.IsNonUnicodeOrEncryptedNonUnicode(current.Type);
                    var first = CollationOf(operands[challenger].Type);
                    var second = CollationOf(operands[challengedWinner].Type);
                    var record = new DeferredCollationConflict(first, second, operatorCode);
                    if (raisesNow)
                    {
                        return new CastCollationResult(false, raise ? CollationConflict : 0, current, record);
                    }

                    deferred = record;
                    label = NoCollationLabel;
                }

                break;
            case NoCollationLabel:
                if (rejectConflicts || EncryptionTypeChange.IsNonUnicodeOrEncryptedNonUnicode(current.Type))
                {
                    var record = new DeferredCollationConflict(NoCollation, NoCollation, operatorCode);
                    return new CastCollationResult(false, raise ? UnresolvedCollation : 0, current, record);
                }

                break;
            case ExplicitLabel:
                if (conflicting)
                {
                    var first = CollationOf(operands[challenger].Type);
                    var second = CollationOf(operands[challengedWinner].Type);
                    var record = new DeferredCollationConflict(first, second, operatorCode);
                    return new CastCollationResult(false, raise ? CollationConflict : 0, current, record);
                }

                break;
            default:
                return new CastCollationResult(false, 0, current, null);
        }

        var type = operands[winner].Type;
        if (label == NoCollationLabel && TypeInfoConstruction.IsCharacterOrEncryptedCharacter(type))
        {
            type = type with { CollationWord = NoCollation };
        }

        return new CastCollationResult(true, 0, new AlgTypeInfo(type, cleared, label), deferred);
    }

    private static int CollationOf(TypeInfo type) => type.Xvt is TdsTypeCode.UserDefined or TdsTypeCode.Xml ? 0 : type.CollationWord;
}
