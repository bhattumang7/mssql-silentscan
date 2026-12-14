using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal static class OrderByAliasDetector
{
    internal readonly record struct Hit(ScalarExpression OrderByExpression, string ColumnName, string SourceQualifier, SqlType SourceType, AliasOrder Order);

    private static readonly HashSet<int> UnsortableDateStyles =
        [0, 1, 3, 4, 5, 6, 7, 9, 10, 13, 22, 100, 101, 103, 104, 105, 106, 107, 109, 110, 113, 130, 131];

    private static readonly HashSet<int> UnsortableTimeStyles = [0, 9, 22, 100, 109, 130, 131];

    public static IEnumerable<Hit> Detect(
        QuerySpecification spec, ScopeChain scopeChain, Func<ColumnReferenceExpression, SqlType?> typeOf, StringComparer comparer)
    {
        if (spec.OrderByClause is not { } orderBy
            || spec.UniqueRowFilter == UniqueRowFilter.Distinct
            || spec.GroupByClause is not null
            || spec.HavingClause is not null
            || spec.SelectElements.Any(element => element is not SelectScalarExpression))
        {
            yield break;
        }

        foreach (var element in orderBy.OrderByElements)
        {
            if (HitFor(spec, element.Expression, scopeChain, typeOf, comparer) is { } hit)
            {
                yield return hit;
            }
        }
    }

    private static Hit? HitFor(
        QuerySpecification spec, ScalarExpression orderExpression, ScopeChain scopeChain, Func<ColumnReferenceExpression, SqlType?> typeOf, StringComparer comparer)
    {
        var inner = orderExpression;
        while (inner is ParenthesisExpression parenthesis)
        {
            inner = parenthesis.Expression;
        }

        if (inner is not ColumnReferenceExpression { ColumnType: ColumnType.Regular, MultiPartIdentifier.Identifiers: [var identifier] })
        {
            return null;
        }

        var name = identifier.Value;
        var outputs = spec.SelectElements.Cast<SelectScalarExpression>().Where(item => comparer.Equals(OutputName(item), name)).ToList();
        if (outputs is not [{ Expression: var converted }]
            || SourceColumn(converted, typeOf) is not { } source
            || !comparer.Equals(source.Column.MultiPartIdentifier.Identifiers[^1].Value, name)
            || QualifierOf(source.Column, scopeChain, name, comparer) is not { } qualifier)
        {
            return null;
        }

        return new Hit(orderExpression, source.Column.MultiPartIdentifier.Identifiers[^1].Value, qualifier, source.Type, source.Order);
    }

    private static string? OutputName(SelectScalarExpression item) =>
        item.ColumnName?.Value ?? (item.Expression as ColumnReferenceExpression)?.MultiPartIdentifier.Identifiers[^1].Value;

    private static string? QualifierOf(ColumnReferenceExpression column, ScopeChain scopeChain, string name, StringComparer comparer)
    {
        var identifiers = column.MultiPartIdentifier.Identifiers;
        if (identifiers.Count == 2)
        {
            return identifiers[0].Value;
        }

        if (identifiers.Count != 1 || scopeChain.Count == 0)
        {
            return null;
        }

        var owners = scopeChain[0].ByAlias.Where(pair => pair.Value.Relation.FindColumn(name, comparer) is not null).Select(pair => pair.Key).ToList();
        return owners is [var only] ? only : null;
    }

    private static (ColumnReferenceExpression Column, SqlType Type, AliasOrder Order)? SourceColumn(ScalarExpression expression, Func<ColumnReferenceExpression, SqlType?> typeOf)
    {
        var (column, style, format) = expression switch
        {
            CastCall { DataType: var target, Parameter: ColumnReferenceExpression cast } when IsText(target) => (cast, (ScalarExpression?)null, (string?)null),
            ConvertCall { DataType: var target, Parameter: ColumnReferenceExpression convert, Style: var convertStyle } when IsText(target) => (convert, convertStyle, null),
            FunctionCall { FunctionName.Value: var function, Parameters: [ColumnReferenceExpression formatted, StringLiteral { Value: var pattern }, ..] }
                when function.Equals("FORMAT", StringComparison.OrdinalIgnoreCase) => (formatted, null, pattern),
            _ => (null, null, null),
        };

        if (column is null || typeOf(column) is not { } type || !IsTemporal(type))
        {
            return AliasOrderClassifier.Classify(expression, typeOf) is { } numeric ? (numeric.Column, numeric.Type, numeric.Order) : null;
        }

        var unsortable = format is not null ? FormatIsUnsortable(type, format) : StyleIsUnsortable(type, style);
        return unsortable ? (column, type, AliasOrder.TextOfTemporal) : null;
    }

    private static bool IsTemporal(SqlType type) =>
        type.Category is SqlTypeCategory.Date or SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime or SqlTypeCategory.DateTime2
            or SqlTypeCategory.DateTimeOffset or SqlTypeCategory.Time;

    private static bool IsText(DataTypeReference target) =>
        target is SqlDataTypeReference { SqlDataTypeOption: SqlDataTypeOption.Char or SqlDataTypeOption.VarChar or SqlDataTypeOption.NChar or SqlDataTypeOption.NVarChar };

    private static bool StyleIsUnsortable(SqlType type, ScalarExpression? style)
    {
        if (style is null)
        {
            return type.Category is SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime;
        }

        return style is IntegerLiteral literal
            && int.TryParse(literal.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number)
            && (type.Category == SqlTypeCategory.Time ? UnsortableTimeStyles : UnsortableDateStyles).Contains(number);
    }

    private static bool FormatIsUnsortable(SqlType type, string pattern)
    {
        if (type.Category == SqlTypeCategory.Time || pattern.Length < 2 || pattern[0] is not ('d' or 'M'))
        {
            return false;
        }

        var year = pattern.IndexOf("yyyy", StringComparison.Ordinal);
        return year > 0 && pattern.IndexOfAny(['\'', '"', '\\', '%']) < 0;
    }
}
