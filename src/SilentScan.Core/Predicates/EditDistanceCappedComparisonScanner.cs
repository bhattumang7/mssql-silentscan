using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Predicates;

public static class EditDistanceCappedComparisonScanner
{
    public static IReadOnlyList<EditDistanceCappedComparisonFinding> Scan(SqlParseResult parseResult)
    {
        var rule = CreateRule(parseResult.SourcePath);
        var walker = new ModuleWalker(parseResult.SourcePath, new DatabaseCatalog(), EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath) => new(sourcePath);

    internal static IReadOnlyList<EditDistanceCappedComparisonFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    internal sealed class Rule(string sourcePath) : IModuleRule
    {
        public List<EditDistanceCappedComparisonFinding> Findings { get; } = [];

        public void OnBooleanComparisonExpression(BooleanComparisonExpression node, ModuleWalker walker)
        {
            if (TryReadCall(node.FirstExpression, out var cap, out var call) && TryReadLiteral(node.SecondExpression, out var comparand))
            {
                Report(node, call, cap, node.ComparisonType, comparand);
            }
            else if (TryReadCall(node.SecondExpression, out cap, out call) && TryReadLiteral(node.FirstExpression, out comparand))
            {
                Report(node, call, cap, Mirror(node.ComparisonType), comparand);
            }
        }

        private void Report(BooleanComparisonExpression node, FunctionCall call, long cap, BooleanComparisonType comparison, long comparand)
        {
            var unreachable = comparison switch
            {
                BooleanComparisonType.Equals => comparand > cap,
                BooleanComparisonType.GreaterThan => comparand >= cap,
                BooleanComparisonType.GreaterThanOrEqualTo => comparand > cap,
                _ => false,
            };

            if (unreachable)
            {
                var callText = GlobalReadAfterResetDetector.TextOf(call, call);
                var uncappedText = $"{call.FunctionName.Value}({GlobalReadAfterResetDetector.TextOf(call.Parameters[0], call.Parameters[0])}, {GlobalReadAfterResetDetector.TextOf(call.Parameters[1], call.Parameters[1])})";
                Findings.Add(new EditDistanceCappedComparisonFinding(cap, Symbol(comparison), comparand, callText, uncappedText, sourcePath, node.StartLine, node.StartColumn));
            }
        }

        private static bool TryReadCall(ScalarExpression expression, out long cap, out FunctionCall call)
        {
            cap = 0;
            call = null!;
            while (expression is ParenthesisExpression parenthesis)
            {
                expression = parenthesis.Expression;
            }

            if (expression is not FunctionCall candidate
                || candidate.CallTarget is not null
                || !string.Equals(candidate.FunctionName?.Value, "EDIT_DISTANCE", StringComparison.OrdinalIgnoreCase)
                || candidate.Parameters.Count != 3
                || !TryReadLiteral(candidate.Parameters[2], out cap)
                || cap < 1)
            {
                return false;
            }

            call = candidate;
            return true;
        }

        private static bool TryReadLiteral(ScalarExpression expression, out long value)
        {
            while (expression is ParenthesisExpression parenthesis)
            {
                expression = parenthesis.Expression;
            }

            value = 0;
            return expression is IntegerLiteral literal
                && long.TryParse(literal.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value);
        }

        private static BooleanComparisonType Mirror(BooleanComparisonType comparison) => comparison switch
        {
            BooleanComparisonType.GreaterThan => BooleanComparisonType.LessThan,
            BooleanComparisonType.LessThan => BooleanComparisonType.GreaterThan,
            BooleanComparisonType.GreaterThanOrEqualTo => BooleanComparisonType.LessThanOrEqualTo,
            BooleanComparisonType.LessThanOrEqualTo => BooleanComparisonType.GreaterThanOrEqualTo,
            _ => comparison,
        };

        private static string Symbol(BooleanComparisonType comparison) => comparison switch
        {
            BooleanComparisonType.GreaterThan => ">",
            BooleanComparisonType.GreaterThanOrEqualTo => ">=",
            _ => "=",
        };
    }
}
