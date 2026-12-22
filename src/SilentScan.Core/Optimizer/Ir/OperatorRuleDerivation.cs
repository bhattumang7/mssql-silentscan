using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct RuleConstant(bool KeepsTypePrecision, bool IsNull, int Value, byte Tag = 0, string? Text = null, int ByteLength = 0);

public sealed record RuleOperand(TypeInfo Type, byte Coercibility, int ClassNo, bool IsVariable = false, RuleConstant? Constant = null)
{
    public RuleConstant? Constant { get; set; } = Constant;

    public bool ColumnSupportsFileFunctions { get; init; }

    public bool IsConstant => ClassNo == ScalarClassNo.Constant;

    public bool IsColumnReference => ClassNo == ScalarClassNo.Identifier && !IsVariable;

    public string? TableName { get; init; }

    public string? ColumnName { get; init; }

    public RuleConstant Folded => Constant ?? throw new InvalidOperationException("The constant operand has no value.");
}

public readonly record struct RuleOperator(int ClassNo, int Kind, int IntrinsicId, uint LabelCode);

public readonly record struct OperatorRule(ushort FirstParameter, byte ParameterCount, byte ResultTypeCode, byte PairMode, byte ConvertsUnlimited, byte NullabilityMode, byte CollationFlags, byte Callback)
{
    public const int Count = 1147;

    private const int Width = 9;

    public static OperatorRule At(int rule)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(rule);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(rule, Count);
        var row = OperatorRuleData.Rows.Slice(rule * Width, Width);
        return new OperatorRule((ushort)(row[0] | (row[1] << 8)), row[2], row[3], row[4], row[5], row[6], row[7], row[8]);
    }
}

public abstract partial class OperatorRuleDerivation(RuleOperator expression, IReadOnlyList<RuleOperand> operands, IEngineErrorSink errors)
{
    public const int NoRuleForEncryptedOperand = 33276;

    public const int InvalidOperandDataType = 8116;

    public const int LargeObjectCallback = 1;

    public const int XmlCallback = 2;

    public const int JsonCallback = 3;

    public const int NumericCallback = 4;

    public const int SmallIntegerCallback = 5;

    public const int UnicodeStringCallback = 6;

    public const int FullMatch = 4;

    private const byte UntypedCode = 0x1f;

    private const byte NotNullBit = 1;

    private const byte NoTrimBit = 2;

    private const byte ForceTrimBit = 4;

    private const byte EncryptedBit = 0x10;

    private const byte CastBit = 2;

    private const byte LocalLabel = 5;

    private const uint VectorMarker = 0xff;

    private const uint NullTestKind = 0x25;

    private const uint NullTestNegatedKind = 0x42;

    private const ushort WideHeldLength = 0x1f40;

    public TypeInfo ResultType { get; set; }

    public byte ResultCoercibility { get; set; }

    public DeferredCollationConflict? DeferredConflict { get; private set; }

    public IReadOnlyList<AlgTypeInfo> Elements => _elements;

    private AlgTypeInfo[] _elements = [];

    protected abstract bool AnsiNullsOn { get; }

    protected abstract bool AnsiPaddingOn { get; }

    protected abstract int CompatibilityLevel { get; }

    protected abstract bool SessionAllowsVectorComparison { get; }

    protected abstract int DefaultCollationWord { get; }

    protected abstract IImplicitConversionEnvironment CompileTimeEnvironment { get; }

    protected abstract IConversionTargetEnvironment ConversionEnvironment(int? operandIndex);

    protected abstract bool AggregateAnswers(int question);

    protected abstract bool TryCastOperand(int index, AlgTypeInfo target, bool raise);

    public bool Derive(int firstRule, int ruleCount, bool raise)
    {
        _elements = new AlgTypeInfo[operands.Count];
        var best = 0;
        var bestScore = 0;
        var bestRule = 0;
        var score = 0;
        for (var rule = firstRule; rule - firstRule < ruleCount; rule++)
        {
            var code = Matches(rule, ref score);
            if (code == FullMatch)
            {
                var row = OperatorRule.At(rule);
                return DeriveTargetTypes(row, raise) && DeriveResult(row, raise) && PerformCasts(raise);
            }

            if (code > best)
            {
                best = code;
                bestScore = score;
                bestRule = rule;
            }
            else if (code == best && code == 3 && score > bestScore)
            {
                bestScore = score;
                bestRule = rule;
            }
        }

        foreach (var operand in operands)
        {
            if ((operand.Type.Flags & EncryptedBit) != 0 && operand.Type.Xvt != TdsTypeCode.UserDefined)
            {
                errors.Report(new EngineError(NoRuleForEncryptedOperand, null, 3));
                break;
            }
        }

        if (raise)
        {
            ReportNoMatch(best, bestScore, bestRule);
        }

        return false;
    }

    public int Matches(int rule, ref int score)
    {
        var row = OperatorRule.At(rule);
        var expected = row.ParameterCount;
        if (operands.Count != expected)
        {
            score = operands.Count >= expected ? 1 : 0;
            return 1;
        }

        if (expected == 0)
        {
            return FullMatch;
        }

        var any = 0;
        var firstMatched = false;
        score = 0;
        if (row.PairMode == 0)
        {
            for (var index = 0; index < expected; index++)
            {
                var parameter = row.FirstParameter + index;
                if (!ParameterMatches(operands[index].Type, parameter))
                {
                    continue;
                }

                CheckPosition(index);
                score++;
                if (AcceptsAny(parameter))
                {
                    any++;
                }

                if (index == 0)
                {
                    firstMatched = true;
                }
            }
        }
        else if (!IsInvalidVectorOperation())
        {
            var parameter = row.FirstParameter;
            var swapped = 0;
            var swappedAny = 0;
            if (ParameterMatches(operands[0].Type, parameter))
            {
                score++;
                if (AcceptsAny(parameter))
                {
                    any = 1;
                }
            }

            if (ParameterMatches(operands[1].Type, parameter + 1))
            {
                score++;
                if (AcceptsAny(parameter + 1))
                {
                    any++;
                }
            }

            if (ParameterMatches(operands[1].Type, parameter))
            {
                swapped = 1;
                if (AcceptsAny(parameter))
                {
                    swappedAny = 1;
                }
            }

            if (ParameterMatches(operands[0].Type, parameter + 1))
            {
                swapped++;
                if (AcceptsAny(parameter + 1))
                {
                    swappedAny++;
                }
            }

            if (score < swapped)
            {
                score = swapped;
                any = swappedAny;
            }

            firstMatched = score > 0;
        }

        if (score == expected)
        {
            return FullMatch;
        }

        if (score == any)
        {
            return 2;
        }

        if (firstMatched)
        {
            score += 0x64;
        }

        return 3;
    }

    public bool ParameterMatches(TypeInfo operand, int parameter)
    {
        var list = ParameterRow(parameter);
        var listed = OperatorRuleData.Parameters[list + 2];
        if (listed == 0)
        {
            return true;
        }

        var start = OperatorRuleData.Parameters[list] | (OperatorRuleData.Parameters[list + 1] << 8);
        for (var entry = 0; entry < listed; entry++)
        {
            var code = OperatorRuleData.ParameterTypes[(start + entry) * 2];
            var convertible = OperatorRuleData.ParameterTypes[((start + entry) * 2) + 1];
            var candidate = ConversionTargetType.StandInType(code, operand);
            if (operand.Xvt == code || MatchesClass(operand, code))
            {
                return true;
            }

            if (convertible == 0)
            {
                continue;
            }

            if ((operand.Flags & EncryptedBit) != 0 && operand.Xvt != TdsTypeCode.UserDefined)
            {
                continue;
            }

            if (ImplicitConversionCheck.Check(operand, candidate, false, false, new CompileTimeView(CompileTimeEnvironment)).Allowed)
            {
                return true;
            }
        }

        return false;
    }

    public bool IsInvalidVectorOperation()
    {
        var first = operands[0].Type;
        var second = operands[1].Type;
        var firstVector = CastCheck.IsVector(first);
        var secondVector = CastCheck.IsVector(second);
        if (firstVector && !secondVector)
        {
            return second.Xvt != UntypedCode || !IsNullTest();
        }

        if (firstVector && secondVector
            && first.Scale == second.Scale
            && CompileTimeEnvironment.VectorDimensionCapacity(second) == CompileTimeEnvironment.VectorDimensionCapacity(first)
            && SessionAllowsVectorComparison
            && expression.ClassNo == ScalarClassNo.Comparison
            && IsEqualComparison((uint)expression.Kind))
        {
            return false;
        }

        if (firstVector != secondVector)
        {
            return first.Xvt != UntypedCode || !IsNullTest();
        }

        return firstVector;
    }

    public static bool IsEqualComparison(uint kind) => kind is 2 or 5 or NullTestKind or NullTestNegatedKind;

    public static byte FinalizeParameterType(byte target, byte own, byte other)
    {
        switch (target)
        {
            case TdsTypeCode.Numeric:
                if (IsNumericCode(own))
                {
                    return own;
                }

                return other == TdsTypeCode.SqlDecimal ? TdsTypeCode.SqlDecimal : TdsTypeCode.Numeric;
            case TdsTypeCode.Binary:
                return own == TdsTypeCode.Binary ? TdsTypeCode.Binary : TdsTypeCode.VarBinary;
            case TdsTypeCode.SqlChar:
                return own is TdsTypeCode.SqlChar or TdsTypeCode.NChar ? TdsTypeCode.SqlChar : TdsTypeCode.VarChar;
            case TdsTypeCode.NChar:
                return own is TdsTypeCode.SqlChar or TdsTypeCode.NChar ? TdsTypeCode.NChar : TdsTypeCode.NVarChar;
            default:
                return target;
        }
    }

    public static byte FinalizeResultType(byte code, IReadOnlyList<AlgTypeInfo> elements, bool arithmetic)
    {
        ArgumentNullException.ThrowIfNull(elements);
        if (elements.Count == 0)
        {
            return code;
        }

        var first = elements[0].Type;
        switch (code)
        {
            case TdsTypeCode.Numeric:
                if (arithmetic)
                {
                    return first.Xvt == TdsTypeCode.SqlDecimal && elements[1].Type.Xvt == TdsTypeCode.SqlDecimal ? TdsTypeCode.SqlDecimal : TdsTypeCode.Numeric;
                }

                return first.Xvt == TdsTypeCode.SqlDecimal ? TdsTypeCode.SqlDecimal : TdsTypeCode.Numeric;
            case TdsTypeCode.Binary:
                return IsVariable(first) ? TdsTypeCode.VarBinary : TdsTypeCode.Binary;
            case TdsTypeCode.SqlChar:
                return IsVariable(first) ? TdsTypeCode.VarChar : TdsTypeCode.SqlChar;
            case TdsTypeCode.NChar:
                return IsVariable(first) ? TdsTypeCode.NVarChar : TdsTypeCode.NChar;
            default:
                return code;
        }
    }

    public static bool IsVariable(TypeInfo type)
    {
        if (type.Xvt == TdsTypeCode.UserDefined)
        {
            return (type.Flags & EncryptedBit) == 0;
        }

        return type.Ordinal is 15 or 16 or 17 or 22 or 23 or 24 or 26 or 27 or 29 or 30 or 35 or 36;
    }

    public static int IntegerConstantPrecision(int value)
    {
        var magnitude = value < 0 ? unchecked((uint)-value) : (uint)value;
        if (magnitude >= 10000)
        {
            if (magnitude >= 100000000)
            {
                return magnitude >= 1000000000 ? 10 : 9;
            }

            if (magnitude >= 1000000)
            {
                return magnitude >= 10000000 ? 8 : 7;
            }

            return unchecked((uint)value) >= 100000 ? 6 : 5;
        }

        if (magnitude >= 100)
        {
            return magnitude >= 1000 ? 4 : 3;
        }

        return magnitude >= 10 ? 2 : 1;
    }

    public bool ConvertOperand(byte target, int index, bool unlimited, bool raise)
    {
        var element = _elements[index];
        if (target == 0)
        {
            if (!unlimited || !HeldStringLength.IsUnlimitedStringOrBinary(element.Type))
            {
                return true;
            }

            target = element.Type.Xvt;
        }

        var precision = ConstantPrecision(element.Type.Xvt, index);
        var other = UntypedCode;
        if (expression.ClassNo is ScalarClassNo.Arithmetic or ScalarClassNo.Comparison && operands.Count == 2)
        {
            other = operands[1 - index].Type.Xvt;
        }

        var finalized = FinalizeParameterType(target, element.Type.Xvt, other);
        var collation = ConversionTargetType.NoCollationOverride;
        if (expression.ClassNo == ScalarClassNo.Comparison && operands.Count == 2)
        {
            var child = operands[index];
            var peer = operands[1 - index].Type;
            if (child.ClassNo == ScalarClassNo.Constant && child.Type.Xvt == UntypedCode && IsStringOrEncryptedString(peer))
            {
                collation = peer.Xvt is TdsTypeCode.UserDefined or TdsTypeCode.Xml ? 0 : (uint)peer.CollationWord;
            }
        }

        var keepPadding = expression.ClassNo == ScalarClassNo.Intrinsic && CompatibilityLevel < 100 && expression.IntrinsicId == 0x178;
        var options = new ConversionTargetOptions(raise, precision, keepPadding, unlimited, collation)
        {
            NamesTableColumn = operands[index].ColumnName is not null,
        };
        var result = ConversionTargetType.Convert(element, finalized, options, ConversionEnvironment(index));
        _elements[index] = result.Type;
        if (result.ErrorNumber != 0)
        {
            var operand = operands[index];
            errors.Report(ConversionErrorReport.Create(result.ErrorNumber, element.Type, result.Target, operand.TableName, operand.ColumnName, LineNumber));
        }

        return result.Succeeded;
    }

    public bool DeriveResult(OperatorRule row, bool raise)
    {
        var nullable = IsResultNullable(row.NullabilityMode);
        var arithmetic = expression.ClassNo == ScalarClassNo.Arithmetic && operands.Count == 2;
        var code = FinalizeResultType(row.ResultTypeCode, _elements, arithmetic);
        if (code is TdsTypeCode.SqlChar or TdsTypeCode.VarChar or TdsTypeCode.Text or TdsTypeCode.NChar or TdsTypeCode.NVarChar or TdsTypeCode.NText)
        {
            ResultType = WithNullability(TypeInfoConstruction.Init(code) with { Length = WideHeldLength, CollationWord = DefaultCollationWord }, nullable);
            ResultCoercibility = 1;
        }
        else if (code is TdsTypeCode.Binary or TdsTypeCode.VarBinary)
        {
            ResultType = WithNullability(TypeInfoConstruction.Init(code) with { Length = WideHeldLength }, nullable);
            ResultCoercibility = 0;
        }
        else if (code == TdsTypeCode.Xml)
        {
            if (TryUnifyXml(_elements, nullable, out var unified))
            {
                ResultType = unified;
                ResultCoercibility = 0;
            }
        }
        else
        {
            ResultType = TypeInfoConstruction.Create(code, nullable);
            ResultCoercibility = 0;
        }

        ApplyResultTrimming();
        if (!DeriveCollation(row.CollationFlags, raise))
        {
            return false;
        }

        return row.Callback == 0 || RunCallback(row.Callback, raise);
    }

    private byte ConstantPrecision(byte own, int index)
    {
        if (own is not (TdsTypeCode.TinyInt or TdsTypeCode.SmallInt or TdsTypeCode.SqlInt))
        {
            return 0;
        }

        if (operands[index].Constant is not { } constant || constant.KeepsTypePrecision)
        {
            return 0;
        }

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
        return (byte)IntegerConstantPrecision(value);
    }

    private bool DeriveTargetTypes(OperatorRule row, bool raise)
    {
        for (var index = 0; index < row.ParameterCount; index++)
        {
            _elements[index] = new AlgTypeInfo(operands[index].Type, 0, operands[index].Coercibility);
        }

        var unlimited = row.ConvertsUnlimited != 0;
        var first = (int)row.FirstParameter;
        if (row.PairMode != 0 && ParameterMatches(operands[1].Type, first) && ParameterMatches(operands[0].Type, first + 1))
        {
            return ConvertOperand(TargetOf(first), 1, unlimited, raise) && ConvertOperand(TargetOf(first + 1), 0, unlimited, raise);
        }

        for (var index = 0; index < row.ParameterCount; index++)
        {
            if (!ConvertOperand(TargetOf(first + index), index, unlimited, raise))
            {
                return false;
            }
        }

        return true;
    }

    private bool PerformCasts(bool raise)
    {
        for (var index = 0; index < operands.Count; index++)
        {
            if ((_elements[index].ConversionFlags & CastBit) != 0 && !TryCastOperand(index, _elements[index], raise))
            {
                return false;
            }
        }

        return true;
    }

    private void CheckPosition(int index)
    {
        if (ChecksBinaryOperand())
        {
            var type = operands[index].Type;
            if (type.Ordinal is { } ordinal && ConversionTables.IsBinary(ordinal) && !(type.Xvt == TdsTypeCode.VarBinary && type.Dword4 == VectorMarker))
            {
                errors.Report(new EngineError(InvalidOperandDataType, null, 5));
            }

            return;
        }

        if (!CastCheck.IsVector(operands[index].Type))
        {
            return;
        }

        if (expression.ClassNo == ScalarClassNo.Intrinsic && expression.IntrinsicId == 0x18e)
        {
            return;
        }

        if (expression.ClassNo == ScalarClassNo.Aggregate && (AggregateAnswers(4) || AggregateAnswers(0x24)))
        {
            return;
        }

        errors.Report(new EngineError(InvalidOperandDataType, null, 6));
    }

    private bool ChecksBinaryOperand()
    {
        if (expression.ClassNo == ScalarClassNo.Intrinsic && expression.IntrinsicId is 0x275 or 0x276 or 0x277 or 0x27a or 0x27b or 0x27d)
        {
            return true;
        }

        return expression.ClassNo == ScalarClassNo.Aggregate && (AggregateAnswers(0x44) || AggregateAnswers(0x49));
    }

    private bool IsNullTest() => expression.ClassNo == ScalarClassNo.Comparison && (uint)expression.Kind is NullTestNegatedKind or NullTestKind;

    private static int ParameterRow(int parameter) => OperatorRuleData.ParameterIndexes[parameter] * 4;

    private static bool AcceptsAny(int parameter) => OperatorRuleData.Parameters[ParameterRow(parameter) + 2] == 0;

    private static byte TargetOf(int parameter) => OperatorRuleData.Parameters[ParameterRow(parameter) + 3];

    private static bool MatchesClass(TypeInfo operand, byte code)
    {
        if (operand.Ordinal is not { } ordinal)
        {
            return false;
        }

        return code switch
        {
            TdsTypeCode.Numeric => ordinal is ConversionTables.Decimal or ConversionTables.Numeric,
            TdsTypeCode.Binary => ConversionTables.IsBinary(ordinal),
            TdsTypeCode.SqlChar => ConversionTables.IsString(ordinal),
            TdsTypeCode.NChar => ConversionTables.IsWideString(ordinal),
            _ => false,
        };
    }

    private static bool IsNumericCode(byte xvt) => xvt is TdsTypeCode.SqlDecimal or TdsTypeCode.Numeric;

    private static bool IsNarrowStringCode(byte xvt) => xvt is TdsTypeCode.SqlChar or TdsTypeCode.VarChar or TdsTypeCode.NChar or TdsTypeCode.NVarChar;

    private static bool IsStringOrEncryptedString(TypeInfo type) =>
        IsNarrowStringCode(type.Xvt) || ((type.Flags & EncryptedBit) != 0 && type.Xvt != TdsTypeCode.UserDefined && IsNarrowStringCode(type.UnencryptedXvt));

    private static TypeInfo WithNullability(TypeInfo type, bool nullable) =>
        nullable ? type : type with { Flags = (byte)(type.Flags | NotNullBit) };

    private bool IsResultNullable(byte mode) => mode switch
    {
        0 => false,
        1 => _elements.Any(element => (element.Type.Flags & NotNullBit) == 0),
        _ => true,
    };

    public static bool TryUnifyXml(IReadOnlyList<AlgTypeInfo> elements, bool nullable, out TypeInfo result)
    {
        ArgumentNullException.ThrowIfNull(elements);
        var found = false;
        var unified = TypeInfoConstruction.Init(0);
        foreach (var element in elements)
        {
            if (element.Type.Xvt != TdsTypeCode.Xml)
            {
                continue;
            }

            if (found && !TypeInfoEquality.IsEqual(unified, element.Type, false, false, true))
            {
                result = default;
                return false;
            }

            found = true;
            unified = element.Type;
        }

        result = found ? unified : TypeInfoConstruction.Create(TdsTypeCode.Xml, nullable);
        return true;
    }

    private void ApplyResultTrimming()
    {
        var result = ResultType;
        if (IsTrimmable(result.Xvt))
        {
            var ansiTrim = false;
            var forceTrim = true;
            var any = false;
            foreach (var element in _elements)
            {
                if (!IsTrimmable(element.Type.Xvt))
                {
                    continue;
                }

                ansiTrim |= (element.Type.Flags & NoTrimBit) != 0 || !CarriesTrimFlags(element.Type.Xvt);
                forceTrim &= (element.Type.Flags & ForceTrimBit) != 0 && CarriesTrimFlags(element.Type.Xvt);
                any = true;
            }

            if (!any)
            {
                ansiTrim = AnsiPaddingOn;
                forceTrim = false;
            }

            if (ansiTrim)
            {
                result = TrimFlagRules.SetNoTrimOn(result);
            }

            if (forceTrim && CarriesTrimFlags(result.Xvt) && ((result.Flags & EncryptedBit) == 0 || result.Xvt == TdsTypeCode.UserDefined))
            {
                result = result with { Flags = (byte)(result.Flags | ForceTrimBit) };
            }
        }
        else if (result.Xvt is TdsTypeCode.NChar or TdsTypeCode.NVarChar or TdsTypeCode.NText)
        {
            result = TrimFlagRules.SetNoTrimOn(result);
            if (CarriesTrimFlags(result.Xvt))
            {
                result = result with { Flags = (byte)(result.Flags & ~ForceTrimBit) };
            }
        }

        ResultType = result;
    }

    private static bool IsTrimmable(byte xvt) =>
        xvt is TdsTypeCode.SqlChar or TdsTypeCode.VarChar or TdsTypeCode.Text or TdsTypeCode.Binary or TdsTypeCode.VarBinary;

    private static bool CarriesTrimFlags(byte xvt) =>
        xvt is TdsTypeCode.SqlChar or TdsTypeCode.VarChar or TdsTypeCode.Binary or TdsTypeCode.VarBinary;

    private bool DeriveCollation(byte flags, bool raise)
    {
        if ((flags & 7) == 0)
        {
            return true;
        }

        var seed = new AlgTypeInfo(new TypeInfo(0, 0, 0, 0, 0, 0) { Qword8 = ulong.MaxValue }, 0, LocalLabel);
        var derived = CastCollationDerivation.Derive(seed, _elements, (flags & 1) != 0, raise, expression.LabelCode);
        DeferredConflict = derived.Deferred;
        if (!derived.Succeeded)
        {
            if (derived.ErrorNumber != 0)
            {
                errors.Report(new EngineError(derived.ErrorNumber, null, 9));
            }

            return false;
        }

        var local = derived.Type;
        var characterResult = TypeInfoConstruction.IsCharacterOrEncryptedCharacter(ResultType);
        ResultCoercibility = characterResult ? local.CharacterFlag : (byte)0;
        if ((flags & 2) != 0 && characterResult)
        {
            ResultType = ResultType with { CollationWord = local.Type.CollationWord };
        }

        if ((flags & 4) == 0)
        {
            return true;
        }

        for (var index = 0; index < _elements.Length; index++)
        {
            var element = _elements[index];
            if (!TypeInfoConstruction.IsCharacterOrEncryptedCharacter(element.Type))
            {
                continue;
            }

            element = element with { CharacterFlag = local.CharacterFlag };
            if (!TypeInfoEquality.IsEqualCollation(element.Type, local.Type))
            {
                element = element with
                {
                    Type = element.Type with { CollationWord = local.Type.CollationWord },
                    ConversionFlags = (byte)(element.ConversionFlags | CastBit),
                };
            }

            _elements[index] = element;
        }

        return true;
    }

    private bool RunCallback(int callback, bool raise)
    {
        var type = ResultType;
        OperatorCallbackResult outcome;
        switch (callback)
        {
            case LargeObjectCallback:
                outcome = OperatorTypeCallbacks.LargeObjectComparison(expression.Kind, AnsiNullsOn, raise, ref type);
                ResultType = type;
                break;
            case XmlCallback:
                outcome = OperatorTypeCallbacks.XmlComparison(expression.ClassNo, expression.IntrinsicId, expression.Kind, raise);
                break;
            case JsonCallback:
                outcome = OperatorTypeCallbacks.JsonComparison(expression.Kind, raise);
                break;
            case NumericCallback:
                outcome = OperatorTypeCallbacks.NumericComparison(_elements, operands[0].Type, operands[1].Type);
                break;
            case SmallIntegerCallback:
                if (OperatorTypeCallbacks.SmallIntegerComparisonWidens(operands[0], operands[1]))
                {
                    WidenToInteger(0);
                    WidenToInteger(1);
                }

                return true;
            case UnicodeStringCallback:
                outcome = OperatorTypeCallbacks.UnicodeStringComparison(_elements, operands[0].Type, operands[1].Type);
                break;
            default:
                return RunIntrinsicCallback((IntrinsicCallbackKind)callback, raise);
        }

        if (outcome.ErrorNumber != 0)
        {
            errors.Report(new EngineError(outcome.ErrorNumber, null, 1));
        }

        return outcome.Succeeded;
    }

    private void WidenToInteger(int index)
    {
        var options = new ConversionTargetOptions(true, 0, false, false, ConversionTargetType.NoCollationOverride);
        _elements[index] = ConversionTargetType.Convert(_elements[index], TdsTypeCode.SqlInt, options, ConversionEnvironment(null)).Type;
    }

    private sealed class CompileTimeView(IImplicitConversionEnvironment inner) : IImplicitConversionEnvironment
    {
        public bool ConsultsEncryptionChange => false;

        public bool HasBindEnvironment => false;

        public bool HasExpression => false;

        public bool ExpressionNamesSimpleColumn => false;

        public bool AreUdtsEquivalent(TypeInfo source, TypeInfo target) => inner.AreUdtsEquivalent(source, target);

        public int VectorDimensionCapacity(TypeInfo vector) => inner.VectorDimensionCapacity(vector);

        public int CodePageOfCollation(int collationWord) => inner.CodePageOfCollation(collationWord);

        public bool CanCollateNonNChar(int collationWord) => inner.CanCollateNonNChar(collationWord);

        public bool IsCodePageSupported(int codePage) => inner.IsCodePageSupported(codePage);

        public bool IsLegacyLobTargetEligible(TypeInfo target) => inner.IsLegacyLobTargetEligible(target);
    }
}
