using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;

namespace SilentScan.Core.Predicates;

internal static class CheckConstraintNullability
{
    public static bool IsEffectivelyNotNull(DatabaseCatalog catalog, string tableQualifiedName, string columnName)
    {
        foreach (var check in catalog.CheckConstraints)
        {
            if (check.IsDisabled || check.IsNotTrusted || check.IsNotForReplication
                || string.IsNullOrWhiteSpace(check.DefinitionText)
                || !catalog.IdentifierComparer.Equals(check.TableQualifiedName, tableQualifiedName)
                || CheckConstraintScanner.TryParse(check.DefinitionText, catalog.CompatibilityLevel) is not { } condition)
            {
                continue;
            }

            var referenced = new HashSet<string>(catalog.IdentifierComparer);
            condition.Accept(new ColumnNameCollector(referenced));
            if (referenced.Count == 1
                && referenced.Contains(columnName)
                && Conjuncts(condition).Any(conjunct => AssertsNotNull(conjunct, columnName, catalog.IdentifierComparer)))
            {
                return true;
            }
        }

        return false;
    }

    private static BooleanExpression WithoutFalseDisjuncts(BooleanExpression expression)
    {
        while (expression is BooleanParenthesisExpression parenthesized)
        {
            expression = parenthesized.Expression;
        }

        if (expression is BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or })
        {
            var live = DisjunctsOf(expression).Where(member => !IsConstantFalse(member)).ToList();
            return live.Count == 1 ? WithoutFalseDisjuncts(live[0]) : expression;
        }

        return expression is BooleanNotExpression { Expression: var inner }
            ? new BooleanNotExpression { Expression = WithoutFalseDisjuncts(inner) }
            : expression;
    }

    private static IEnumerable<BooleanExpression> DisjunctsOf(BooleanExpression expression)
    {
        while (expression is BooleanParenthesisExpression parenthesized)
        {
            expression = parenthesized.Expression;
        }

        if (expression is BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or } or)
        {
            foreach (var member in DisjunctsOf(or.FirstExpression).Concat(DisjunctsOf(or.SecondExpression)))
            {
                yield return member;
            }

            yield break;
        }

        yield return expression;
    }

    private static bool IsConstantFalse(BooleanExpression expression)
    {
        while (expression is BooleanParenthesisExpression parenthesized)
        {
            expression = parenthesized.Expression;
        }

        if (expression is not BooleanComparisonExpression comparison
            || Literal(comparison.FirstExpression) is not { } left
            || Literal(comparison.SecondExpression) is not { } right)
        {
            return false;
        }

        if (left is decimal leftNumber && right is decimal rightNumber)
        {
            return comparison.ComparisonType switch
            {
                BooleanComparisonType.Equals => leftNumber != rightNumber,
                BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation => leftNumber == rightNumber,
                BooleanComparisonType.LessThan => leftNumber >= rightNumber,
                BooleanComparisonType.LessThanOrEqualTo => leftNumber > rightNumber,
                BooleanComparisonType.GreaterThan => leftNumber <= rightNumber,
                BooleanComparisonType.GreaterThanOrEqualTo => leftNumber < rightNumber,
                _ => false,
            };
        }

        return left is string leftText && right is string rightText && comparison.ComparisonType == BooleanComparisonType.Equals
            && !string.Equals(leftText.TrimEnd(' '), rightText.TrimEnd(' '), StringComparison.OrdinalIgnoreCase);
    }

    private static object? Literal(ScalarExpression expression)
    {
        while (expression is ParenthesisExpression parenthesized)
        {
            expression = parenthesized.Expression;
        }

        return expression switch
        {
            IntegerLiteral { Value: var value } when decimal.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var number) => number,
            StringLiteral { IsNational: false, Value: var text } when text.All(char.IsAsciiLetterOrDigit) => text,
            _ => null,
        };
    }

    private static IEnumerable<BooleanExpression> Conjuncts(BooleanExpression expression)
    {
        expression = WithoutFalseDisjuncts(expression);

        if (expression is BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } and)
        {
            foreach (var conjunct in Conjuncts(and.FirstExpression).Concat(Conjuncts(and.SecondExpression)))
            {
                yield return conjunct;
            }

            yield break;
        }

        yield return expression;
    }

    private static bool AssertsNotNull(BooleanExpression conjunct, string columnName, StringComparer comparer) => conjunct switch
    {
        BooleanIsNullExpression { IsNot: true, Expression: var operand } => IsColumn(operand, columnName, comparer),
        BooleanNotExpression { Expression: var inner } => Unwrap(inner) is BooleanIsNullExpression { IsNot: false, Expression: var operand }
            && IsColumn(operand, columnName, comparer),
        _ => false,
    };

    private static BooleanExpression Unwrap(BooleanExpression expression)
    {
        while (expression is BooleanParenthesisExpression parenthesized)
        {
            expression = parenthesized.Expression;
        }

        return expression;
    }

    private static bool IsColumn(ScalarExpression operand, string columnName, StringComparer comparer)
    {
        while (operand is ParenthesisExpression parenthesized)
        {
            operand = parenthesized.Expression;
        }

        return operand is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: { Count: > 0 } identifiers }
            && comparer.Equals(identifiers[^1].Value, columnName);
    }

    private sealed class ColumnNameCollector(HashSet<string> names) : TSqlFragmentVisitor
    {
        public override void ExplicitVisit(ColumnReferenceExpression node)
        {
            if (node.MultiPartIdentifier?.Identifiers is { Count: > 0 } identifiers)
            {
                names.Add(identifiers[^1].Value);
            }

            base.ExplicitVisit(node);
        }
    }
}
