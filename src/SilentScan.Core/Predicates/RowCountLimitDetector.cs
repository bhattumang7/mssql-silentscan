using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;

namespace SilentScan.Core.Predicates;

internal static class RowCountLimitDetector
{
    internal readonly record struct Hit(SetRowCountStatement Limit, SelectStatement Select);

    public static IEnumerable<Hit> Detect(IList<TSqlStatement> statements, DatabaseCatalog catalog)
    {
        SetRowCountStatement? limit = null;
        foreach (var statement in statements)
        {
            if (statement is SetRowCountStatement set)
            {
                limit = set.NumberRows is IntegerLiteral literal && literal.Value.Any(digit => digit != '0') ? set : null;
            }
            else if (ChangesTheLimit(statement))
            {
                limit = null;
            }
            else if (limit is not null && statement is SelectStatement select && ReturnsUndeterminedRows(select, catalog))
            {
                yield return new Hit(limit, select);
            }
        }
    }

    private static bool ReturnsUndeterminedRows(SelectStatement select, DatabaseCatalog catalog) =>
        select.WithCtesAndXmlNamespaces is null
        && select.QueryExpression is QuerySpecification { OrderByClause: null, TopRowFilter: null } specification
        && !BareTopNoOrderByScanner.RowChoiceCannotVary(specification, catalog);

    private static bool ChangesTheLimit(TSqlStatement statement)
    {
        var collector = new LimitCollector();
        statement.Accept(collector);
        return collector.Found;
    }

    private sealed class LimitCollector : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void Visit(SetRowCountStatement node) => Found = true;
    }
}
