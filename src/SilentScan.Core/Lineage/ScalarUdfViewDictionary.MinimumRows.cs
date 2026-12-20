using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;

namespace SilentScan.Core.Lineage;

public sealed partial class ScalarUdfViewDictionary
{
    private long MinimumRows(
        QueryExpression query, IReadOnlyDictionary<string, CommonTableExpression> ctes, HashSet<object> open)
    {
        switch (query)
        {
            case QueryParenthesisExpression parenthesis:
                return MinimumRows(parenthesis.QueryExpression, ctes, open);

            case BinaryQueryExpression binary:
                if (binary.BinaryQueryExpressionType != BinaryQueryExpressionType.Union)
                {
                    return 0;
                }

                var first = MinimumRows(binary.FirstQueryExpression, ctes, open);
                var second = MinimumRows(binary.SecondQueryExpression, ctes, open);
                return binary.All ? first + second : Math.Min(first, second);

            case QuerySpecification specification:
                return MinimumRows(specification, ctes, open);

            default:
                return 0;
        }
    }

    private long MinimumRows(
        QuerySpecification query, IReadOnlyDictionary<string, CommonTableExpression> ctes, HashSet<object> open)
    {
        var grouped = query.GroupByClause is not null;
        long rows;
        if (!grouped && HasAggregate(query))
        {
            rows = 1;
        }
        else
        {
            rows = query.FromClause is not { } from ? 1
                : from.TableReferences.Count == 1 ? MinimumRows(from.TableReferences[0], ctes, open)
                : 0;
            if (query.WhereClause is not null)
            {
                rows = 0;
            }

            if (grouped)
            {
                rows = Math.Min(rows, 1);
            }
        }

        if (query.HavingClause is not null)
        {
            return 0;
        }

        if (query.UniqueRowFilter == UniqueRowFilter.Distinct)
        {
            rows = Math.Min(rows, 1);
        }

        if (query.OffsetClause is { } offset)
        {
            return IntegerLiteral(offset.OffsetExpression) is not { } skip ? 0
                : offset.FetchExpression is null ? Math.Max(rows - skip, 0)
                : IntegerLiteral(offset.FetchExpression) is { } fetch ? Math.Min(Math.Max(rows - skip, 0), fetch)
                : 0;
        }

        if (query.TopRowFilter is { } top)
        {
            return top is { Percent: false, WithTies: false } && IntegerLiteral(top.Expression) is { } count
                ? Math.Min(rows, count)
                : 0;
        }

        return rows;
    }

    private long MinimumRows(
        TableReference reference, IReadOnlyDictionary<string, CommonTableExpression> ctes, HashSet<object> open)
    {
        switch (reference)
        {
            case JoinParenthesisTableReference parenthesis:
                return MinimumRows(parenthesis.Join, ctes, open);

            case QualifiedJoin join:
                return join.QualifiedJoinType switch
                {
                    QualifiedJoinType.LeftOuter => MinimumRows(join.FirstTableReference, ctes, open),
                    QualifiedJoinType.RightOuter => MinimumRows(join.SecondTableReference, ctes, open),
                    QualifiedJoinType.FullOuter => Math.Max(
                        MinimumRows(join.FirstTableReference, ctes, open),
                        MinimumRows(join.SecondTableReference, ctes, open)),
                    _ => 0,
                };

            case UnqualifiedJoin join:
                var left = MinimumRows(join.FirstTableReference, ctes, open);
                return join.UnqualifiedJoinType switch
                {
                    UnqualifiedJoinType.CrossApply => left * MinimumRows(join.SecondTableReference, ctes, open),
                    UnqualifiedJoinType.OuterApply => left,
                    _ => 0,
                };

            case InlineDerivedTable values:
                return values.RowValues.Count;

            case QueryDerivedTable derived:
                return MinimumRows(derived.QueryExpression, ctes, open);

            case SchemaObjectFunctionTableReference function:
                return MinimumRows(function.SchemaObject, open);

            case NamedTableReference named:
                if (named.SchemaObject.Identifiers.Count == 1
                    && ctes.TryGetValue(named.SchemaObject.BaseIdentifier.Value, out var cte))
                {
                    if (!open.Add(cte))
                    {
                        return 0;
                    }

                    var fromCte = MinimumRows(cte.QueryExpression, ctes, open);
                    open.Remove(cte);
                    return fromCte;
                }

                return MinimumRows(named.SchemaObject, open);

            default:
                return 0;
        }
    }

    private long MinimumRows(SchemaObjectName name, HashSet<object> open)
    {
        var qualifiedName = _catalog!.ResolveSynonymName(SchemaObjectNameHelper.Qualify(name));
        if (!_views.TryGetValue(qualifiedName, out var view) || !open.Add(view))
        {
            return 0;
        }

        var rows = MinimumRows(
            view.SelectStatement.QueryExpression,
            CtesOf(view.SelectStatement.WithCtesAndXmlNamespaces, parent: null),
            open);
        open.Remove(view);
        return rows;
    }

    private static long? IntegerLiteral(ScalarExpression expression) =>
        Unparenthesized(expression) is IntegerLiteral literal
        && long.TryParse(literal.Value, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
}
