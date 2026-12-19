using SilentScan.Core.Catalog;
using SilentScan.Core.Predicates;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates.DynamicSqlValue;

public static class BuiltinRegistry
{
    private const string NullArgument = "non-literal-expression:null-argument";

    private const string NegativeLength = "non-literal-expression:negative-length";
    private const string SymbolicValueInFunctionArgument = "symbolic-value-in-function-argument";
    private const string NonLiteralFunctionCall = "non-literal-expression:function-call";

    private static BuiltinFoldResult PassThroughNonNegativeLength(BuiltinCall call, string negativeReason)
    {
        if (call.Arguments.Count != 2)
        {
            return new BuiltinFoldResult.Fail(NonLiteralFunctionCall);
        }

        return call.Arguments[1] is BuiltinArgument.Number { Value: < 0 }
            ? new BuiltinFoldResult.Fail(negativeReason)
            : PassThroughSourceType(call, call.Arguments[1]);
    }

    private static readonly Dictionary<string, BuiltinSpec> Specs = BuildSpecs().ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);

    public static bool IsKnownBuiltin(string name) => Specs.ContainsKey(name);

    public static BuiltinFoldResult Fold(BuiltinCall call)
    {
        if (!Specs.TryGetValue(call.FunctionName, out var spec))
        {
            return new BuiltinFoldResult.Fail(NonLiteralFunctionCall);
        }

        if (spec.UnconditionalFailReason is { } reason)
        {
            return new BuiltinFoldResult.Fail(reason);
        }

        var allConcrete = call.Arguments.All(a => a is BuiltinArgument.Text or BuiltinArgument.Number or BuiltinArgument.DecimalValue or BuiltinArgument.RealValue or BuiltinArgument.Null);
        if (allConcrete && spec.Evaluate is not null)
        {
            return spec.Evaluate(call);
        }

        if (spec.HoleTransfer is not null)
        {
            return spec.HoleTransfer(call);
        }

        if (spec.ReturnType is { } returnType)
        {
            return BuiltinFoldResult.OkHole(returnType, call.Site, spec.ReturnKind);
        }

        var firstUnresolved = call.Arguments.OfType<BuiltinArgument.Unresolved>().FirstOrDefault();
        return new BuiltinFoldResult.Fail(firstUnresolved?.Reason
            ?? (call.Arguments.Any(a => a is BuiltinArgument.Hole) ? SymbolicValueInFunctionArgument : NonLiteralFunctionCall));
    }

    public static BuiltinFoldResult FoldCastOrConvert(SqlType targetType, BuiltinArgument source, SourceSpan site)
    {
        if (targetType.Category is not (SqlTypeCategory.VarChar or SqlTypeCategory.NVarChar or SqlTypeCategory.Char or SqlTypeCategory.NChar))
        {
            return new BuiltinFoldResult.Fail("non-literal-expression:cast-target-not-pinned");
        }

        if (source is BuiltinArgument.Unresolved)
        {
            return BuiltinFoldResult.OkHole(targetType, site, HoleKind.ArgumentIndependentReturnType);
        }

        if (source is BuiltinArgument.Hole castHole)
        {
            return BuiltinFoldResult.OkHole(targetType, site, castHole.Kind);
        }

        if (source is BuiltinArgument.Null)
        {
            return new BuiltinFoldResult.Fail(NullArgument);
        }

        if (!TryConcreteText(source, out var input))
        {
            return new BuiltinFoldResult.Fail("non-literal-expression:cast-target-not-pinned");
        }

        if (targetType.Category is SqlTypeCategory.Char or SqlTypeCategory.NChar)
        {
            if (targetType.Length is not { } charLength)
            {
                return new BuiltinFoldResult.Fail("non-literal-expression:cast-target-not-pinned");
            }

            var charResult = input.Length > charLength ? input[..charLength] : input.PadRight(charLength);
            return BuiltinFoldResult.OkText(charResult, site);
        }

        var result = !targetType.IsMax && targetType.Length is { } length && input.Length > length ? input[..length] : input;
        return BuiltinFoldResult.OkText(result, site);
    }

    private static IEnumerable<BuiltinSpec> BuildSpecs()
    {
        yield return CaseConversionSpec("UPPER", s => s.ToUpperInvariant());
        yield return CaseConversionSpec("LOWER", s => s.ToLowerInvariant());
        yield return TrimSpec("LTRIM", s => s.TrimStart(' '));
        yield return TrimSpec("RTRIM", s => s.TrimEnd(' '));
        yield return Trim();
        yield return Left();
        yield return Right();
        yield return Substring();
        yield return Replace();
        yield return Translate();
        yield return Space();
        yield return FixedTypeSpec("ASCII", HoleKind.ArgumentIndependentReturnType);
        yield return FixedTypeSpec("UNICODE", HoleKind.ArgumentIndependentReturnType);
        yield return ParseName();
        yield return StringEscape();
        yield return Unistr();
        yield return Concat();
        yield return ConcatWs();
        yield return Base64Spec("BASE64_ENCODE", new SqlType(SqlTypeCategory.VarChar, IsMax: true));
        yield return Base64Spec("BASE64_DECODE", new SqlType(SqlTypeCategory.VarBinary, IsMax: true));
        yield return IsNullSpec();
        yield return ChooseSpec();
        yield return FixedTypeSpec("FORMAT", HoleKind.ArgumentIndependentReturnType);
        yield return Replicate();
        yield return Reverse();
        yield return QuoteName();
        yield return CharOrNChar("CHAR", maxCodePoint: 255, SqlTypeCategory.Char);
        yield return CharOrNChar("NCHAR", maxCodePoint: 65535, SqlTypeCategory.NChar);
        yield return Str();

        yield return NonDeterministicTyped("NEWID");
        yield return NonDeterministicTyped("NEWSEQUENTIALID");
        yield return NonDeterministicTyped("GETDATE");
        yield return NonDeterministicTyped("GETUTCDATE");
        yield return NonDeterministicTyped("SYSDATETIME");
        yield return NonDeterministicTyped("SYSUTCDATETIME");
        yield return NonDeterministicTyped("SYSDATETIMEOFFSET");
        yield return NonDeterministicTyped("RAND");
        yield return NonDeterministicTyped("CHECKSUM");
        yield return NonDeterministicTyped("BINARY_CHECKSUM");

        yield return FixedTypeSpec("SERVERPROPERTY", HoleKind.EnvironmentDependent);

        yield return EnvironmentNameSpec("DB_NAME");
        yield return EnvironmentNameSpec("USER_NAME");
        yield return EnvironmentNameSpec("SUSER_SNAME");
        yield return EnvironmentNameSpec("SUSER_NAME");
        yield return EnvironmentNameSpec("APP_NAME");
        yield return EnvironmentNameSpec("HOST_NAME");
        yield return EnvironmentNameSpec("SCHEMA_NAME");
        yield return FixedTypeSpec("ORIGINAL_LOGIN", HoleKind.EnvironmentDependent);

        yield return DateAdd();
        yield return FixedTypeSpec("DATEPART", HoleKind.ArgumentIndependentReturnType);
        yield return FixedTypeSpec("DATEDIFF", HoleKind.ArgumentIndependentReturnType);
        yield return MaxWidenedSpec("CHARINDEX");
        yield return MaxWidenedSpec("DATALENGTH");
        yield return MaxWidenedSpec("LEN");
        yield return StuffSpec();

        yield return FixedTypeSpec("ERROR_MESSAGE", HoleKind.EnvironmentDependent);
        yield return FixedTypeSpec("ERROR_NUMBER", HoleKind.EnvironmentDependent);
        yield return FixedTypeSpec("ERROR_SEVERITY", HoleKind.EnvironmentDependent);
        yield return FixedTypeSpec("ERROR_STATE", HoleKind.EnvironmentDependent);
        yield return FixedTypeSpec("ERROR_LINE", HoleKind.EnvironmentDependent);
        yield return FixedTypeSpec("ERROR_PROCEDURE", HoleKind.EnvironmentDependent);
        yield return FixedTypeSpec("SCOPE_IDENTITY", HoleKind.EnvironmentDependent);
    }

    private static BuiltinSpec DateAdd() => new(
        "DATEADD",
        Evaluate: null,
        HoleTransfer: call => BuiltinFoldResult.OkHole(
            call.Arguments is [_, _, BuiltinArgument.Hole { Type: { } thirdArgumentType }]
                ? TypeInference.BuiltinFunctionTypeResolver.ResolveDateAddResult(thirdArgumentType)
                : new SqlType(SqlTypeCategory.DateTime),
            call.Site,
            HoleKind.ArgumentIndependentReturnType),
        ReturnType: null,
        ReturnKind: default,
        UnconditionalFailReason: null);

    private static BuiltinSpec StuffSpec() => new(
        "STUFF",
        Evaluate: StuffEvaluate,
        HoleTransfer: call => call.Arguments.Count != 4
            ? new BuiltinFoldResult.Fail(NonLiteralFunctionCall)
            : PassThroughSingleArgumentType(call),
        ReturnType: null,
        ReturnKind: default,
        UnconditionalFailReason: null);

    private static BuiltinFoldResult StuffEvaluate(BuiltinCall call)
    {
        if (call.Arguments.Count != 4
            || !TryConcreteText(call.Arguments[0], out var source)
            || call.Arguments[1] is not BuiltinArgument.Number { Value: var start }
            || call.Arguments[2] is not BuiltinArgument.Number { Value: var length })
        {
            return NullOrNonLiteral(call.Arguments.Take(3));
        }

        if (ContainsSurrogate(source))
        {
            return new BuiltinFoldResult.Fail(NonLiteralFunctionCall);
        }

        if (start < 1 || length < 0 || start > source.Length)
        {
            return new BuiltinFoldResult.Fail("non-literal-expression:stuff-null-result");
        }

        var replacement = call.Arguments[3] switch
        {
            BuiltinArgument.Null => string.Empty,
            var arg when TryConcreteText(arg, out var text) => text,
            _ => null,
        };
        if (replacement is null)
        {
            return new BuiltinFoldResult.Fail(NonLiteralFunctionCall);
        }

        var startIndex = start - 1;
        var endIndex = Math.Min(source.Length, startIndex + length);
        return BuiltinFoldResult.OkText(string.Concat(source[..startIndex], replacement, source[endIndex..]), call.Site);
    }

    private static BuiltinSpec EnvironmentNameSpec(string name) =>
        FixedTypeSpec(name, HoleKind.EnvironmentDependent);

    private static BuiltinSpec MaxWidenedSpec(string name)
    {
        var decidingIndex = BuiltinFunctionTypeResolver.TryGetMaxWidenedArgumentIndex(name)
            ?? throw new InvalidOperationException($"'{name}' has no MAX-widened argument in BuiltinFunctionTypeResolver");
        return new BuiltinSpec(
            name,
            Evaluate: null,
            HoleTransfer: call =>
            {
                var decidingType = call.Arguments.Count > decidingIndex ? DecidingArgumentType(call.Arguments[decidingIndex]) : null;
                return BuiltinFunctionTypeResolver.ResolveMaxWidenedReturnType(decidingType) is { } returnType
                    ? BuiltinFoldResult.OkHole(returnType, call.Site, HoleKind.ArgumentIndependentReturnType)
                    : UnresolvedOrGeneric(call.Arguments);
            },
            ReturnType: null,
            ReturnKind: default,
            UnconditionalFailReason: null);
    }

    private static SqlType? DecidingArgumentType(BuiltinArgument argument) => argument switch
    {
        BuiltinArgument.Hole hole => hole.Type,
        BuiltinArgument.Unresolved unresolved => unresolved.Type,
        BuiltinArgument.Number => new SqlType(SqlTypeCategory.Int),
        _ => null,
    };

    private static BuiltinSpec CaseConversionSpec(string name, Func<string, string> convert) => new(
        name,
        Evaluate: call =>
        {
            if (call.Arguments.Count != 1 || !TryConcreteText(call.Arguments[0], out var input))
            {
                return NullOrNonLiteral(call.Arguments);
            }

            return IsSafeToCaseConvert(input)
                ? BuiltinFoldResult.OkText(convert(input), call.Site)
                : new BuiltinFoldResult.Fail("non-literal-expression:case-conversion-collation-sensitive");
        },
        HoleTransfer: PassThroughSingleArgumentType,
        ReturnType: null,
        ReturnKind: default,
        UnconditionalFailReason: null);

    private static bool IsSafeToCaseConvert(string input) => input.All(c => c is not ('i' or 'I') && c <= 127);

    private static BuiltinFoldResult.Fail NullOrNonLiteral(IEnumerable<BuiltinArgument> arguments) =>
        arguments.Any(a => a is BuiltinArgument.Null)
            ? new BuiltinFoldResult.Fail(NullArgument)
            : new BuiltinFoldResult.Fail(NonLiteralFunctionCall);

    private static BuiltinFoldResult.Fail UnresolvedOrGeneric(IEnumerable<BuiltinArgument> arguments) =>
        arguments.OfType<BuiltinArgument.Unresolved>().FirstOrDefault() is { } unresolved
            ? new BuiltinFoldResult.Fail(unresolved.Reason)
            : new BuiltinFoldResult.Fail(SymbolicValueInFunctionArgument);

    private static BuiltinSpec TrimSpec(string name, Func<string, string> trim) => new(
        name,
        Evaluate: call => call.Arguments.Count == 1 && TryConcreteText(call.Arguments[0], out var input)
            ? BuiltinFoldResult.OkText(trim(input), call.Site)
            : NullOrNonLiteral(call.Arguments),
        HoleTransfer: PassThroughSingleArgumentType,
        ReturnType: null,
        ReturnKind: default,
        UnconditionalFailReason: null);

    private static BuiltinFoldResult PassThroughSingleArgumentType(BuiltinCall call) =>
        call.Arguments.Count == 0
            ? new BuiltinFoldResult.Fail(NonLiteralFunctionCall)
            : call.Arguments[0] switch
            {
                BuiltinArgument.Hole hole => BuiltinFoldResult.OkHole(hole.Type, call.Site, hole.Kind),
                BuiltinArgument.Unresolved { Type: { } declaredType } => BuiltinFoldResult.OkHole(declaredType, call.Site, HoleKind.ArgumentIndependentReturnType),
                _ => UnresolvedOrGeneric([call.Arguments[0]]),
            };

    private static BuiltinFoldResult PassThroughSourceType(BuiltinCall call, params ReadOnlySpan<BuiltinArgument> otherArguments) =>
        call.Arguments.Count == 0
            ? new BuiltinFoldResult.Fail(NonLiteralFunctionCall)
            : call.Arguments[0] switch
            {
                BuiltinArgument.Hole hole => BuiltinFoldResult.OkHole(hole.Type, call.Site, hole.Kind),
                BuiltinArgument.Unresolved { Type: { } declaredType } => BuiltinFoldResult.OkHole(declaredType, call.Site, HoleKind.ArgumentIndependentReturnType),
                _ => UnresolvedOrGeneric([.. otherArguments, call.Arguments[0]]),
            };

    private static BuiltinSpec Left() => LeftOrRight("LEFT", (input, length) => input[..length]);

    private static BuiltinSpec Right() => LeftOrRight("RIGHT", (input, length) => input[^length..]);

    private static BuiltinSpec Replicate() => new(
        "REPLICATE",
        Evaluate: call =>
        {
            if (call.Arguments.Count != 2
                || !TryConcreteText(call.Arguments[0], out var input)
                || call.Arguments[1] is not BuiltinArgument.Number { Value: var count })
            {
                return NullOrNonLiteral(call.Arguments);
            }

            if (count < 0)
            {
                return new BuiltinFoldResult.Fail("non-literal-expression:replicate-negative-count");
            }

            var repeated = string.Concat(Enumerable.Repeat(input, count));
            var sourceType = (call.Arguments[0] as BuiltinArgument.Text)?.Type;
            var maxLength = sourceType switch
            {
                { IsMax: true } => int.MaxValue,
                { Category: SqlTypeCategory.NVarChar or SqlTypeCategory.NChar } => 4000,
                { Category: SqlTypeCategory.VarChar or SqlTypeCategory.Char } => 8000,
                _ => int.MaxValue,
            };
            if (repeated.Length > maxLength)
            {
                repeated = repeated[..maxLength];
            }

            return BuiltinFoldResult.OkText(repeated, call.Site);
        },

        HoleTransfer: call => PassThroughNonNegativeLength(call, "non-literal-expression:replicate-negative-count"),
        ReturnType: null,
        ReturnKind: default,
        UnconditionalFailReason: null);

    private static BuiltinSpec Trim() => new(
        "TRIM",
        Evaluate: call =>
        {
            if (call.Arguments.Count == 1 && TryConcreteText(call.Arguments[0], out var singleInput))
            {
                return BuiltinFoldResult.OkText(singleInput.Trim(' '), call.Site);
            }

            if (call.Arguments.Count == 2
                && TryConcreteText(call.Arguments[0], out _)
                && TryConcreteText(call.Arguments[1], out _))
            {
                return new BuiltinFoldResult.Fail("non-literal-expression:trim-character-set");
            }

            return NullOrNonLiteral(call.Arguments);
        },
        HoleTransfer: call => call.Arguments.Count switch
        {
            1 => PassThroughSingleArgumentType(call),
            2 => call.Arguments[1] switch
            {
                BuiltinArgument.Hole hole => BuiltinFoldResult.OkHole(hole.Type, call.Site, hole.Kind),
                BuiltinArgument.Unresolved { Type: { } declaredType } => BuiltinFoldResult.OkHole(declaredType, call.Site, HoleKind.ArgumentIndependentReturnType),
                _ => UnresolvedOrGeneric(call.Arguments),
            },
            _ => new BuiltinFoldResult.Fail(NonLiteralFunctionCall),
        },
        ReturnType: null,
        ReturnKind: default,
        UnconditionalFailReason: null);

    private static BuiltinSpec Translate() => new(
        "TRANSLATE",
        Evaluate: call =>
        {
            if (call.Arguments is not [BuiltinArgument.Text input, BuiltinArgument.Text from, BuiltinArgument.Text to]
                || from.Value.Length != to.Value.Length)
            {
                return new BuiltinFoldResult.Fail(NonLiteralFunctionCall);
            }

            var map = new Dictionary<char, char>();
            for (var i = 0; i < from.Value.Length; i++)
            {
                map.TryAdd(from.Value[i], to.Value[i]);
            }

            var chars = input.Value.ToCharArray();
            for (var i = 0; i < chars.Length; i++)
            {
                if (map.TryGetValue(chars[i], out var replacement))
                {
                    chars[i] = replacement;
                }
            }

            return BuiltinFoldResult.OkText(new string(chars), call.Site);
        },
        HoleTransfer: call => call.Arguments.Count == 3
            ? PassThroughSourceType(call, call.Arguments[1], call.Arguments[2])
            : new BuiltinFoldResult.Fail(NonLiteralFunctionCall),
        ReturnType: null,
        ReturnKind: default,
        UnconditionalFailReason: null);

    private static BuiltinSpec Space() => new(
        "SPACE",
        Evaluate: call =>
        {
            if (call.Arguments.Count != 1 || call.Arguments[0] is not BuiltinArgument.Number { Value: var count })
            {
                return NullOrNonLiteral(call.Arguments);
            }

            return count < 0
                ? new BuiltinFoldResult.Fail(NegativeLength)
                : BuiltinFoldResult.OkText(new string(' ', Math.Min(count, 8000)), call.Site);
        },
        HoleTransfer: call => call.Arguments is [BuiltinArgument.Number { Value: < 0 }]
            ? new BuiltinFoldResult.Fail(NegativeLength)
            : BuiltinFoldResult.OkHole(new SqlType(SqlTypeCategory.VarChar, LengthKnown: false), call.Site, HoleKind.ArgumentIndependentReturnType),
        ReturnType: null,
        ReturnKind: default,
        UnconditionalFailReason: null);

    private static BuiltinSpec ParseName() => new(
        "PARSENAME",
        Evaluate: call =>
        {
            if (call.Arguments.Count != 2
                || !TryConcreteText(call.Arguments[0], out var input)
                || call.Arguments[1] is not BuiltinArgument.Number { Value: var part })
            {
                return NullOrNonLiteral(call.Arguments);
            }

            if (part is < 1 or > 4)
            {
                return BuiltinFoldResult.OkHole(new SqlType(SqlTypeCategory.NVarChar, Length: 128), call.Site, HoleKind.ArgumentIndependentReturnType);
            }

            if (!TryParseNameSegments(input, out var segments))
            {
                return BuiltinFoldResult.OkHole(new SqlType(SqlTypeCategory.NVarChar, Length: 128), call.Site, HoleKind.ArgumentIndependentReturnType);
            }

            var index = segments.Count - part;
            return index >= 0 && index < segments.Count
                ? BuiltinFoldResult.OkText(segments[index], call.Site)
                : BuiltinFoldResult.OkHole(new SqlType(SqlTypeCategory.NVarChar, Length: 128), call.Site, HoleKind.ArgumentIndependentReturnType);
        },
        HoleTransfer: null,
        ReturnType: new SqlType(SqlTypeCategory.NVarChar, Length: 128),
        ReturnKind: HoleKind.ArgumentIndependentReturnType,
        UnconditionalFailReason: null);

    private static bool TryParseNameSegments(string input, out List<string> segments)
    {
        segments = [];
        if (string.IsNullOrEmpty(input))
        {
            return false;
        }

        var i = 0;
        while (true)
        {
            string segment;
            if (i < input.Length && input[i] is '[' or '"')
            {
                var close = input[i] == '[' ? ']' : '"';
                i++;
                var sb = new System.Text.StringBuilder();
                var closed = false;
                while (i < input.Length)
                {
                    if (input[i] == close)
                    {
                        if (i + 1 < input.Length && input[i + 1] == close)
                        {
                            sb.Append(close);
                            i += 2;
                            continue;
                        }

                        i++;
                        closed = true;
                        break;
                    }

                    sb.Append(input[i++]);
                }

                if (!closed || (i < input.Length && input[i] != '.'))
                {
                    return false;
                }

                segment = sb.ToString();
            }
            else
            {
                var start = i;
                while (i < input.Length && input[i] != '.')
                {
                    if (input[i] is '[' or ']' or '"')
                    {
                        return false;
                    }

                    i++;
                }

                segment = input[start..i];
            }

            if (segment.Length > 128)
            {
                return false;
            }

            segments.Add(segment);
            if (segments.Count > 4)
            {
                return false;
            }

            if (i >= input.Length)
            {
                return true;
            }

            i++;
            if (i == input.Length)
            {
                return false;
            }
        }
    }

    private static BuiltinSpec StringEscape() => new(
        "STRING_ESCAPE",
        Evaluate: call =>
        {
            if (call.Arguments is not [BuiltinArgument.Text input, BuiltinArgument.Text type]
                || !string.Equals(type.Value, "json", StringComparison.OrdinalIgnoreCase))
            {
                return new BuiltinFoldResult.Fail(NonLiteralFunctionCall);
            }

            var sb = new System.Text.StringBuilder(input.Value.Length);
            foreach (var ch in input.Value)
            {
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (ch < ' ')
                        {
                            sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"\\u{(int)ch:x4}");
                        }
                        else
                        {
                            sb.Append(ch);
                        }
                        break;
                }
            }

            return BuiltinFoldResult.OkText(sb.ToString(), call.Site);
        },
        HoleTransfer: null,
        ReturnType: new SqlType(SqlTypeCategory.NVarChar, IsMax: true),
        ReturnKind: HoleKind.ArgumentIndependentReturnType,
        UnconditionalFailReason: null);

    private static BuiltinSpec Unistr() => new(
        "UNISTR",
        Evaluate: call =>
        {
            if (call.Arguments.Count is not (1 or 2) || call.Arguments[0] is not BuiltinArgument.Text input)
            {
                return NullOrNonLiteral(call.Arguments);
            }

            if (input.Type is { Category: SqlTypeCategory.VarChar or SqlTypeCategory.Char } varCharType
                && varCharType.Collation?.IsUtf8 != true)
            {
                return new BuiltinFoldResult.Fail("non-literal-expression:unistr-non-utf8-varchar");
            }

            var escapeChar = '\\';
            if (call.Arguments.Count == 2)
            {
                if (call.Arguments[1] is not BuiltinArgument.Text { Value.Length: 1 } escapeArg)
                {
                    return new BuiltinFoldResult.Fail(NonLiteralFunctionCall);
                }

                escapeChar = escapeArg.Value[0];
            }

            var s = input.Value;
            var escapes = SilentScan.Core.Common.UnistrEscapeParser.ParseEscapes(s, escapeChar);
            var sb = new System.Text.StringBuilder(s.Length);
            var escapeIdx = 0;
            var i = -1;
            while (++i < s.Length)
            {
                if (escapeIdx < escapes.Count && escapes[escapeIdx].StartIndex == i)
                {
                    var esc = escapes[escapeIdx++];
                    if (esc.CodePoint is < 0 or > 0x10FFFF || esc.CodePoint is >= 0xD800 and <= 0xDFFF)
                    {
                        return new BuiltinFoldResult.Fail("non-literal-expression:unistr-invalid-codepoint");
                    }

                    sb.Append(char.ConvertFromUtf32(esc.CodePoint));
                    i = esc.EndIndex - 1;
                    continue;
                }

                if (s[i] == escapeChar && i + 1 < s.Length && s[i + 1] == escapeChar)
                {
                    sb.Append(escapeChar);
                    i++;
                    continue;
                }

                sb.Append(s[i]);
            }

            return BuiltinFoldResult.OkText(sb.ToString(), call.Site);
        },
        HoleTransfer: PassThroughSingleArgumentType,
        ReturnType: null,
        ReturnKind: default,
        UnconditionalFailReason: null);

    private static BuiltinSpec Concat() => new(
        "CONCAT",
        Evaluate: call => FoldConcatPieces(separator: null, call.Arguments, call.Site),
        HoleTransfer: call => FoldConcatPieces(separator: null, call.Arguments, call.Site),
        ReturnType: null,
        ReturnKind: default,
        UnconditionalFailReason: null);

    private static BuiltinSpec ConcatWs() => new(
        "CONCAT_WS",
        Evaluate: call => FoldConcatWs(call),
        HoleTransfer: FoldConcatWs,
        ReturnType: null,
        ReturnKind: default,
        UnconditionalFailReason: null);

    private static BuiltinFoldResult FoldConcatWs(BuiltinCall call)
    {
        if (call.Arguments.Count < 3)
        {
            return new BuiltinFoldResult.Fail(NonLiteralFunctionCall);
        }

        if (call.Arguments[0] is BuiltinArgument.Null)
        {
            return FoldConcatPieces(string.Empty, [.. call.Arguments.Skip(1)], call.Site);
        }

        return TryConcreteText(call.Arguments[0], out var separator)
            ? FoldConcatPieces(separator, [.. call.Arguments.Skip(1)], call.Site)
            : new BuiltinFoldResult.Fail(NonLiteralFunctionCall);
    }

    private static BuiltinFoldResult FoldConcatPieces(string? separator, IReadOnlyList<BuiltinArgument> arguments, SourceSpan site)
    {
        if (arguments.Count < 2)
        {
            return new BuiltinFoldResult.Fail(NonLiteralFunctionCall);
        }

        var pieces = new List<TemplatePiece>();
        var pendingText = new System.Text.StringBuilder();
        var hasAppendedPiece = false;
        foreach (var argument in arguments)
        {
            if (argument is BuiltinArgument.Null)
            {
                continue;
            }

            if (hasAppendedPiece && separator is { Length: > 0 })
            {
                pendingText.Append(separator);
            }

            if (TryConcreteText(argument, out var text))
            {
                pendingText.Append(text);
                hasAppendedPiece = true;
                continue;
            }

            if (pendingText.Length > 0)
            {
                pieces.Add(new TemplatePiece.Lit(pendingText.ToString(), site, PrefixLength: 0));
                pendingText.Clear();
            }

            switch (argument)
            {
                case BuiltinArgument.Hole hole:
                    pieces.Add(new TemplatePiece.Hole(hole.Type, site, hole.Kind));
                    hasAppendedPiece = true;
                    break;
                case BuiltinArgument.Unresolved { Type: { } declaredType }:
                    pieces.Add(new TemplatePiece.Hole(declaredType, site, HoleKind.ArgumentIndependentReturnType));
                    hasAppendedPiece = true;
                    break;
                default:
                    return UnresolvedOrGeneric([argument]);
            }
        }

        if (pendingText.Length > 0 || pieces.Count == 0)
        {
            pieces.Add(new TemplatePiece.Lit(pendingText.ToString(), site, PrefixLength: 0));
        }

        return new BuiltinFoldResult.Ok(pieces);
    }

    private static bool TryConcreteText(BuiltinArgument argument, out string text)
    {
        switch (argument)
        {
            case BuiltinArgument.Text t:
                text = t.Value;
                return true;
            case BuiltinArgument.Number n:
                text = n.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return true;
            case BuiltinArgument.DecimalValue d:
                text = d.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return true;
            case BuiltinArgument.RealValue r:
                text = r.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return true;
            default:
                text = string.Empty;
                return false;
        }
    }

    private static BuiltinSpec IsNullSpec() => new(
        "ISNULL",
        Evaluate: call =>
        {
            if (call.Arguments.Count != 2)
            {
                return new BuiltinFoldResult.Fail(NonLiteralFunctionCall);
            }

            if (call.Arguments[0] is BuiltinArgument.Null)
            {
                return call.Arguments[1] is BuiltinArgument.Null
                    ? new BuiltinFoldResult.Fail(NullArgument)
                    : FoldSelectedArgument(call.Arguments[1], call.Site);
            }

            return TryConcreteText(call.Arguments[0], out var text)
                ? BuiltinFoldResult.OkText(text, call.Site)
                : new BuiltinFoldResult.Fail(NonLiteralFunctionCall);
        },
        HoleTransfer: FoldFirstNonNullArgument,
        ReturnType: null,
        ReturnKind: default,
        UnconditionalFailReason: null);

    private static BuiltinFoldResult FoldFirstNonNullArgument(BuiltinCall call)
    {
        if (call.Arguments.Count != 2)
        {
            return new BuiltinFoldResult.Fail(NonLiteralFunctionCall);
        }

        return FoldSelectedArgument(call.Arguments[call.Arguments[0] is BuiltinArgument.Null ? 1 : 0], call.Site);
    }

    private static BuiltinSpec ChooseSpec() => new(
        "CHOOSE",
        Evaluate: FoldChoose,
        HoleTransfer: FoldChoose,
        ReturnType: null,
        ReturnKind: default,
        UnconditionalFailReason: null);

    private static BuiltinFoldResult FoldChoose(BuiltinCall call)
    {
        if (call.Arguments.Count < 2)
        {
            return new BuiltinFoldResult.Fail(NonLiteralFunctionCall);
        }

        if (call.Arguments[0] is BuiltinArgument.Null)
        {
            return new BuiltinFoldResult.Fail(NullArgument);
        }

        if (call.Arguments[0] is not BuiltinArgument.Number { Value: var index })
        {
            return UnresolvedOrGeneric(call.Arguments);
        }

        return index >= 1 && index < call.Arguments.Count
            ? FoldSelectedArgument(call.Arguments[index], call.Site)
            : new BuiltinFoldResult.Fail(NonLiteralFunctionCall);
    }

    private static BuiltinFoldResult FoldSelectedArgument(BuiltinArgument argument, SourceSpan site) => argument switch
    {
        _ when TryConcreteText(argument, out var text) => BuiltinFoldResult.OkText(text, site),
        BuiltinArgument.Hole hole => BuiltinFoldResult.OkHole(hole.Type, site, hole.Kind),
        BuiltinArgument.Unresolved { Type: { } declaredType } => BuiltinFoldResult.OkHole(declaredType, site, HoleKind.ArgumentIndependentReturnType),
        _ => UnresolvedOrGeneric([argument]),
    };

    private static BuiltinSpec Base64Spec(string name, SqlType returnType) => new(
        name,
        Evaluate: null,
        HoleTransfer: call => BuiltinFoldResult.OkHole(returnType, call.Site, HoleKind.ArgumentIndependentReturnType),
        ReturnType: returnType,
        ReturnKind: HoleKind.ArgumentIndependentReturnType,
        UnconditionalFailReason: null);

    private static BuiltinSpec Reverse() => new(
        "REVERSE",
        Evaluate: call => call.Arguments.Count == 1 && TryConcreteText(call.Arguments[0], out var input)
            ? BuiltinFoldResult.OkText(ReverseText(input), call.Site)
            : NullOrNonLiteral(call.Arguments),
        HoleTransfer: PassThroughSingleArgumentType,
        ReturnType: null,
        ReturnKind: default,
        UnconditionalFailReason: null);

    private static string ReverseText(string input)
    {
        var chars = input.ToCharArray();
        Array.Reverse(chars);
        return new string(chars);
    }

    private static bool ContainsSurrogate(string text) => text.Any(char.IsSurrogate);

    private static BuiltinSpec LeftOrRight(string name, Func<string, int, string> slice) => new(
        name,
        Evaluate: call =>
        {
            if (call.Arguments.Count != 2
                || !TryConcreteText(call.Arguments[0], out var input)
                || call.Arguments[1] is not BuiltinArgument.Number { Value: var length })
            {
                return NullOrNonLiteral(call.Arguments);
            }

            if (ContainsSurrogate(input))
            {
                return new BuiltinFoldResult.Fail(NonLiteralFunctionCall);
            }

            return length < 0
                ? new BuiltinFoldResult.Fail(NegativeLength)
                : BuiltinFoldResult.OkText(slice(input, Math.Min(length, input.Length)), call.Site);
        },

        HoleTransfer: call => PassThroughNonNegativeLength(call, NegativeLength),
        ReturnType: null,
        ReturnKind: default,
        UnconditionalFailReason: null);

    private static BuiltinSpec Substring() => new(
        "SUBSTRING",
        Evaluate: call =>
        {
            if (call.Arguments.Count != 3
                || !TryConcreteText(call.Arguments[0], out var input)
                || call.Arguments[1] is not BuiltinArgument.Number { Value: var start }
                || call.Arguments[2] is not BuiltinArgument.Number { Value: var length })
            {
                return NullOrNonLiteral(call.Arguments);
            }

            if (ContainsSurrogate(input))
            {
                return new BuiltinFoldResult.Fail(NonLiteralFunctionCall);
            }

            if (length < 0)
            {
                return new BuiltinFoldResult.Fail(NegativeLength);
            }

            if (start > input.Length)
            {
                return BuiltinFoldResult.OkText(string.Empty, call.Site);
            }

            var effectiveLength = start < 1 ? length - (1 - start) : length;
            if (effectiveLength <= 0)
            {
                return BuiltinFoldResult.OkText(string.Empty, call.Site);
            }

            var startIndex = Math.Max(0, start - 1);
            var clampedLength = Math.Min(effectiveLength, input.Length - startIndex);
            return BuiltinFoldResult.OkText(input.Substring(startIndex, clampedLength), call.Site);
        },

        HoleTransfer: call =>
        {
            if (call.Arguments.Count != 3)
            {
                return new BuiltinFoldResult.Fail(NonLiteralFunctionCall);
            }

            return call.Arguments[2] is BuiltinArgument.Number { Value: < 0 }
                ? new BuiltinFoldResult.Fail(NegativeLength)
                : PassThroughSourceType(call, call.Arguments[1], call.Arguments[2]);
        },
        ReturnType: null,
        ReturnKind: default,
        UnconditionalFailReason: null);

    private static BuiltinSpec Replace() => new(
        "REPLACE",
        Evaluate: ReplaceEvaluate,
        HoleTransfer: ReplaceHoleTransfer,
        ReturnType: null,
        ReturnKind: default,
        UnconditionalFailReason: null);

    private static BuiltinFoldResult ReplaceEvaluate(BuiltinCall call)
    {
        if (call.Arguments.Count != 3
            || !TryConcreteText(call.Arguments[0], out var source)
            || !TryConcreteText(call.Arguments[1], out var pattern)
            || !TryConcreteText(call.Arguments[2], out var replacement))
        {
            return NullOrNonLiteral(call.Arguments);
        }

        if (pattern.Length == 0)
        {
            return BuiltinFoldResult.OkText(source, call.Site);
        }

        var ordinal = source.Replace(pattern, replacement, StringComparison.Ordinal);
        var ordinalIgnoreCase = source.Replace(pattern, replacement, StringComparison.OrdinalIgnoreCase);
        return string.Equals(ordinal, ordinalIgnoreCase, StringComparison.Ordinal) && IsAscii(source) && IsAscii(pattern)
            ? BuiltinFoldResult.OkText(ordinal, call.Site)
            : new BuiltinFoldResult.Fail("non-literal-expression:replace-collation-sensitive");
    }

    private static bool IsAscii(string text) => text.All(char.IsAscii);

    private static BuiltinFoldResult ReplaceHoleTransfer(BuiltinCall call)
    {
        if (call.Arguments.Count != 3)
        {
            return new BuiltinFoldResult.Fail(NonLiteralFunctionCall);
        }

        if (call.Arguments[0] is BuiltinArgument.Hole sourceHole)
        {
            return BuiltinFoldResult.OkHole(sourceHole.Type, call.Site, sourceHole.Kind);
        }

        if (call.Arguments[0] is BuiltinArgument.Unresolved { Type: { } sourceDeclaredType })
        {
            return BuiltinFoldResult.OkHole(sourceDeclaredType, call.Site, HoleKind.ArgumentIndependentReturnType);
        }

        if (call.Arguments[0] is BuiltinArgument.Text source
            && call.Arguments[1] is BuiltinArgument.Text pattern
            && call.Arguments[2] is BuiltinArgument.Hole replacementHole)
        {
            if (pattern.Value.Length == 0)
            {
                return new BuiltinFoldResult.Fail("non-literal-expression:replace-empty-pattern");
            }

            return SpliceHoleIntoTemplate(source.Value, pattern.Value, replacementHole, call.Site);
        }

        return UnresolvedOrGeneric(call.Arguments);
    }

    private static BuiltinFoldResult.Ok SpliceHoleIntoTemplate(string source, string pattern, BuiltinArgument.Hole replacement, SourceSpan site)
    {
        var parts = source.Split(pattern, StringSplitOptions.None);
        var pieces = new List<TemplatePiece>();
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length > 0)
            {
                pieces.Add(new TemplatePiece.Lit(parts[i], site, PrefixLength: 0));
            }

            if (i < parts.Length - 1)
            {
                pieces.Add(new TemplatePiece.Hole(replacement.Type, site, replacement.Kind));
            }
        }

        if (pieces.Count == 0)
        {
            pieces.Add(new TemplatePiece.Lit(string.Empty, site, PrefixLength: 0));
        }

        return new BuiltinFoldResult.Ok(pieces);
    }

    private static BuiltinSpec QuoteName() => new(
        "QUOTENAME",
        Evaluate: call =>
        {
            if (call.Arguments.Count is not (1 or 2) || !TryConcreteText(call.Arguments[0], out var input))
            {
                return NullOrNonLiteral(call.Arguments);
            }

            string? delimiter = null;
            if (call.Arguments.Count == 2 && !TryConcreteText(call.Arguments[1], out delimiter))
            {
                return NullOrNonLiteral(call.Arguments);
            }

            var quoted = QuoteNameValue(input, delimiter);
            return quoted is null
                ? new BuiltinFoldResult.Fail("non-literal-expression:quotename-null-result")
                : BuiltinFoldResult.OkText(quoted, call.Site);
        },

        HoleTransfer: call => QuoteNameHoleTransfer(call),
        ReturnType: null,
        ReturnKind: default,
        UnconditionalFailReason: null);

    private static BuiltinFoldResult QuoteNameHoleTransfer(BuiltinCall call)
    {
        if (call.Arguments.Count is not (1 or 2))
        {
            return new BuiltinFoldResult.Fail(NonLiteralFunctionCall);
        }

        var kind = call.Arguments[0] is BuiltinArgument.Hole quoteNameHole
            ? quoteNameHole.Kind
            : HoleKind.ArgumentIndependentReturnType;
        return BuiltinFoldResult.OkHole(new SqlType(SqlTypeCategory.NVarChar, Length: 258), call.Site, kind);
    }

    private static string? QuoteNameValue(string input, string? delimiter)
    {
        if (input.Length > 128 || input.Contains('\0', StringComparison.Ordinal))
        {
            return null;
        }

        if (delimiter is { Length: > 0 } && delimiter[0] == '\0')
        {
            return input;
        }

        var quoteChar = delimiter is { Length: > 0 } ? delimiter[0] : '[';
        var (open, close) = quoteChar switch
        {
            '[' or ']' => ('[', ']'),
            '(' or ')' => ('(', ')'),
            '<' or '>' => ('<', '>'),
            '{' or '}' => ('{', '}'),
            '\'' => ('\'', '\''),
            '"' => ('"', '"'),
            '`' => ('`', '`'),
            _ => (default(char), default(char)),
        };

        if (open == default)
        {
            return null;
        }

        var escaped = input.Replace(close.ToString(), $"{close}{close}", StringComparison.Ordinal);
        return $"{open}{escaped}{close}";
    }

    private static BuiltinSpec CharOrNChar(string name, int maxCodePoint, SqlTypeCategory category) => new(
        name,
        Evaluate: call =>
        {
            if (call.Arguments.Count != 1 || call.Arguments[0] is not BuiltinArgument.Number { Value: var codePoint })
            {
                return NullOrNonLiteral(call.Arguments);
            }

            if (codePoint is < 0 || codePoint > maxCodePoint)
            {
                return new BuiltinFoldResult.Fail("non-literal-expression:char-out-of-range");
            }

            if (category == SqlTypeCategory.Char && codePoint > 127)
            {
                return new BuiltinFoldResult.Fail("non-literal-expression:char-collation-sensitive");
            }

            return BuiltinFoldResult.OkText(((char)codePoint).ToString(), call.Site);
        },

        HoleTransfer: call => BuiltinFoldResult.OkHole(new SqlType(category, Length: 1), call.Site, HoleKind.ArgumentIndependentReturnType),
        ReturnType: null,
        ReturnKind: default,
        UnconditionalFailReason: null);

    private static BuiltinSpec Str() => new(
        "STR",
        Evaluate: call =>
        {
            if (call.Arguments.Count is < 1 or > 3)
            {
                return new BuiltinFoldResult.Fail(NonLiteralFunctionCall);
            }

            double numericValue;
            switch (call.Arguments[0])
            {
                case BuiltinArgument.Number n:
                    numericValue = n.Value;
                    break;
                case BuiltinArgument.DecimalValue d:
                    numericValue = (double)d.Value;
                    break;
                case BuiltinArgument.RealValue r:
                    numericValue = r.Value;
                    break;
                default:
                    return NullOrNonLiteral(call.Arguments);
            }

            var length = 10;
            if (call.Arguments.Count >= 2)
            {
                if (call.Arguments[1] is not BuiltinArgument.Number { Value: var explicitLength })
                {
                    return NullOrNonLiteral(call.Arguments);
                }

                length = explicitLength;
            }

            var decimals = 0;
            if (call.Arguments.Count == 3)
            {
                if (call.Arguments[2] is not BuiltinArgument.Number { Value: var explicitDecimals })
                {
                    return NullOrNonLiteral(call.Arguments);
                }

                decimals = explicitDecimals;
            }

            if (length < 1 || decimals < 0)
            {
                return new BuiltinFoldResult.Fail("non-literal-expression:str-length-out-of-range");
            }

            var effectiveDecimals = Math.Min(decimals, 16);
            var formatted = effectiveDecimals <= 15
                ? Math.Round(numericValue, effectiveDecimals, MidpointRounding.AwayFromZero)
                    .ToString($"F{effectiveDecimals}", System.Globalization.CultureInfo.InvariantCulture)
                : Math.Round((decimal)numericValue, 16, MidpointRounding.AwayFromZero)
                    .ToString("F16", System.Globalization.CultureInfo.InvariantCulture);
            var text = formatted.Length > length ? new string('*', length) : formatted.PadLeft(length);
            return BuiltinFoldResult.OkText(text, call.Site);
        },
        HoleTransfer: call =>
        {
            if (call.Arguments.Count is < 1 or > 3)
            {
                return new BuiltinFoldResult.Fail(NonLiteralFunctionCall);
            }

            int length;
            if (call.Arguments.Count >= 2)
            {
                if (call.Arguments[1] is not BuiltinArgument.Number lengthArgument)
                {
                    return UnresolvedOrGeneric([call.Arguments[1]]);
                }

                length = lengthArgument.Value;
            }
            else
            {
                length = 10;
            }

            if (length < 1)
            {
                return new BuiltinFoldResult.Fail("non-literal-expression:str-length-out-of-range");
            }

            return call.Arguments[0] switch
            {
                BuiltinArgument.Hole strHole => BuiltinFoldResult.OkHole(new SqlType(SqlTypeCategory.Char, Length: length), call.Site, strHole.Kind),
                BuiltinArgument.Unresolved => BuiltinFoldResult.OkHole(new SqlType(SqlTypeCategory.Char, Length: length), call.Site, HoleKind.ArgumentIndependentReturnType),
                _ => new BuiltinFoldResult.Fail(NonLiteralFunctionCall),
            };
        },
        ReturnType: null,
        ReturnKind: default,
        UnconditionalFailReason: null);

    private static BuiltinSpec NonDeterministicTyped(string name) => FixedTypeSpec(name, HoleKind.NonDeterministicTyped);

    private static BuiltinSpec FixedTypeSpec(string name, HoleKind kind) => new(
        name,
        Evaluate: null,
        HoleTransfer: null,
        ReturnType: BuiltinFunctionTypeResolver.ResolveFixedReturnType(name)
            ?? throw new InvalidOperationException($"'{name}' has no fixed return type in BuiltinFunctionTypeResolver"),
        ReturnKind: kind,
        UnconditionalFailReason: null);
}

public sealed record BuiltinSpec(
    string Name,
    Func<BuiltinCall, BuiltinFoldResult>? Evaluate,
    Func<BuiltinCall, BuiltinFoldResult>? HoleTransfer,
    SqlType? ReturnType,
    HoleKind ReturnKind,
    string? UnconditionalFailReason);
