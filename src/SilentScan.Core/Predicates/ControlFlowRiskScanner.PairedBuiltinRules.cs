using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;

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
    }
}
