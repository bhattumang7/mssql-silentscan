using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Common;

namespace SilentScan.Core.Predicates;

internal static class TrailingSpaceSeparatorDetector
{
    public static (VariableReference Variable, FunctionCall Length)? Detect(ScalarExpression call, TSqlFragment module)
    {
        if (Shortened(call) is not (VariableReference variable, BinaryExpression { BinaryExpressionType: BinaryExpressionType.Subtract } count)
            || count.FirstExpression is not FunctionCall { Parameters: [VariableReference measured] } length
            || !length.FunctionName.Value.Equals("LEN", StringComparison.OrdinalIgnoreCase)
            || !SameName(measured.Name, variable.Name)
            || IntegerLiterals.ValueOf(count.SecondExpression) is not { } removed)
        {
            return null;
        }

        var appends = new AppendCollector(variable.Name);
        module.Accept(appends);
        return appends.Separators is [var separator, ..]
            && !appends.HasOtherAssignment
            && appends.Separators.All(other => other == separator)
            && separator.EndsWith(' ')
            && removed == separator.Length
                ? (variable, length)
                : null;
    }

    private static (ScalarExpression Text, ScalarExpression Count)? Shortened(ScalarExpression call) => call switch
    {
        LeftFunctionCall { Parameters: [var text, var count] } => (text, count),
        FunctionCall { Parameters: [var text, IntegerLiteral { Value: "1" }, var count] } function
            when function.FunctionName.Value.Equals("SUBSTRING", StringComparison.OrdinalIgnoreCase) => (text, count),
        _ => null,
    };

    private static bool SameName(string first, string second) => first.Equals(second, StringComparison.OrdinalIgnoreCase);

    private sealed class AppendCollector(string variable) : TSqlFragmentVisitor
    {
        public List<string> Separators { get; } = [];

        public bool HasOtherAssignment { get; private set; }

        public override void Visit(SetVariableStatement node) => Record(node.Variable.Name, node.AssignmentKind, node.Expression);

        public override void Visit(SelectSetVariable node) => Record(node.Variable.Name, node.AssignmentKind, node.Expression);

        private void Record(string name, AssignmentKind kind, ScalarExpression? value)
        {
            if (!SameName(name, variable) || value is StringLiteral { Value.Length: 0 })
            {
                return;
            }

            var terms = Terms(value).ToList();
            var appending = kind is AssignmentKind.AddEquals or AssignmentKind.ConcatEquals
                || kind == AssignmentKind.Equals && terms.Count > 1 && terms.Exists(term => term is VariableReference reference && SameName(reference.Name, variable));
            if (appending && terms[^1] is StringLiteral separator)
            {
                Separators.Add(separator.Value);
            }
            else
            {
                HasOtherAssignment = true;
            }
        }

        private static IEnumerable<ScalarExpression> Terms(ScalarExpression? expression) => expression switch
        {
            null => [],
            BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add or BinaryExpressionType.Concat } addition => Terms(addition.FirstExpression).Concat(Terms(addition.SecondExpression)),
            ParenthesisExpression parenthesis => Terms(parenthesis.Expression),
            _ => [expression],
        };
    }
}
