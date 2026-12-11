using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal sealed class BareColumnReducer(Func<ColumnReferenceExpression, bool> isKnownNotNull, Func<ColumnReferenceExpression, SqlType?> typeOf)
{
    private enum Truth
    {
        False,
        True,
        Unknown,
    }

    private readonly record struct Arm(Truth Condition, ScalarExpression Result);

    public ColumnReferenceExpression? Reduce(ScalarExpression expression) => Unwrap(expression) switch
    {
        ColumnReferenceExpression column => column,
        IIfCall iif => ReduceSelection([new Arm(Evaluate(iif.Predicate), iif.ThenExpression)], iif.ElseExpression),
        SearchedCaseExpression searched => ReduceSelection(
            [.. searched.WhenClauses.Select(when => new Arm(Evaluate(when.WhenExpression), when.ThenExpression))], searched.ElseExpression),
        SimpleCaseExpression simple => ReduceSelection(
            [.. simple.WhenClauses.Select(when => new Arm(CompareLiterals(simple.InputExpression, when.WhenExpression), when.ThenExpression))],
            simple.ElseExpression),
        CoalesceExpression { Expressions.Count: > 1 } coalesce => ReduceToSameColumn(coalesce.Expressions),
        NullIfExpression { SecondExpression: var second } nullIf when Unwrap(second) is NullLiteral => Reduce(nullIf.FirstExpression),
        FunctionCall call => ReduceFunction(call),
        OdbcFunctionCall odbc => ReduceOdbcFunction(odbc),
        _ => null,
    };

    private ColumnReferenceExpression? ReduceOdbcFunction(OdbcFunctionCall call) =>
        string.Equals(call.Name?.Value, "IFNULL", StringComparison.OrdinalIgnoreCase)
        && call.Parameters.Count == 2
        && Reduce(call.Parameters[0]) is { } column
        && isKnownNotNull(column)
            ? column
            : null;

    private ColumnReferenceExpression? ReduceFunction(FunctionCall call)
    {
        if (string.Equals(call.FunctionName.Value, "ISNULL", StringComparison.OrdinalIgnoreCase) && call.Parameters.Count == 2)
        {
            return Reduce(call.Parameters[0]) is { } column && isKnownNotNull(column) ? column : null;
        }

        if (string.Equals(call.FunctionName.Value, "CHOOSE", StringComparison.OrdinalIgnoreCase)
            && call.Parameters.Count > 1
            && Unwrap(call.Parameters[0]) is IntegerLiteral { Value: var index }
            && int.TryParse(index, NumberStyles.None, CultureInfo.InvariantCulture, out var position)
            && position >= 1 && position < call.Parameters.Count)
        {
            var choices = call.Parameters.Skip(1).ToList();
            return ReduceChosen(choices[position - 1], choices.Where((_, i) => i != position - 1));
        }

        return null;
    }

    private ColumnReferenceExpression? ReduceSelection(IReadOnlyList<Arm> arms, ScalarExpression? otherwise)
    {
        var skipped = new List<ScalarExpression>();
        for (var i = 0; i < arms.Count; i++)
        {
            if (arms[i].Condition == Truth.Unknown)
            {
                return otherwise is null ? null : ReduceToSameColumn([.. arms.Skip(i).Select(a => a.Result), otherwise]);
            }

            if (arms[i].Condition == Truth.True)
            {
                var rest = arms.Skip(i + 1).Select(a => a.Result);
                return ReduceChosen(arms[i].Result, skipped.Concat(rest).Concat(otherwise is null ? [] : [otherwise]));
            }

            skipped.Add(arms[i].Result);
        }

        return otherwise is null ? null : ReduceChosen(otherwise, skipped);
    }

    private ColumnReferenceExpression? ReduceChosen(ScalarExpression chosen, IEnumerable<ScalarExpression> unchosen) =>
        Reduce(chosen) is { } column && unchosen.All(other => KeepsColumnType(column, other)) ? column : null;

    private ColumnReferenceExpression? ReduceToSameColumn(IEnumerable<ScalarExpression> results)
    {
        ColumnReferenceExpression? first = null;
        foreach (var result in results)
        {
            if (Reduce(result) is not { } column || first is not null && !SameColumn(first, column))
            {
                return null;
            }

            first ??= column;
        }

        return first;
    }

    private bool KeepsColumnType(ColumnReferenceExpression column, ScalarExpression other)
    {
        other = Unwrap(other);
        if (other is NullLiteral)
        {
            return true;
        }

        if (other is ColumnReferenceExpression otherColumn)
        {
            return SameColumn(column, otherColumn);
        }

        if (typeOf(column) is not { } type)
        {
            return false;
        }

        var numeric = type.Category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt
            or SqlTypeCategory.Decimal or SqlTypeCategory.Float;
        return other switch
        {
            IntegerLiteral or NumericLiteral or RealLiteral => numeric,
            StringLiteral { IsNational: false } => numeric || type.IsStringFamily,
            _ => false,
        };
    }

    private static bool SameColumn(ColumnReferenceExpression a, ColumnReferenceExpression b) =>
        string.Equals(PathOf(a), PathOf(b), StringComparison.OrdinalIgnoreCase);

    private static string PathOf(ColumnReferenceExpression column) =>
        string.Join('.', column.MultiPartIdentifier?.Identifiers.Select(identifier => identifier.Value) ?? []);

    private static Truth Evaluate(BooleanExpression expression)
    {
        switch (expression)
        {
            case BooleanParenthesisExpression parenthesized:
                return Evaluate(parenthesized.Expression);
            case BooleanNotExpression not:
                return Evaluate(not.Expression) switch
                {
                    Truth.True => Truth.False,
                    Truth.False => Truth.True,
                    _ => Truth.Unknown,
                };
            case BooleanBinaryExpression binary:
                var left = Evaluate(binary.FirstExpression);
                var right = Evaluate(binary.SecondExpression);
                return binary.BinaryExpressionType switch
                {
                    BooleanBinaryExpressionType.And when left == Truth.False || right == Truth.False => Truth.False,
                    BooleanBinaryExpressionType.And when left == Truth.True && right == Truth.True => Truth.True,
                    BooleanBinaryExpressionType.Or when left == Truth.True || right == Truth.True => Truth.True,
                    BooleanBinaryExpressionType.Or when left == Truth.False && right == Truth.False => Truth.False,
                    _ => Truth.Unknown,
                };
            case BooleanComparisonExpression comparison:
                return Compare(comparison.FirstExpression, comparison.SecondExpression, comparison.ComparisonType);
            default:
                return Truth.Unknown;
        }
    }

    private static Truth CompareLiterals(ScalarExpression input, ScalarExpression candidate) =>
        Compare(input, candidate, BooleanComparisonType.Equals);

    private static Truth Compare(ScalarExpression first, ScalarExpression second, BooleanComparisonType type)
    {
        if (NumericValue(first) is not { } a || NumericValue(second) is not { } b)
        {
            return Truth.Unknown;
        }

        var holds = type switch
        {
            BooleanComparisonType.Equals => a == b,
            BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation => a != b,
            BooleanComparisonType.GreaterThan => a > b,
            BooleanComparisonType.GreaterThanOrEqualTo => a >= b,
            BooleanComparisonType.LessThan => a < b,
            BooleanComparisonType.LessThanOrEqualTo => a <= b,
            _ => (bool?)null,
        };
        return holds switch
        {
            true => Truth.True,
            false => Truth.False,
            _ => Truth.Unknown,
        };
    }

    private static decimal? NumericValue(ScalarExpression expression) =>
        Unwrap(expression) is (IntegerLiteral or NumericLiteral) and Literal { Value: var text }
        && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private static ScalarExpression Unwrap(ScalarExpression expression) =>
        SilentScan.Core.Common.AstUnwrap.Scalar(expression);
}
