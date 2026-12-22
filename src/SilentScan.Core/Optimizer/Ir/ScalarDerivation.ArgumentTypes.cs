namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class ScalarDerivation
{
    private const int FormatMessageId = 0x49;

    private const int AiClassifyId = 0x296;

    private const int AiExtractId = 0x297;

    private const int SubstitutionTypeRefused = 2748;

    private const byte ArgumentErrorSeverity = 16;

    private const byte FormatMessageErrorState = 1;

    private const byte AiArgumentErrorState = 12;

    private const ushort FormatMessageResultLength = 0x1f40;

    private const byte ImplicitLabel = 1;

    private const int ArgumentTypeNameCapacity = 0x301;

    private bool DeriveFormatMessage(BoundExpression node, BuiltinRuleEntry entry, bool raise)
    {
        var first = node.Children[0]!.Operator;
        var firstCode = first.Type.Xvt;
        if (!(IsIntegerCode(firstCode) || IsStringCode(firstCode) || firstCode == UntypedCode)
            || (firstCode == TdsTypeCode.VarBinary && first.Type.Dword4 == VectorMarker))
        {
            if (!raise)
            {
                return false;
            }

            _session.Report(InvalidArgument(first.Type, 1, entry.Name, FormatMessageErrorState));
        }

        var op = node.Operator;
        op.Coercibility = ImplicitLabel;
        var arguments = new AlgTypeInfo[node.Children.Length];
        var seed = new AlgTypeInfo(first.Type, 0, ImplicitLabel);
        var messageTarget = IsIntegerCode(firstCode) ? TdsTypeCode.BigInt : TdsTypeCode.NVarChar;
        if (!TryConvertArgument(node, seed, messageTarget, raise, false, out arguments[0]))
        {
            return false;
        }

        for (var index = 1; index < node.Children.Length; index++)
        {
            var type = node.Children[index]!.Operator.Type;
            var code = type.Xvt;
            arguments[index] = new AlgTypeInfo(type, 0, ImplicitLabel);
            if (IsStringCode(code))
            {
                if (code is TdsTypeCode.SqlChar or TdsTypeCode.VarChar)
                {
                    var wide = code == TdsTypeCode.SqlChar ? TdsTypeCode.NChar : TdsTypeCode.NVarChar;
                    if (!TryConvertArgument(node, arguments[index], wide, raise, true, out arguments[index]))
                    {
                        return false;
                    }
                }
            }
            else if (!(code is TdsTypeCode.VarBinary or TdsTypeCode.Binary or UntypedCode or TdsTypeCode.Numeric || IsIntegerCode(code)))
            {
                if (!raise)
                {
                    return false;
                }

                _session.Report(new EngineError(SubstitutionTypeRefused, ArgumentErrorSeverity, FormatMessageErrorState, TypeCodeNames.Of(code), index));
            }
        }

        CastArguments(node, arguments, raise);
        var result = TypeInfoConstruction.Init(TdsTypeCode.NVarChar) with { Length = FormatMessageResultLength };
        op.SetType(result with { CollationWord = _session.DefaultCollationWord });
        op.TypeDerived = true;
        return true;
    }

    private bool DeriveAiCommon(BoundExpression node, BuiltinRuleEntry entry, bool raise)
    {
        var op = node.Operator;
        op.Coercibility = ImplicitLabel;
        var arguments = new AlgTypeInfo[node.Children.Length];
        for (var index = 0; index < node.Children.Length; index++)
        {
            var type = node.Children[index]!.Operator.Type;
            var code = type.Xvt;
            var maximum = type.Length == TypeInfo.UnlimitedLength;
            var refused = IsStringCode(code)
                ? index > 0 && maximum && IsStringOrBinaryCode(code)
                : !(index == 0 && code == UntypedCode);
            if (refused)
            {
                if (raise)
                {
                    _session.Report(InvalidArgument(type, index + 1, entry.Name, AiArgumentErrorState));
                }

                return false;
            }

            var seed = new AlgTypeInfo(type, 0, ImplicitLabel);
            if (!TryConvertSilently(seed, !(IsStringCode(code) && maximum), out arguments[index])
                && !TryConvertSilently(seed, false, out arguments[index]))
            {
                return false;
            }
        }

        if (!CastArguments(node, arguments, raise))
        {
            return false;
        }

        var result = TrimFlagRules.SetNoTrimOn(TypeInfoConstruction.Init(TdsTypeCode.VarChar) with { Length = TypeInfo.UnlimitedLength });
        op.SetType(result with { CollationWord = _session.DefaultCollationWord });
        op.TypeDerived = true;
        return true;
    }

    private bool TryConvertArgument(BoundExpression node, AlgTypeInfo argument, byte target, bool raise, bool unlimited, out AlgTypeInfo converted)
    {
        var options = new ConversionTargetOptions(raise, 0, false, unlimited, ConversionTargetType.NoCollationOverride);
        var result = ConversionTargetType.Convert(argument, target, options, _session);
        if (result.ErrorNumber != 0 && raise)
        {
            _session.Report(ConversionErrorReport.Create(result.ErrorNumber, argument.Type, result.Target, null, null, node.Operator.LineNumber));
        }

        converted = result.Type;
        return result.Succeeded;
    }

    private bool TryConvertSilently(AlgTypeInfo argument, bool unlimited, out AlgTypeInfo converted)
    {
        var options = new ConversionTargetOptions(false, 0, false, unlimited, ConversionTargetType.NoCollationOverride);
        var result = ConversionTargetType.Convert(argument, TdsTypeCode.VarChar, options, _session);
        converted = result.Type;
        return result.Succeeded;
    }

    private bool CastArguments(BoundExpression node, AlgTypeInfo[] arguments, bool raise)
    {
        for (var index = 0; index < arguments.Length; index++)
        {
            if ((arguments[index].ConversionFlags & CastNeededBit) != 0
                && !CastChild(node, index, new CastTarget(arguments[index].Type, 0, arguments[index].CharacterFlag, 0), raise))
            {
                return false;
            }
        }

        return true;
    }

    private static EngineError InvalidArgument(TypeInfo type, int position, string function, byte state) =>
        new(InvalidArgumentType, ArgumentErrorSeverity, state, ScalarTypeNames.Instance.Format(type, ArgumentTypeNameCapacity, false, false, false, true, false), position, function);

    private static bool IsIntegerCode(byte code) => code is TdsTypeCode.TinyInt or TdsTypeCode.SmallInt or TdsTypeCode.SqlInt or TdsTypeCode.BigInt;

    private static bool IsStringCode(byte code) => code is TdsTypeCode.VarChar or TdsTypeCode.SqlChar or TdsTypeCode.NVarChar or TdsTypeCode.NChar;

    private static bool IsStringOrBinaryCode(byte code) => IsStringCode(code) || code is TdsTypeCode.VarBinary or TdsTypeCode.Binary;
}
