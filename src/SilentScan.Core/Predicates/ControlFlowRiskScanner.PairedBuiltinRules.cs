using System.Text;
using SilentScan.Core.Rules;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static partial class ControlFlowRiskScanner
{
    internal sealed partial class Rule
    {
        private static readonly HashSet<string> CalendarBucketParts = new(StringComparer.OrdinalIgnoreCase)
        {
            "day", "dd", "d", "week", "wk", "ww", "month", "mm", "m", "quarter", "qq", "q", "year", "yy", "yyyy",
        };

        private bool ComparesLetterCase(ScalarExpression first, ScalarExpression second, ModuleWalker walker)
        {
            ScalarExpression[] sides = [UnwrapParens(first)!, UnwrapParens(second)!];
            return !sides.All(IsCaseFolded)
                && sides.OfType<ColumnReferenceExpression>().Any(column =>
                    TypeOf(column, walker) is { IsStringFamily: true } type
                    && (type.Collation ?? catalog.DefaultCollation)?.Name.Contains("_CI", StringComparison.OrdinalIgnoreCase) == true);
        }

        private static bool IsCaseFolded(ScalarExpression expression) =>
            expression is FunctionCall { FunctionName.Value: var name }
            && (name.Equals("UPPER", StringComparison.OrdinalIgnoreCase) || name.Equals("LOWER", StringComparison.OrdinalIgnoreCase));

        [System.Text.RegularExpressions.GeneratedRegex(@"%(?<lead>%|(?<flags>[-+0 #]*\d*(?:\.\d+)?)(?<size>I64|h|l)?(?<kind>[diouxXs]))")]
        private static partial System.Text.RegularExpressions.Regex MessageSpecifierRegex();

        private string? CorrectedSpecifiers(string format, IList<ScalarExpression> arguments, ModuleWalker walker)
        {
            if (format.Contains('*', StringComparison.Ordinal))
            {
                return null;
            }

            var next = 1;
            var mismatched = false;
            var corrected = MessageSpecifierRegex().Replace(format, match =>
            {
                if (match.Groups["lead"].Value == "%" || next >= arguments.Count)
                {
                    return match.Value;
                }

                var type = TypeOf(arguments[next++], walker)?.Category;
                if (SpecifierFor(type, match.Groups["size"].Value, match.Groups["kind"].Value) is not { } replacement)
                {
                    return match.Value;
                }

                mismatched = true;
                return "%" + match.Groups["flags"].Value + replacement;
            });

            return mismatched ? corrected : null;
        }

        private static string? SpecifierFor(SqlTypeCategory? type, string size, string kind)
        {
            var isText = kind == "s";
            return type switch
            {
                SqlTypeCategory.BigInt when isText || size != "I64" => "I64d",
                SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int when isText || size == "I64" => "d",
                SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar when !isText => "s",
                _ => null,
            };
        }

        private void InspectLiteralRelabelledAsUtf8(ScalarExpression column, ScalarExpression other, ModuleWalker walker)
        {
            if (UnwrapParens(other) is not StringLiteral { IsNational: false } literal
                || literal.Value.All(char.IsAscii)
                || catalog.DefaultCollation is not { IsUtf8: false }
                || UnwrapParens(column) is not ColumnReferenceExpression reference
                || TypeOf(reference, walker) is not { IsNonUnicodeString: true, Collation.IsUtf8: true })
            {
                return;
            }

            EmitRewritable(
                ControlFlowRiskFindingKind.Utf8ColumnComparedWithCodePageLiteral, literal,
                $"'{literal.Value}' keeps its code page bytes when it takes the column's UTF-8 collation, so the comparison matches the wrong rows.",
                walker, literal,
                $"N'{literal.Value.Replace("'", "''", StringComparison.Ordinal)}'");
        }

        private const int LastSystemMessageNumber = 12999;

        private const int FormatMessageLimit = 2047;

        private const decimal LargestIgnoredGeographyBuffer = 0.006356752m;

        private static bool IsGeographyPoint(FunctionCall node) =>
            node.CallTarget is ExpressionCallTarget
            {
                Expression: FunctionCall { FunctionName.Value: var method, CallTarget: UserDefinedTypeCallTarget type, Parameters: [_, _, IntegerLiteral { Value: "4326" }] },
            }
            && method.Equals("Point", StringComparison.OrdinalIgnoreCase)
            && type.SchemaObjectName.BaseIdentifier.Value.Equals("geography", StringComparison.OrdinalIgnoreCase);

        private void InspectGeographyBuffer(FunctionCall node, ModuleWalker walker)
        {
            var arguments = node.Parameters;
            if (!node.FunctionName.Value.Equals("STBuffer", StringComparison.OrdinalIgnoreCase)
                || arguments.Count != 1
                || !IsGeographyPoint(node)
                || LiteralComparisonFolder.TryFoldToNumeric(arguments[0]) is not { } distance
                || distance == 0 || Math.Abs(distance) > LargestIgnoredGeographyBuffer)
            {
                return;
            }

            var written = GlobalReadAfterResetDetector.TextOf(node, node);
            var argument = GlobalReadAfterResetDetector.TextOf(arguments[0], arguments[0]);
            var open = written.LastIndexOf(argument, StringComparison.Ordinal);
            EmitRewritable(
                ControlFlowRiskFindingKind.GeographyBufferIgnored, node,
                "STBuffer with a distance this small returns the input unchanged on an Earth-sized ellipsoid.",
                walker, node, written[..open] + "1" + written[(open + argument.Length)..]);
        }

        private bool IsFractionalValue(ScalarExpression argument, ModuleWalker walker) => UnwrapParens(argument) switch
        {
            VariableReference or ColumnReferenceExpression => TypeOf(argument, walker) is
                { Category: SqlTypeCategory.Decimal, Scale: > 0 }
                or { Category: SqlTypeCategory.Float or SqlTypeCategory.Real },
            BinaryExpression
            {
                BinaryExpressionType: BinaryExpressionType.Add or BinaryExpressionType.Subtract
                    or BinaryExpressionType.Multiply or BinaryExpressionType.Divide,
            } binary => IsFractionalValue(binary.FirstExpression, walker) || IsFractionalValue(binary.SecondExpression, walker),
            _ => false,
        };

        private void EmitTruncatedIntegerArgument(string functionName, ScalarExpression argument, ModuleWalker walker)
        {
            var written = GlobalReadAfterResetDetector.TextOf(argument, argument);
            EmitRewritable(
                ControlFlowRiskFindingKind.FractionTruncatedByIntegerArgument, argument,
                $"{functionName} takes a whole number here, so the fraction of {written} is dropped with no error.",
                walker, argument, $"CEILING({written})");
        }

        private void InspectIntegerArguments(string functionName, IEnumerable<ScalarExpression> arguments, ModuleWalker walker)
        {
            foreach (var argument in arguments.Where(argument => IsFractionalValue(argument, walker)))
            {
                EmitTruncatedIntegerArgument(functionName, argument, walker);
            }
        }

        private void InspectCoercedArgument(FunctionCall node, ModuleWalker walker)
        {
            var arguments = node.Parameters;
            switch (node.FunctionName.Value.ToUpperInvariant())
            {
                case "DATE_BUCKET" when arguments.Count == 3
                    && WriteLossClassifier.DatePartName(arguments[0]) is { } part && CalendarBucketParts.Contains(part)
                    && TypeOf(arguments[2], walker) is { Category: SqlTypeCategory.DateTimeOffset }:
                    EmitRewritable(
                        ControlFlowRiskFindingKind.DateBucketOffsetBucketsInUtc, node,
                        "DATE_BUCKET puts a datetimeoffset value into day or larger buckets by its UTC instant, so it can fall in the previous or next local day.",
                        walker, node,
                        $"DATE_BUCKET({GlobalReadAfterResetDetector.TextOf(arguments[0], arguments[0])}, {GlobalReadAfterResetDetector.TextOf(arguments[1], arguments[1])}, CAST({GlobalReadAfterResetDetector.TextOf(arguments[2], arguments[2])} AS DATETIME2))");
                    break;
                case "EDIT_DISTANCE" or "EDIT_DISTANCE_SIMILARITY" or "JARO_WINKLER_DISTANCE" or "JARO_WINKLER_SIMILARITY"
                    when arguments.Count >= 2 && ComparesLetterCase(arguments[0], arguments[1], walker):
                    var rest = string.Concat(arguments.Skip(2).Select(extra => ", " + GlobalReadAfterResetDetector.TextOf(extra, extra)));
                    EmitRewritable(
                        ControlFlowRiskFindingKind.FuzzyMatchIgnoresCaseInsensitivity, node,
                        $"{node.FunctionName.Value} compares character codes, so it counts differences in letter case that the column collation ignores.",
                        walker, node,
                        $"{node.FunctionName.Value}(UPPER({GlobalReadAfterResetDetector.TextOf(arguments[0], arguments[0])}), UPPER({GlobalReadAfterResetDetector.TextOf(arguments[1], arguments[1])}){rest})");
                    break;
                case "FORMATMESSAGE" when arguments.Count > 1
                    && arguments[0] is StringLiteral message
                    && CorrectedSpecifiers(message.Value, arguments, walker) is { } corrected:
                    var values = string.Concat(arguments.Skip(1).Select(value => ", " + GlobalReadAfterResetDetector.TextOf(value, value)));
                    EmitRewritable(
                        ControlFlowRiskFindingKind.FormatMessageSpecifierTypeMismatch, node,
                        "A FORMATMESSAGE specifier does not match the type of its argument, so the function returns an error message as text and raises no error.",
                        walker, node,
                        $"FORMATMESSAGE({(message.IsNational ? "N" : string.Empty)}'{corrected.Replace("'", "''", StringComparison.Ordinal)}'{values})");
                    break;
                case "CHARINDEX" when arguments.Count >= 2:
                    InspectLiteralRelabelledAsUtf8(arguments[1], arguments[0], walker);
                    break;
                case "TERTIARY_WEIGHTS" when arguments.Count == 1
                    && UnwrapParens(arguments[0]) is ColumnReferenceExpression weighed
                    && TypeOf(weighed, walker) is { IsNonUnicodeString: true } weighedType
                    && (weighedType.Collation ?? catalog.DefaultCollation)?.Name is { } collationName
                    && !OrderByCollationTertiaryKeyScanner.TertiarySortCollations.Contains(collationName):
                    EmitRewritable(
                        ControlFlowRiskFindingKind.TertiaryWeightsAlwaysNull, node,
                        $"TERTIARY_WEIGHTS returns NULL for every value under the collation {collationName}.",
                        walker, node,
                        $"TERTIARY_WEIGHTS({GlobalReadAfterResetDetector.TextOf(weighed, weighed)} COLLATE SQL_Latin1_General_Pref_CP1_CI_AS)");
                    break;
                case "FORMATMESSAGE" when arguments.Count >= 1
                    && arguments[0] is IntegerLiteral number
                    && int.TryParse(number.Value, System.Globalization.CultureInfo.InvariantCulture, out var messageId)
                    && messageId <= LastSystemMessageNumber:
                    EmitRewritable(
                        ControlFlowRiskFindingKind.FormatMessageSystemNumberIsNull, node,
                        $"FORMATMESSAGE returns NULL for system message {number.Value}.",
                        walker, node, $"FORMATMESSAGE('message {number.Value}')");
                    break;
                case "ROUND" when arguments.Count == 3 && IsFractionalValue(arguments[2], walker):
                    EmitTruncatedIntegerArgument(node.FunctionName.Value, arguments[2], walker);
                    break;
                case "SUBSTRING" or "STUFF" when arguments.Count >= 3:
                    InspectIntegerArguments(node.FunctionName.Value, [arguments[1], arguments[2]], walker);
                    break;
                case "REPLICATE" when arguments.Count == 2:
                    InspectIntegerArguments(node.FunctionName.Value, [arguments[1]], walker);
                    break;
                case "SPACE" when arguments.Count == 1:
                    InspectIntegerArguments(node.FunctionName.Value, [arguments[0]], walker);
                    break;
                case "DATEFROMPARTS" when arguments.Count == 3:
                    InspectIntegerArguments(node.FunctionName.Value, arguments, walker);
                    break;
                case "DATE_BUCKET" when arguments.Count >= 3 && IsFractionalValue(arguments[1], walker):
                    EmitTruncatedIntegerArgument(node.FunctionName.Value, arguments[1], walker);
                    break;
                case "FORMATMESSAGE" when arguments.Count >= 1
                    && (arguments[0] is StringLiteral { Value.Length: > FormatMessageLimit } literalFormat && !literalFormat.Value.Contains('%')
                        || arguments[0] is VariableReference or ColumnReferenceExpression
                        && TypeOf(arguments[0], walker) is { IsStringFamily: true } formatType
                        && (formatType.IsMax || formatType.Length > FormatMessageLimit)):
                    EmitRewritable(
                        ControlFlowRiskFindingKind.FormatMessageCutsLongFormat, node,
                        "FORMATMESSAGE keeps at most 2047 characters of its format string, so a longer value is cut with no error.",
                        walker, node, GlobalReadAfterResetDetector.TextOf(arguments[0], arguments[0]));
                    break;
                case "VECTORPROPERTY" when arguments.Count == 2
                    && UnwrapParens(arguments[1]) is StringLiteral property
                    && !property.Value.TrimEnd(' ').Equals("BaseType", StringComparison.OrdinalIgnoreCase)
                    && !property.Value.TrimEnd(' ').Equals("Dimensions", StringComparison.OrdinalIgnoreCase):
                    EmitRewritable(
                        ControlFlowRiskFindingKind.VectorPropertyUnknownName, node,
                        $"VECTORPROPERTY knows only 'BaseType' and 'Dimensions'; '{property.Value}' returns NULL with no error.",
                        walker, node, $"VECTORPROPERTY({GlobalReadAfterResetDetector.TextOf(arguments[0], arguments[0])}, 'Dimensions')");
                    break;
            }
        }

        private void InspectPairedBuiltinCall(FunctionCall node, ModuleWalker walker)
        {
            if (node.CallTarget is not null)
            {
                InspectGeographyBuffer(node, walker);
                return;
            }

            InspectCoercedArgument(node, walker);

            var name = node.FunctionName.Value;
            if (name.Equals("EOMONTH", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count == 2
                && IsNullOrTypedNull(node.Parameters[1]))
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.EomonthNullMonthAsZero,
                    node,
                    "EOMONTH(start_date, NULL) ignores the NULL month offset and returns the end of start_date's own month instead of NULL.",
                    walker,
                    node,
                    "CAST(NULL AS DATE)");
            }
            else if (name.Equals("DECOMPRESS", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count == 1
                && UnwrapParens(node.Parameters[0]) is BinaryLiteral { Value: "0x" or "0X" })
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.DecompressEmptyBinaryNoError,
                    node,
                    "DECOMPRESS(0x) skips the gzip check and returns an empty value instead of raising an error or returning NULL.",
                    walker,
                    node,
                    "CAST(NULL AS VARBINARY(MAX))");
            }
            else if (name.Equals("SET_BIT", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count == 3
                && LiteralComparisonFolder.TryFoldToNumeric(node.Parameters[2]) is { } bitValue
                && bitValue is not (0m or 1m)
                && TypeOf(node.Parameters[0], walker) is { IsBinaryFamily: true })
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.SetBitInvalidValue,
                    node,
                    "SET_BIT on a binary value uses only the low byte of an out-of-range bit value instead of raising an error.",
                    walker,
                    node,
                    $"SET_BIT({GlobalReadAfterResetDetector.TextOf(node.Parameters[0], node.Parameters[0])}, {GlobalReadAfterResetDetector.TextOf(node.Parameters[1], node.Parameters[1])}, {(decimal.Remainder(bitValue, 256m) == 0m ? 1 : 0)})");
            }
            else if (name.Equals("STUFF", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count == 4
                && IsNullOrTypedNull(node.Parameters[3]))
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.StuffNullReplacementDeletesChars,
                    node,
                    "STUFF(expression, start, length, NULL) treats the NULL replacement as an empty string and deletes length characters instead of returning NULL.",
                    walker,
                    node,
                    "CAST(NULL AS VARCHAR(8000))");
            }
            else if (name.Equals("DATETIMEFROMPARTS", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count == 7
                && LiteralComparisonFolder.TryFoldToNumeric(node.Parameters[6]) is { } ms
                && decimal.Truncate(ms) == ms
                && ms is >= 0m and <= 999m
                && (int)ms % 10 is not (0 or 3 or 7))
            {
                var arguments = string.Join(", ", node.Parameters.Select(p => GlobalReadAfterResetDetector.TextOf(p, p)));
                EmitRewritable(
                    ControlFlowRiskFindingKind.DateTimeFromPartsMsRounding,
                    node,
                    $"DATETIMEFROMPARTS rounds millisecond {(int)ms} to 1/300-second DATETIME ticks.",
                    walker,
                    node,
                    $"DATETIME2FROMPARTS({arguments}, 3)");
            }
            else if (name.Equals("REVERSE", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count == 1
                && UnwrapParens(node.Parameters[0]) is StringLiteral { IsNational: true } revLit)
            {
                InspectReverseSurrogates(node.Parameters[0], revLit, walker);
            }
            else if (name.Equals("TEXTVALID", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count == 2
                && (IsLiteralNullExpression(node.Parameters[0]) || IsLiteralNullExpression(node.Parameters[1])))
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.TextvalidNullReturnsZero,
                    node,
                    "TEXTVALID() returns non-NULL 0 instead of NULL when either argument is NULL.",
                    walker,
                    node,
                    "CAST(NULL AS INT)");
            }
            else if ((name.Equals("VERIFYSIGNEDBYCERT", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("VERIFYSIGNEDBYASYMKEY", StringComparison.OrdinalIgnoreCase))
                && node.Parameters.Count == 3
                && !IsLiteralNullExpression(node.Parameters[0])
                && (IsLiteralNullExpression(node.Parameters[1]) || IsLiteralNullExpression(node.Parameters[2])))
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.VerifySignedNullReturnsZero,
                    node,
                    $"{name.ToUpperInvariant()}() returns 0 instead of NULL when clear_text or signature is NULL.",
                    walker,
                    node,
                    "CAST(NULL AS INT)");
            }
            else if (name.Equals("CHANGE_TRACKING_IS_COLUMN_IN_MASK", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count == 2
                && (IsLiteralNullExpression(node.Parameters[0]) || IsLiteralNullExpression(node.Parameters[1])
                    || NamesAMissingColumn(node.Parameters[0])))
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.ChangeTrackingMaskNullArgs,
                    node,
                    "CHANGE_TRACKING_IS_COLUMN_IN_MASK() returns non-NULL 0 when column_id is NULL and non-NULL 1 when change_columns is NULL.",
                    walker,
                    node,
                    "CAST(NULL AS INT)");
            }
            else if (name.Equals("QUOTENAME", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count == 2
                && IsUnsupportedQuoteDelimiter(node.Parameters[1]))
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.QuotenameInvalidQuoteReturnsNull,
                    node,
                    "QUOTENAME() returns NULL for unsupported quote characters and unquoted text for CHAR(0)/NCHAR(0).",
                    walker,
                    node,
                    $"QUOTENAME({GlobalReadAfterResetDetector.TextOf(node.Parameters[0], node.Parameters[0])})");
            }
            else if (name.Equals("STR", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count is 2 or 3
                && IsStrOutOfRange(node.Parameters))
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.StrOutOfRangeReturnsNull,
                    node,
                    "STR() silently returns NULL when length <= 0, length > 8000, or decimal < 0.",
                    walker,
                    node,
                    $"CAST({GlobalReadAfterResetDetector.TextOf(node.Parameters[0], node.Parameters[0])} AS VARCHAR(8000))");
            }
            else if (name.Equals("ROUND", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count == 3
                && IsNullOrTypedNull(node.Parameters[2]))
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.RoundNullFunctionIgnored,
                    node,
                    "ROUND(expression, length, NULL) treats the NULL third argument as 0 and rounds instead of returning NULL.",
                    walker,
                    node,
                    "CAST(NULL AS FLOAT)");
            }
            else if (name.Equals("ROUND", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count == 3
                && IsNonIntegerNumericLiteral(node.Parameters[2], out var roundModeText))
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.RoundFractionalFunction,
                    node,
                    $"ROUND() silently truncates the fractional third argument {roundModeText} toward zero.",
                    walker,
                    node.Parameters[2],
                    $"CAST(ROUND(CAST({roundModeText} AS DECIMAL(38, 10)), 0) AS INT)");
            }
            else if (name.Equals("DATE_BUCKET", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count >= 3
                && IsNonIntegerNumericLiteral(node.Parameters[1], out var bucketWidthText))
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.DateBucketFractionalWidth,
                    node,
                    $"DATE_BUCKET() silently truncates the fractional bucket width {bucketWidthText} toward zero.",
                    walker,
                    node.Parameters[1],
                    $"CAST(ROUND(CAST({bucketWidthText} AS DECIMAL(38, 10)), 0) AS INT)");
            }
            else if (name.Equals("BASE64_ENCODE", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count == 2
                && IsNullOrTypedNull(node.Parameters[1]))
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.Base64EncodeNullUrlSafe,
                    node,
                    "BASE64_ENCODE(expression, NULL) treats the NULL url_safe flag as 0 instead of returning NULL.",
                    walker,
                    node,
                    "CAST(NULL AS VARCHAR(MAX))");
            }
            else if (name.Equals("REGEXP_INSTR", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count >= 5
                && IsNullOrTypedNull(node.Parameters[4]))
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.RegexpInstrNullOption,
                    node,
                    "REGEXP_INSTR(..., NULL) treats the NULL return_option argument as 0 instead of returning NULL.",
                    walker,
                    node,
                    "CAST(NULL AS INT)");
            }
            else if (name.Equals("PATINDEX", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count == 2
                && (IsTypedNullOfCategory(node.Parameters[1], SqlTypeCategory.Text)
                    || IsNullOrTypedNull(node.Parameters[0]) && IsColumnOfLegacyText(node.Parameters[1], walker)))
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.PatindexNullTextReturnsZero,
                    node,
                    "PATINDEX(pattern, CAST(NULL AS TEXT)) silently returns 0 instead of NULL.",
                    walker,
                    node,
                    "CAST(NULL AS INT)");
            }
            else if (name.Equals("JSON_MODIFY", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count == 3
                && (IsNativeJsonExpression(node.Parameters[0]) || IsColumnOfType(node.Parameters[0], SqlTypeCategory.Json, walker))
                && IsNullOrTypedNull(node.Parameters[1]))
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.JsonModifyNativeNullPath,
                    node,
                    "JSON_MODIFY() on native JSON with a NULL path silently returns the unchanged document instead of NULL.",
                    walker,
                    node,
                    "CAST(NULL AS JSON)");
            }
            else if (name.Equals("STRING_AGG", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count == 2
                && IsNullOrTypedNull(node.Parameters[1]))
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.StringAggNullSeparator,
                    node,
                    "STRING_AGG() with a NULL separator silently concatenates values with an empty separator instead of returning NULL.",
                    walker,
                    node,
                    "CAST(NULL AS NVARCHAR(MAX))");
            }
            else if (name.Equals("NCHAR", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count == 1
                && CodePointOf(node.Parameters[0]) is { } cp
                && cp is >= 0xD800 and <= 0xDFFF)
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.NcharLoneSurrogate,
                    node,
                    $"NCHAR({cp}) produces an unpaired UTF-16 surrogate half.",
                    walker,
                    node,
                    "NCHAR(65533)");
            }
            else if (name.Equals("REGEXP_REPLACE", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count >= 3
                && UnwrapParens(node.Parameters[1]) is StringLiteral { Value: "" })
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.RegexpReplaceEmptyPattern,
                    node,
                    "REGEXP_REPLACE() with an empty pattern silently returns the input unchanged.",
                    walker,
                    node,
                    $"CONCAT({GlobalReadAfterResetDetector.TextOf(node.Parameters[2], node.Parameters[2])}, {GlobalReadAfterResetDetector.TextOf(node.Parameters[0], node.Parameters[0])})");
            }
            else if (name.Equals("STR", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count == 3
                && IsNullOrTypedNull(node.Parameters[2]))
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.StrNullDecimalAsZero,
                    node,
                    "STR(number, length, NULL) silently treats the NULL decimal argument as 0 instead of returning NULL.",
                    walker,
                    node,
                    "CAST(NULL AS VARCHAR(8000))");
            }
            else if (name.Equals("FORMATMESSAGE", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count >= 2
                && UnwrapParens(node.Parameters[0]) is StringLiteral { Value: var fmt }
                && fmt.Contains("%s", StringComparison.Ordinal)
                && node.Parameters.Skip(1).Any(IsNullOrTypedNull))
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.FormatMessageNullArgAsText,
                    node,
                    "FORMATMESSAGE() substitutes literal '(null)' for NULL arguments in %s placeholders instead of returning NULL.",
                    walker,
                    node,
                    "CAST(NULL AS NVARCHAR(MAX))");
            }
            else if (name is not null
                && (name.Equals("UNICODE", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("SUBSTRING", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("STUFF", StringComparison.OrdinalIgnoreCase)))
            {
                InspectUnicodeSurrogateSplit(node, node.Parameters, walker);
            }
        }

        private bool IsTypedNullOfCategory(ScalarExpression expression, SqlTypeCategory category) =>
            UnwrapParens(expression) switch
            {
                CastCall cast when UnwrapParens(cast.Parameter) is NullLiteral =>
                    SqlTypeReferenceResolver.Resolve(cast.DataType, null, catalog.TypeAliases)?.Category == category,
                ConvertCall convert when UnwrapParens(convert.Parameter) is NullLiteral =>
                    SqlTypeReferenceResolver.Resolve(convert.DataType, null, catalog.TypeAliases)?.Category == category,
                _ => false,
            };

        private static bool IsNullOrTypedNull(ScalarExpression expression) =>
            UnwrapParens(expression) switch
            {
                NullLiteral => true,
                CastCall cast => UnwrapParens(cast.Parameter) is NullLiteral,
                ConvertCall convert => UnwrapParens(convert.Parameter) is NullLiteral,
                _ => false,
            };

        private const int HexPrefixLength = 2;

        private static int? CodePointOf(ScalarExpression expression) => UnwrapParens(expression) switch
        {
            IntegerLiteral literal when int.TryParse(literal.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var decimalValue) => decimalValue,
            BinaryLiteral binary when int.TryParse(binary.Value.AsSpan(HexPrefixLength), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hexValue) => hexValue,
            _ => null,
        };

        private static bool IsColumnOfType(ScalarExpression expression, SqlTypeCategory category, ModuleWalker walker) =>
            UnwrapParens(expression) is ColumnReferenceExpression column
            && walker.ResolveCatalogColumn(column, walker.CurrentScopeChain())?.Column.Type?.Category == category;

        private static bool IsColumnOfLegacyText(ScalarExpression expression, ModuleWalker walker) =>
            IsColumnOfType(expression, SqlTypeCategory.Text, walker);

        private bool IsNativeJsonExpression(ScalarExpression expression) =>
            UnwrapParens(expression) switch
            {
                CastCall cast => SqlTypeReferenceResolver.Resolve(cast.DataType, null, catalog.TypeAliases)?.Category == SqlTypeCategory.Json,
                ConvertCall convert => SqlTypeReferenceResolver.Resolve(convert.DataType, null, catalog.TypeAliases)?.Category == SqlTypeCategory.Json,
                _ => false,
            };

        private static bool LacksACharacterOf(Collation? collation, string text)
        {
            if (CollationCodePageCatalog.TryGetCodePage(collation?.Name) is not { } codePage
                || CodePagesEncodingProvider.Instance.GetEncoding(codePage, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback) is not { } encoding)
            {
                return false;
            }

            return !string.Equals(encoding.GetString(encoding.GetBytes(text)), text, StringComparison.Ordinal);
        }

        public void OnEnterRegexpLikePredicate(RegexpLikePredicate node, ModuleWalker walker)
        {
            if (UnwrapParens(node.Pattern) is not StringLiteral { IsNational: true, Value: var pattern }
                || pattern.All(char.IsAscii))
            {
                return;
            }

            var text = UnwrapParens(node.Text);
            var textType = text switch
            {
                CastCall cast => SqlTypeReferenceResolver.Resolve(cast.DataType, null, catalog.TypeAliases),
                ConvertCall convert => SqlTypeReferenceResolver.Resolve(convert.DataType, null, catalog.TypeAliases),
                ColumnReferenceExpression col => walker.ResolveCatalogColumn(col, walker.CurrentScopeChain())?.Column.Type,
                VariableReference variable => TypeOf(variable, walker),
                _ => null,
            };
            if (textType is not { Category: SqlTypeCategory.Char or SqlTypeCategory.VarChar, IsMax: false }
                || textType.Collation?.IsUtf8 == true
                || !LacksACharacterOf(textType.Collation ?? catalog.DefaultCollation, pattern))
            {
                return;
            }

            EmitRewritable(
                ControlFlowRiskFindingKind.RegexpLikeUnicodePatternOnVarChar,
                node,
                "REGEXP_LIKE() converts the Unicode pattern to non-Unicode VARCHAR, turning unrepresentable characters into '?' quantifiers.",
                walker,
                node.Text,
                $"CAST({GlobalReadAfterResetDetector.TextOf(node.Text, node.Text)} AS NVARCHAR(MAX))");
        }

        public void OnEnterRightFunctionCall(RightFunctionCall node, ModuleWalker walker) =>
            InspectUnicodeSurrogateSplit(node, node.Parameters, walker);

        private void InspectUnicodeSurrogateSplit(TSqlFragment node, IList<ScalarExpression> parameters, ModuleWalker walker)
        {
            if (parameters.Count == 0)
            {
                return;
            }

            if (UnwrapParens(parameters[0]) is not StringLiteral { IsNational: true } literal
                || !CutsSurrogatePair(node, parameters, literal.Value)
                || (literal.Collation?.Value ?? catalog.DefaultCollation?.Name) is not { Length: > 0 } collationName)
            {
                return;
            }

            var collation = new Collation(collationName);
            if (collation.UnicodeSliceFactor >= 2)
            {
                return;
            }

            var originalText = GlobalReadAfterResetDetector.TextOf(node, node);
            var targetLiteral = $"N'{literal.Value.Replace("'", "''", StringComparison.Ordinal)}' COLLATE Latin1_General_100_CI_AS_SC";
            var targetText = literal.Collation is not null
                ? originalText.Replace(collationName, "Latin1_General_100_CI_AS_SC", StringComparison.OrdinalIgnoreCase)
                : originalText.Replace(GlobalReadAfterResetDetector.TextOf(parameters[0], parameters[0]), targetLiteral, StringComparison.Ordinal);
            EmitRewritable(
                ControlFlowRiskFindingKind.UnicodeSurrogateSplit,
                node,
                "Non-_SC collation operates on UTF-16 code units and splits supplementary characters into lone surrogates.",
                walker,
                node,
                targetText);
        }

        private static bool CutsSurrogatePair(TSqlFragment node, IList<ScalarExpression> parameters, string text)
        {
            var name = (node as FunctionCall)?.FunctionName.Value.ToUpperInvariant();
            if (name == "UNICODE")
            {
                return text.Length > 1 && char.IsSurrogatePair(text, 0);
            }

            var cuts = (name, node) switch
            {
                (_, LeftFunctionCall) when IntegerAt(parameters, 1) is { } count => [count],
                (_, RightFunctionCall) when IntegerAt(parameters, 1) is { } count => [text.Length - count],
                ("SUBSTRING" or "STUFF", _) when IntegerAt(parameters, 1) is { } start && IntegerAt(parameters, 2) is { } length =>
                    new[] { start - 1, start - 1 + length },
                _ => [],
            };

            return cuts.Any(cut => cut > 0 && cut < text.Length && char.IsSurrogatePair(text, cut - 1));
        }

        private static int? IntegerAt(IList<ScalarExpression> parameters, int index) =>
            index < parameters.Count && UnwrapParens(parameters[index]) is IntegerLiteral literal
            && int.TryParse(literal.Value, System.Globalization.CultureInfo.InvariantCulture, out var value)
                ? value
                : null;

        private static bool IsNonIntegerNumericLiteral(ScalarExpression expression, out string literalText)
        {
            var unwrapped = UnwrapParens(expression);
            if (unwrapped is NumericLiteral numeric
                && decimal.TryParse(numeric.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
                && value != decimal.Truncate(value))
            {
                literalText = numeric.Value;
                return true;
            }

            literalText = string.Empty;
            return false;
        }

        private void InspectMoneyLiteralRounding(MoneyLiteral node, ModuleWalker walker)
        {
            var dot = node.Value.IndexOf('.', StringComparison.Ordinal);
            if (dot < 0 || node.Value.Length - dot - 1 <= 4 || !node.Value[(dot + 5)..].Any(c => c is >= '1' and <= '9'))
            {
                return;
            }

            var digits = node.Value.Length - dot - 1;
            var digitsText = node.Value.TrimStart('$');
            if (digits > 38 || digitsText.Length > 38)
            {
                return;
            }

            EmitRewritable(
                ControlFlowRiskFindingKind.MoneyLiteralRounding,
                node,
                $"The MONEY literal {node.Value} has more than four decimal places and is rounded to four.",
                walker,
                node,
                $"CAST({digitsText} AS DECIMAL(38, {digits.ToString(CultureInfo.InvariantCulture)}))");
        }

        private void InspectRaiserrorLowSeverityBeforeErrorCheck(IList<TSqlStatement> statements, ModuleWalker walker)
        {
            for (var i = 0; i < statements.Count; i++)
            {
                if (statements[i] is not RaiseErrorStatement
                    {
                        RaiseErrorOptions: RaiseErrorOptions.None,
                        SecondParameter: IntegerLiteral { Value: var severityText },
                    } raise
                    || !int.TryParse(severityText, NumberStyles.None, CultureInfo.InvariantCulture, out var severity)
                    || severity > 10)
                {
                    continue;
                }

                var checksError = false;
                for (var j = i + 1; j < statements.Count && !checksError; j++)
                {
                    var finder = new GlobalErrorFinder();
                    statements[j].Accept(finder);
                    checksError = finder.Found;
                }

                if (checksError)
                {
                    EmitRewritable(
                        ControlFlowRiskFindingKind.RaiserrorLowSeverityLeavesErrorZero,
                        raise,
                        "RAISERROR with severity 10 or lower and no WITH SETERROR leaves @@ERROR at 0, so the later @@ERROR check sees success.",
                        walker,
                        raise,
                        GlobalReadAfterResetDetector.TextOf(raise, raise).TrimEnd().TrimEnd(';') + " WITH SETERROR;");
                }
            }
        }

        private sealed class GlobalErrorFinder : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void ExplicitVisit(GlobalVariableExpression node)
            {
                if (node.Name.Equals("@@ERROR", StringComparison.OrdinalIgnoreCase))
                {
                    Found = true;
                }
            }
        }

        public void OnEnterMoneyLiteral(MoneyLiteral node, ModuleWalker walker) => InspectMoneyLiteralRounding(node, walker);

        public void OnEnterTryParseCall(TryParseCall node, ModuleWalker walker) =>
            InspectParsePitfalls(node, node.StringValue, node.DataType, isTryParse: true, walker);

        public void OnEnterParseCall(ParseCall node, ModuleWalker walker) =>
            InspectParsePitfalls(node, node.StringValue, node.DataType, isTryParse: false, walker);


        private static bool IsLiteralNullExpression(ScalarExpression expr) => UnwrapParens(expr) switch
        {
            NullLiteral => true,
            CastCall cast => IsLiteralNullExpression(cast.Parameter),
            ConvertCall convert => IsLiteralNullExpression(convert.Parameter),
            _ => false,
        };

        private bool NamesAMissingColumn(ScalarExpression expression)
        {
            if (UnwrapParens(expression) is not FunctionCall
                {
                    CallTarget: null,
                    FunctionName.Value: var property,
                    Parameters: [FunctionCall { CallTarget: null, FunctionName.Value: var identify, Parameters: [StringLiteral table] }, StringLiteral column, StringLiteral attribute],
                }
                || !property.Equals("COLUMNPROPERTY", StringComparison.OrdinalIgnoreCase)
                || !identify.Equals("OBJECT_ID", StringComparison.OrdinalIgnoreCase)
                || !attribute.Value.Equals("ColumnId", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var parts = table.Value.Split('.').Select(part => part.Trim('[', ']')).ToList();
            return parts.Count <= 2
                && catalog.Find(catalog.ResolveSynonymName(parts.Count == 2 ? $"{parts[0]}.{parts[1]}" : $"dbo.{parts[0]}")) is { } named
                && !named.Columns.Any(known => catalog.IdentifierComparer.Equals(known.Name, column.Value));
        }

        private static bool IsUnsupportedQuoteDelimiter(ScalarExpression expr)
        {
            var unwrapped = UnwrapParens(expr);
            if (unwrapped is StringLiteral { Value: var q })
            {
                if (q.Length == 0)
                {
                    return false;
                }

                return q[0] is not ('"' or '\'' or '`' or '[' or ']' or '(' or ')' or '<' or '>' or '{' or '}');
            }

            if (unwrapped is FunctionCall
                {
                    CallTarget: null,
                    Parameters.Count: 1,
                } fn
                && (fn.FunctionName.Value.Equals("CHAR", StringComparison.OrdinalIgnoreCase)
                    || fn.FunctionName.Value.Equals("NCHAR", StringComparison.OrdinalIgnoreCase))
                && LiteralComparisonFolder.TryFoldToNumeric(fn.Parameters[0]) is 0m)
            {
                return true;
            }

            return false;
        }

        private static bool IsStrOutOfRange(IList<ScalarExpression> parameters)
        {
            if (LiteralComparisonFolder.TryFoldToNumeric(parameters[1]) is { } len
                && (len < 1m || len > 8000m))
            {
                return true;
            }

            return parameters.Count == 3
                && LiteralComparisonFolder.TryFoldToNumeric(parameters[2]) is { } dec
                && dec < 0m;
        }

        private void InspectReverseSurrogates(ScalarExpression arg, StringLiteral lit, ModuleWalker walker)
        {
            var hasSurrogatePair = false;
            for (var i = 0; i + 1 < lit.Value.Length; i++)
            {
                if (char.IsSurrogatePair(lit.Value[i], lit.Value[i + 1]))
                {
                    hasSurrogatePair = true;
                    break;
                }
            }

            if (!hasSurrogatePair)
            {
                return;
            }

            var collation = lit.Collation?.Value is { } explicitName ? new Collation(explicitName) : catalog.DefaultCollation;
            if (collation is not null && SupplementaryCharacters.HoldsSupplementaryCharacters(collation))
            {
                return;
            }

            if (lit.Collation is { } explicitCollation)
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.ReverseSplitsSurrogates,
                    arg,
                    "REVERSE() on NVARCHAR without an _SC collation reverses UTF-16 code units individually, splitting surrogate pairs.",
                    walker,
                    explicitCollation,
                    "Latin1_General_100_CI_AS_SC");
            }
            else
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.ReverseSplitsSurrogates,
                    arg,
                    "REVERSE() on NVARCHAR without an _SC collation reverses UTF-16 code units individually, splitting surrogate pairs.",
                    walker,
                    arg,
                    $"{GlobalReadAfterResetDetector.TextOf(arg, arg)} COLLATE Latin1_General_100_CI_AS_SC");
            }
        }

        private void InspectForXmlWithoutType(QuerySpecification node, ModuleWalker walker)
        {
            if (node.ForClause is not XmlForClause xmlFor
                || xmlFor.Options.Any(o => o.OptionKind == XmlForClauseOptions.Type)
                || !_querySpecifications.Any(outer => outer.ForClause is XmlForClause))
            {
                return;
            }

            EmitRewritable(
                ControlFlowRiskFindingKind.ForXmlMissingType,
                xmlFor,
                "Nested FOR XML without TYPE returns NVARCHAR(MAX) instead of XML, silently entity-encoding characters in the outer FOR XML query.",
                walker,
                xmlFor,
                GlobalReadAfterResetDetector.TextOf(xmlFor, xmlFor).TrimEnd() + ", TYPE");
        }

        [System.Text.RegularExpressions.GeneratedRegex(@"\d\s*[+-]\d{2}:\d{2}\s*$")]
        private static partial System.Text.RegularExpressions.Regex TrailingUtcOffsetRegex();

        private const int MaximumDecimalDigits = 38;

        private const int FirstCompatibilityLevelThatConvertsLongDecimals = 130;

        private static bool ExceedsParsedDigits(string text, SqlType target)
        {
            var number = text.Trim(' ');
            if (number.StartsWith('-') || number.StartsWith('+'))
            {
                number = number[1..];
            }

            var parts = number.Split('.');
            if (parts.Length > 2 || !parts.All(part => part.All(char.IsAsciiDigit)))
            {
                return false;
            }

            var integerDigits = parts[0].TrimStart('0').Length;
            var digits = integerDigits + (parts.Length == 2 ? parts[1].Length : 0);
            return digits > MaximumDecimalDigits && target.ExactNumericFacets() is var (precision, scale) && integerDigits <= precision - scale;
        }

        private void InspectParsePitfalls(TSqlFragment node, ScalarExpression stringValue, DataTypeReference dataType, bool isTryParse, ModuleWalker walker)
        {
            if (UnwrapParens(stringValue) is not StringLiteral lit
                || SqlTypeReferenceResolver.Resolve(dataType, columnCollation: null, catalog.TypeAliases) is not { } target)
            {
                return;
            }

            var valueText = GlobalReadAfterResetDetector.TextOf(stringValue, stringValue);
            var typeText = GlobalReadAfterResetDetector.TextOf(dataType, dataType);

            if (node is TryParseCall { Culture: null }
                && catalog.CompatibilityLevel is not < FirstCompatibilityLevelThatConvertsLongDecimals
                && target.Category is SqlTypeCategory.Decimal
                && ExceedsParsedDigits(lit.Value, target))
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.TryParseDecimalOverPrecision,
                    node,
                    $"TRY_PARSE returns NULL for this number because it has more than 38 digits, although TRY_CAST converts it to {typeText}.",
                    walker,
                    node,
                    $"TRY_CAST({valueText} AS {typeText})");
                return;
            }

            if (target.Category is SqlTypeCategory.DateTime or SqlTypeCategory.DateTime2 or SqlTypeCategory.Date or SqlTypeCategory.Time
                && TrailingUtcOffsetRegex().IsMatch(lit.Value))
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.ParseShiftsOffsetToHostTime,
                    node,
                    $"PARSE moves '{lit.Value}' to the server's own time zone and drops the offset, unlike CAST which keeps the written time.",
                    walker,
                    node,
                    $"CAST({valueText} AS {typeText})");
                return;
            }

            if (isTryParse
                && target.Category is SqlTypeCategory.Float or SqlTypeCategory.Real
                && ThousandsGroupedNumberRegex().IsMatch(lit.Value))
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.TryParseFloatRejectsThousands,
                    node,
                    $"TRY_PARSE('{lit.Value}' AS {target}) uses NumberStyles.Float without AllowThousands and silently returns NULL.",
                    walker,
                    node,
                    $"CAST(TRY_PARSE({valueText} AS DECIMAL(38, 10)) AS {typeText})");
                return;
            }

            if (isTryParse
                && target.Category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt
                && ZeroFractionNumberRegex().IsMatch(lit.Value.Trim()))
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.TryParseIntAcceptsZeroFraction,
                    node,
                    $"TRY_PARSE('{lit.Value}' AS {target}) uses NumberStyles.Number and accepts zero-fraction decimals unlike TRY_CAST/TRY_CONVERT.",
                    walker,
                    node,
                    $"TRY_CAST({valueText} AS {typeText})");
                return;
            }

            if (target.Category is SqlTypeCategory.Date or SqlTypeCategory.SmallDateTime
                or SqlTypeCategory.DateTime or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset
                && (TimeOnlyLiteralRegex().IsMatch(lit.Value) || MonthDayOnlyLiteralRegex().IsMatch(lit.Value)))
            {
                var fn = isTryParse ? "TRY_CAST" : "CAST";
                EmitRewritable(
                    ControlFlowRiskFindingKind.TryParseTimeOnlyDefaultsToday,
                    node,
                    $"{(isTryParse ? "TRY_PARSE" : "PARSE")}('{lit.Value}' AS {target}) omits DateTimeStyles.NoCurrentDateDefault and silently fills today's server OS date.",
                    walker,
                    node,
                    $"{fn}({valueText} AS {typeText})");
            }
        }

        [GeneratedRegex(@"^ *(?:[+-])?\d{1,3}(?:,\d{3})+(?:\.\d*)?(?:[eE][+-]?\d+)? *$", RegexOptions.None, matchTimeoutMilliseconds: 100)]
        private static partial Regex ThousandsGroupedNumberRegex();

        [GeneratedRegex(@"^[+-]?\d+\.0+$", RegexOptions.None, matchTimeoutMilliseconds: 100)]
        private static partial Regex ZeroFractionNumberRegex();

        [GeneratedRegex(@"^\s*\d{1,2}:\d{2}(:\d{2}(\.\d+)?)?\s*(AM|PM)?\s*$", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
        private static partial Regex TimeOnlyLiteralRegex();

        [GeneratedRegex(@"^\s*\d{1,2}[/-]\d{1,2}\s*$", RegexOptions.None, matchTimeoutMilliseconds: 100)]
        private static partial Regex MonthDayOnlyLiteralRegex();
    }
}

