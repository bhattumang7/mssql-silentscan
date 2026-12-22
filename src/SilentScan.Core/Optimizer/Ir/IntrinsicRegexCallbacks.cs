namespace SilentScan.Core.Optimizer.Ir;

public abstract partial class OperatorRuleDerivation
{
    private const int CaseInsensitiveUtf8Collation = 0x41188;

    private const int TypeRefused = 8116;

    private bool? RegularExpression(IntrinsicCallbackKind kind) => kind switch
    {
        IntrinsicCallbackKind.RegularExpressionCount => RegexSearch(3, 0xd, 0xe),
        IntrinsicCallbackKind.RegularExpressionPosition => RegexSearch(5, 0x15, 0x16),
        IntrinsicCallbackKind.RegularExpressionLike => RegexLike(),
        IntrinsicCallbackKind.RegularExpressionReplace => RegexReplace(),
        IntrinsicCallbackKind.RegularExpressionSubstring => RegexSubstring(),
        _ => null,
    };

    private static bool IsUnlimitedCharacter(TypeInfo type) =>
        IntrinsicTypeShapes.IsUnlimitedNarrow(type) || IntrinsicTypeShapes.IsUnlimitedNational(type);

    private bool RefuseUnlimited(int index, int errorState) =>
        !IsUnlimitedCharacter(Operand(index)) || Report(TypeRefused, errorState);

    private void TargetUnlimitedUtf8(int index)
    {
        var type = Operand(index);
        if (!IsUnlimitedCharacter(type))
        {
            return;
        }

        var collation = IntrinsicTypeShapes.CollationOf(type);
        var target = TypeInfoConstruction.Init(TdsTypeCode.VarChar) with { Length = TypeInfo.UnlimitedLength, Precision = 0, Scale = 0 };
        if (IntrinsicTypeShapes.IsUtf8(collation))
        {
            if (!RegexpUtf8CollationRewriteEnabled)
            {
                return;
            }

            target = target with { CollationWord = collation };
        }
        else
        {
            target = target with
            {
                CollationWord = IntrinsicTypeShapes.IsCaseInsensitive(type.CollationWord) ? CaseInsensitiveUtf8Collation : Utf8Collation,
            };
        }

        Change(index, target, ConvertedBit);
    }

    private bool RegexSearch(int flags, int patternState, int flagsState)
    {
        if (!RefuseUnlimited(1, patternState) || !RefuseUnlimited(flags, flagsState))
        {
            return false;
        }

        TargetUnlimitedUtf8(0);
        return true;
    }

    private bool RegexLike()
    {
        if (!RefuseUnlimited(1, 0xf) || !RefuseUnlimited(2, 0x10))
        {
            return false;
        }

        TargetUnlimitedUtf8(0);
        if (IsUnlimitedCharacter(Operand(0)))
        {
            var source = IntrinsicTypeShapes.CollationOf(Operand(0));
            if (source != IntrinsicTypeShapes.CollationOf(Operand(1)))
            {
                Change(1, IntrinsicTypeShapes.WithCollation(Operand(1), source), ConvertedBit);
            }
        }

        return true;
    }

    private bool RegexReplace()
    {
        SetResultLength(IsUnlimitedCharacter(Operand(0)) ? TypeInfo.UnlimitedLength : LargeLength);
        if (!RefuseUnlimited(1, 0x11))
        {
            return false;
        }

        if (IsUnlimitedCharacter(Operand(2)))
        {
            if (RegexpMaxReplacementEnabled)
            {
                TargetUnlimitedUtf8(2);
                SetResultLength(TypeInfo.UnlimitedLength);
            }
            else if (!Report(TypeRefused, 0x1c))
            {
                return false;
            }
        }

        return RefuseUnlimited(5, 0x12);
    }

    private bool RegexSubstring()
    {
        var source = Operand(0);
        SetResultLength(IsUnlimitedCharacter(source) ? TypeInfo.UnlimitedLength : IntrinsicTypeShapes.MaxBytes(source));
        return RefuseUnlimited(1, 0x13) && RefuseUnlimited(4, 0x14);
    }
}
