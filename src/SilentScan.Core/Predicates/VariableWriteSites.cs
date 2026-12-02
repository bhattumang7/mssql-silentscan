using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Common;

namespace SilentScan.Core.Predicates;

public static class VariableWriteSites
{
    public static IEnumerable<(string Name, TSqlFragment Site, bool IsUnconditional)> InStatement(TSqlStatement statement)
    {
        switch (statement)
        {
            case SetVariableStatement set:
                yield return (set.Variable.Name, set, true);
                break;

            case SelectStatement { QueryExpression: QuerySpecification spec }:
                foreach (var element in spec.SelectElements.OfType<SelectSetVariable>())
                {
                    yield return (element.Variable.Name, statement, IsGuaranteedRow(spec, element));
                }

                break;

            case DeclareVariableStatement declare:
                foreach (var element in declare.Declarations.Where(e => e.Value is not null))
                {
                    yield return (element.VariableName.Value, statement, true);
                }

                break;

            case FetchCursorStatement { IntoVariables: { } intoVariables }:
                foreach (var variable in intoVariables)
                {
                    yield return (variable.Name, statement, false);
                }

                break;

            case ExecuteStatement { ExecuteSpecification: { } specification }:
                foreach (var name in ExecuteWrittenVariables(specification))
                {
                    yield return (name, statement, true);
                }

                break;
        }
    }

    private static IEnumerable<string> ExecuteWrittenVariables(ExecuteSpecification specification)
    {
        if (specification.Variable is { } returnStatusVariable)
        {
            yield return returnStatusVariable.Name;
        }

        if (specification.ExecutableEntity is not ExecutableProcedureReference procRef)
        {
            yield break;
        }

        foreach (var parameter in procRef.Parameters)
        {
            if (parameter is { IsOutput: true, ParameterValue: VariableReference variable })
            {
                yield return variable.Name;
            }
        }
    }

    private static bool IsGuaranteedRow(QuerySpecification spec, SelectSetVariable element)
    {
        if (spec.HavingClause is not null || IsTopZero(spec.TopRowFilter))
        {
            return false;
        }

        if (spec.GroupByClause is null && ContainsTopLevelAggregate(element.Expression))
        {
            return true;
        }

        return spec.FromClause is null && (spec.WhereClause is null || IsConstantTrue(spec.WhereClause.SearchCondition));
    }

    private static bool IsTopZero(TopRowFilter? filter) =>
        filter is { Expression: var expression } && Unwrap(expression) is IntegerLiteral { Value: var value } && decimal.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var count) && count == 0;

    private static ScalarExpression Unwrap(ScalarExpression expression)
    {
        while (expression is ParenthesisExpression parenthesized)
        {
            expression = parenthesized.Expression;
        }

        return expression;
    }

    private static bool IsConstantTrue(BooleanExpression condition)
    {
        while (condition is BooleanParenthesisExpression parenthesized)
        {
            condition = parenthesized.Expression;
        }

        if (condition is not BooleanComparisonExpression comparison
            || Unwrap(comparison.FirstExpression) is not IntegerLiteral { Value: var left }
            || Unwrap(comparison.SecondExpression) is not IntegerLiteral { Value: var right }
            || !decimal.TryParse(left, System.Globalization.CultureInfo.InvariantCulture, out var leftValue)
            || !decimal.TryParse(right, System.Globalization.CultureInfo.InvariantCulture, out var rightValue))
        {
            return false;
        }

        return comparison.ComparisonType switch
        {
            BooleanComparisonType.Equals => leftValue == rightValue,
            BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation => leftValue != rightValue,
            BooleanComparisonType.LessThan => leftValue < rightValue,
            BooleanComparisonType.LessThanOrEqualTo => leftValue <= rightValue,
            BooleanComparisonType.GreaterThan => leftValue > rightValue,
            BooleanComparisonType.GreaterThanOrEqualTo => leftValue >= rightValue,
            _ => false,
        };
    }

    public static bool ProducesAtMostOneRow(QueryExpression query)
    {
        while (query is QueryParenthesisExpression parenthesized)
        {
            query = parenthesized.QueryExpression;
        }

        return query is QuerySpecification spec
            && (spec.FromClause is null
                || (spec.GroupByClause is null
                    && spec.SelectElements.OfType<SelectScalarExpression>().Any(e => ContainsTopLevelAggregate(e.Expression))));
    }

    public static bool ContainsTopLevelAggregate(ScalarExpression expression)
    {
        var collector = new TopLevelAggregateCollector();
        expression.Accept(collector);
        return collector.Found;
    }

    private sealed class TopLevelAggregateCollector : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void ExplicitVisit(FunctionCall node)
        {
            if (node.OverClause is null && AggregateFunctions.Names.Contains(node.FunctionName.Value))
            {
                Found = true;
                return;
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(ScalarSubquery node)
        {
            _ = node;
        }
    }

    public static ScalarExpression? DirectLiteralAssignment(TSqlStatement statement, string variableName)
    {
        switch (statement)
        {
            case DeclareVariableStatement declare:
                var element = declare.Declarations.FirstOrDefault(
                    e => string.Equals(e.VariableName.Value, variableName, StringComparison.OrdinalIgnoreCase));
                return element?.Value;

            case SetVariableStatement set when string.Equals(set.Variable.Name, variableName, StringComparison.OrdinalIgnoreCase):
                return set.AssignmentKind == AssignmentKind.Equals ? set.Expression : null;

            default:
                return null;
        }
    }
}
