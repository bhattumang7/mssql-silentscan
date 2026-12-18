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
        private void InspectPairedBuiltinCall(FunctionCall node, ModuleWalker walker)
        {
            if (node.CallTarget is not null)
            {
                return;
            }

            var name = node.FunctionName.Value;
            if (name.Equals("EOMONTH", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count == 2
                && UnwrapParens(node.Parameters[1]) is NullLiteral)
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
            else if (name.Equals("STUFF", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count == 4
                && UnwrapParens(node.Parameters[3]) is NullLiteral)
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
            else if (name.Equals("ROUND", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count == 3
                && UnwrapParens(node.Parameters[2]) is NullLiteral)
            {
                EmitRewritable(
                    ControlFlowRiskFindingKind.RoundNullFunctionIgnored,
                    node,
                    "ROUND(expression, length, NULL) treats the NULL third argument as 0 and rounds instead of returning NULL.",
                    walker,
                    node,
                    "CAST(NULL AS FLOAT)");
            }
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

        private void InspectParsePitfalls(TSqlFragment node, ScalarExpression stringValue, DataTypeReference dataType, bool isTryParse, ModuleWalker walker)
        {
            if (UnwrapParens(stringValue) is not StringLiteral lit
                || SqlTypeReferenceResolver.Resolve(dataType, columnCollation: null, catalog.TypeAliases) is not { } target)
            {
                return;
            }

            var valueText = GlobalReadAfterResetDetector.TextOf(stringValue, stringValue);
            var typeText = GlobalReadAfterResetDetector.TextOf(dataType, dataType);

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

