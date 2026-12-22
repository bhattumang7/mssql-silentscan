using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public enum DominantOperator
{
    Union = 1,
    UnionAll = 2,
    UnionAllOther = 3,
    Case = 4,
    Coalesce = 5,
    NullIf = 6,
    Choose = 7,
    Intersect = 8,
    Except = 9,
    LagLead = 10,
    GreatestLeast = 11,
}

public static class DominantType
{
    public const int XmlCollectionsDiffer = 526;

    public const int NotComparableForDistinct = 5335;

    public const int AllCaseResultsNull = 8133;

    public const int AllCoalesceArgumentsNull = 4127;

    public const int NullIfFirstArgumentNull = 4151;

    private const byte NotNullBit = 1;

    private const byte NoTrimBit = 2;

    private const byte EncryptedBit = 0x10;

    private const byte MarkedBit = 0x40;

    private const byte UntypedCode = 0x1f;

    private const byte LocalLabel = 5;

    private const int DateTimeScale = 3;

    public static bool Derive(
        IReadOnlyList<AlgTypeInfo> inputs,
        IReadOnlyList<RuleConstant?> constants,
        DominantOperator current,
        bool allConstants,
        bool raise,
        IEngineErrorSink errors,
        out AlgTypeInfo result,
        bool setOrdering = false,
        bool comparesVectors = false)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(constants);
        ArgumentNullException.ThrowIfNull(errors);
        if (!Enum.IsDefined(current))
        {
            throw new ArgumentOutOfRangeException(nameof(current));
        }

        RejectEncrypted(inputs);
        result = default;
        var running = inputs[0].Type;
        byte precision = 0;
        var widestScale = 0;
        var allNotNull = true;
        for (var index = 0; index < inputs.Count; index++)
        {
            var element = inputs[index].Type;
            var length = element.Xvt is TdsTypeCode.UserDefined or TdsTypeCode.Xml ? (byte)0 : (byte)SafeConversion.Precision(element);
            if (element.Ordinal is { } ordinal && ConversionTables.IsVariableTime(ordinal))
            {
                widestScale = Math.Max(element.Scale, widestScale);
            }
            else if (element.Xvt == TdsTypeCode.DateTime)
            {
                widestScale = Math.Max(widestScale, DateTimeScale);
            }

            if (constants[index] is { } constant
                && element.Xvt is TdsTypeCode.TinyInt or TdsTypeCode.SmallInt or TdsTypeCode.SqlInt
                && !constant.KeepsTypePrecision)
            {
                length = PrecisionOfConstant(element.Xvt, constant);
            }

            if (running.Xvt == TdsTypeCode.Xml && element.Xvt == TdsTypeCode.Xml && !TypeInfoEquality.IsEqual(element, running, false, false, true))
            {
                if (!raise)
                {
                    return false;
                }

                errors.Report(new EngineError(XmlCollectionsDiffer, 16, 2, NameOf(current)));
            }

            var combined = UnionType.Combine(running, element, precision, length, current != DominantOperator.GreatestLeast, setOrdering);
            running = combined.Type;
            precision = combined.Precision;
            allNotNull &= (element.Flags & NotNullBit) != 0;
        }

        if (running.Ordinal is { } resultOrdinal && ConversionTables.IsVariableTime(resultOrdinal))
        {
            running = TypeInfoConstruction.CreateWithTimeScale(running.Xvt, (running.Flags & NotNullBit) == 0, (byte)widestScale);
        }

        var trims = DominantTrimming(running, inputs);
        if (allConstants && running.Xvt == UntypedCode && !AcceptsAllNull(current, raise, errors))
        {
            return false;
        }

        if (current == DominantOperator.Union && !ComparableTypes.IsComparable(running, comparesVectors, _ => true))
        {
            if (raise)
            {
                errors.Report(new EngineError(NotComparableForDistinct, 16, 1, NameOf(current)));
            }

            return false;
        }

        if (!allNotNull)
        {
            running = running with { Flags = (byte)(running.Flags & ~NotNullBit) };
        }

        if (!trims)
        {
            running = TrimFlagRules.SetNoTrimOff(running);
        }
        else if (running.Ordinal is { } trimmed && trimmed is >= ConversionTables.Binary and <= ConversionTables.NVarChar)
        {
            running = running with { Flags = (byte)(running.Flags | NoTrimBit) };
        }

        byte label = 0;
        if (TypeInfoConstruction.IsCharacterOrEncryptedCharacter(running))
        {
            var seed = new AlgTypeInfo(new TypeInfo(0, 0, 0, 0, 0, 0) { Qword8 = ulong.MaxValue }, 0, LocalLabel);
            var derived = CastCollationDerivation.Derive(seed, inputs, current is DominantOperator.Intersect or DominantOperator.Except or DominantOperator.GreatestLeast, raise, 0);
            if (!derived.Succeeded)
            {
                if (derived.ErrorNumber != 0)
                {
                    errors.Report(new EngineError(derived.ErrorNumber, 16, 1));
                }

                return false;
            }

            running = running with { CollationWord = derived.Type.Type.CollationWord };
            label = derived.Type.CharacterFlag;
        }

        result = new AlgTypeInfo(running, 0, label);
        return true;
    }

    public static bool TrimsAnsi(byte xvt, byte flags)
    {
        if ((flags & NoTrimBit) != 0)
        {
            return true;
        }

        return !IsNarrowStringOrBinary(xvt);
    }

    private static bool DominantTrimming(TypeInfo running, IReadOnlyList<AlgTypeInfo> inputs)
    {
        var any = false;
        foreach (var input in inputs)
        {
            if (input.Type.Ordinal is { } ordinal && ordinal is >= ConversionTables.Binary and <= ConversionTables.NVarChar)
            {
                any |= TrimsAnsi(input.Type.Xvt, input.Type.Flags);
            }
        }

        if (any)
        {
            var forced = TrimFlagRules.SetNoTrimOn(running);
            return TrimsAnsi(forced.Xvt, forced.Flags);
        }

        if (!IsNarrowStringOrBinary(running.Xvt))
        {
            return TrimsAnsi(running.Xvt, running.Flags);
        }

        var encrypted = (running.Flags & EncryptedBit) != 0 && running.Xvt != TdsTypeCode.UserDefined;
        return TrimsAnsi(running.Xvt, encrypted ? running.Flags : (byte)(running.Flags & ~NoTrimBit));
    }

    private static bool IsNarrowStringOrBinary(byte xvt) =>
        xvt is TdsTypeCode.Binary or TdsTypeCode.SqlChar or TdsTypeCode.VarBinary or TdsTypeCode.VarChar;

    private static byte PrecisionOfConstant(byte own, RuleConstant constant)
    {
        if (constant.IsNull)
        {
            return 1;
        }

        var value = own switch
        {
            TdsTypeCode.SqlInt => constant.Value,
            TdsTypeCode.SmallInt => (short)constant.Value,
            _ => (byte)constant.Value,
        };
        return (byte)OperatorRuleDerivation.IntegerConstantPrecision(value);
    }

    private static bool AcceptsAllNull(DominantOperator current, bool raise, IEngineErrorSink errors)
    {
        var number = current switch
        {
            DominantOperator.Coalesce => AllCoalesceArgumentsNull,
            DominantOperator.NullIf => NullIfFirstArgumentNull,
            DominantOperator.Case => AllCaseResultsNull,
            _ => 0,
        };
        if (number == 0)
        {
            return true;
        }

        if (raise)
        {
            errors.Report(new EngineError(number, 16, 1));
        }

        return raise;
    }

    private static void RejectEncrypted(IReadOnlyList<AlgTypeInfo> inputs)
    {
        foreach (var input in inputs)
        {
            if ((input.Type.Flags & EncryptedBit) != 0 && input.Type.Xvt != TdsTypeCode.UserDefined)
            {
                throw new NotSupportedException("dominant type of encrypted inputs");
            }
        }

        if (inputs.Count > 0 && inputs.All(input => (input.Type.Flags & MarkedBit) != 0 && input.Type.Xvt != TdsTypeCode.UserDefined))
        {
            throw new NotSupportedException("combined column classification of a dominant type");
        }
    }

    public static string NameOf(DominantOperator current) => current switch
    {
        DominantOperator.Union => "UNION",
        DominantOperator.UnionAll or DominantOperator.UnionAllOther => "UNION ALL",
        DominantOperator.Case or DominantOperator.Coalesce or DominantOperator.NullIf => "CASE",
        DominantOperator.Choose => "CHOOSE",
        DominantOperator.Intersect => "INTERSECT",
        DominantOperator.Except => "EXCEPT",
        DominantOperator.LagLead => "LAG/LEAD",
        _ => "GREATEST/LEAST",
    };
}
