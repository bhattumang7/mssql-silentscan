namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class ScalarDerivation
{
    private const int ConcatId = 0x1e3;

    private const int ConcatWithSeparatorId = 0x24f;

    private const int InvalidArgumentType = 8116;

    private const uint VectorMarker = 0xff;

    private const ushort LongestString = 0x1f40;

    private const byte LocalLabel = 5;

    private const byte CastNeededBit = 2;

    private bool DeriveConcat(BoundExpression node, bool raise)
    {
        var count = node.Children.Length;
        var large = false;
        var national = false;
        var arguments = new AlgTypeInfo[count];
        for (var index = 0; index < count; index++)
        {
            var child = node.Children[index]!.Operator;
            if (child.Type.Xvt == TdsTypeCode.VarBinary && child.Type.Dword4 == VectorMarker)
            {
                if (!raise)
                {
                    return false;
                }

                _session.Report(new EngineError(InvalidArgumentType, 16, 9, "vector", index + 1));
            }

            large |= CastCheck.IsLargeObject(child.Type);
            national |= child.Type.Xvt is TdsTypeCode.NChar or TdsTypeCode.NVarChar or TdsTypeCode.NText;
            arguments[index] = new AlgTypeInfo(child.Type, 0, child.Coercibility);
        }

        var seed = new AlgTypeInfo(BoundOperator.EmptyType, 0, LocalLabel);
        var derived = CastCollationDerivation.Derive(seed, arguments, false, raise, 0);
        if (!derived.Succeeded)
        {
            if (derived.ErrorNumber != 0)
            {
                _session.Report(new EngineError(derived.ErrorNumber, null, 9));
            }

            return false;
        }

        var character = TypeInfoConstruction.IsCharacterOrEncryptedCharacter(derived.Type.Type);
        var collation = character
            ? derived.Type.Type.Xvt is TdsTypeCode.UserDefined or TdsTypeCode.Xml ? 0 : derived.Type.Type.CollationWord
            : _session.DefaultCollationWord;
        var result = TrimFlagRules.SetNoTrimOn(TypeInfoConstruction.Init(national ? TdsTypeCode.NVarChar : TdsTypeCode.VarChar) with
        {
            Length = large ? TypeInfo.UnlimitedLength : LongestString,
            CollationWord = collation,
        });
        result = result with { Flags = (byte)(result.Flags | NotNullFlag) };
        var label = character ? derived.Type.CharacterFlag : (byte)1;
        var total = 0;
        var separator = 0;
        var options = new ConversionTargetOptions(raise, 0, false, false, ConversionTargetType.NoCollationOverride);
        for (var index = 0; index < count; index++)
        {
            var converted = ConversionTargetType.Convert(arguments[index], result.Xvt, options, _session);
            if (converted.ErrorNumber != 0)
            {
                _session.Report(ConversionErrorReport.Create(converted.ErrorNumber, arguments[index].Type, converted.Target, null, null, node.Operator.LineNumber));
            }

            if (!converted.Succeeded)
            {
                return false;
            }

            var argument = converted.Type;
            var child = node.Children[index]!.Operator;
            int length = argument.Type.Length;
            if (child.ClassNo == ScalarClassNo.Constant && child.Type.Xvt == UntypedCode)
            {
                length = 0;
            }

            total = Math.Min(total + length, LongestString);
            if (node.Operator.IntrinsicId == ConcatWithSeparatorId)
            {
                if (index == 0)
                {
                    separator = length;
                }
                else if (index >= 2 && index < count - 1)
                {
                    total = Math.Min(total + separator, LongestString);
                }
            }

            if (large && !HeldStringLength.IsUnlimitedStringOrBinary(argument.Type))
            {
                argument = argument with
                {
                    Type = HeldStringLength.SetLength(argument.Type, TypeInfo.UnlimitedLength),
                    ConversionFlags = (byte)(argument.ConversionFlags | CastNeededBit),
                };
            }

            arguments[index] = argument;
        }

        for (var index = 0; index < count; index++)
        {
            if ((arguments[index].ConversionFlags & CastNeededBit) != 0
                && !CastChild(node, index, new CastTarget(arguments[index].Type, 0, arguments[index].CharacterFlag, 0), raise))
            {
                break;
            }
        }

        if (total < LongestString)
        {
            result = HeldStringLength.SetLength(result, total);
        }

        return Settle(node.Operator, result, label);
    }
}
