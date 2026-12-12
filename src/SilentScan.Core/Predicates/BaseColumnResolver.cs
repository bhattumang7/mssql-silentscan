using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;

namespace SilentScan.Core.Predicates;

public sealed class TableColumnKeyComparer(StringComparer identifierComparer) :
    IEqualityComparer<(string Table, string Column)>,
    IEqualityComparer<ColumnProvenance.BaseColumn>
{
    public static readonly TableColumnKeyComparer Instance = new(StringComparer.OrdinalIgnoreCase);

    public static TableColumnKeyComparer For(Catalog.DatabaseCatalog catalog) => new(catalog.IdentifierComparer);

    public bool Equals((string Table, string Column) x, (string Table, string Column) y) =>
        identifierComparer.Equals(x.Table, y.Table)
        && identifierComparer.Equals(x.Column, y.Column);

    public int GetHashCode((string Table, string Column) obj) =>
        HashCode.Combine(identifierComparer.GetHashCode(obj.Table), identifierComparer.GetHashCode(obj.Column));

    public bool Equals(ColumnProvenance.BaseColumn? x, ColumnProvenance.BaseColumn? y) =>
        x is null || y is null
            ? ReferenceEquals(x, y)
            : identifierComparer.Equals(x.TableQualifiedName, y.TableQualifiedName)
                && identifierComparer.Equals(x.ColumnName, y.ColumnName);

    public int GetHashCode(ColumnProvenance.BaseColumn obj) =>
        HashCode.Combine(identifierComparer.GetHashCode(obj.TableQualifiedName), identifierComparer.GetHashCode(obj.ColumnName));
}

internal static class BaseColumnResolver
{
    public static ColumnProvenance.BaseColumn? ResolveBaseColumn(
        ScalarExpression expression, string sourcePath,
        IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain,
        DatabaseCatalog? catalog = null)
    {
        if (expression is not ColumnReferenceExpression columnRef)
        {
            return null;
        }

        var provenance = ScalarExpressionResolver.ResolveColumnReference(columnRef, scopeChain, sourcePath, ledger: null, catalog);
        return provenance is ColumnProvenance.BaseColumn { Depth: 0 } baseColumn
            ? baseColumn
            : null;
    }

    public static IEnumerable<ColumnProvenance.BaseColumn> ResolveBothSides(
        BooleanComparisonExpression predicate, string sourcePath,
        IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain,
        DatabaseCatalog? catalog = null)
    {
        foreach (var side in new[] { predicate.FirstExpression, predicate.SecondExpression })
        {
            if (ResolveBaseColumn(side, sourcePath, scopeChain, catalog) is { } resolved)
            {
                yield return resolved;
            }
        }
    }

    public static IEnumerable<ColumnProvenance.BaseColumn> ResolveAgainstColumnFreeSide(
        BooleanComparisonExpression predicate, string sourcePath,
        IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain,
        DatabaseCatalog? catalog = null) =>
        ResolveAgainstColumnFreeSide(predicate.FirstExpression, predicate.SecondExpression, sourcePath, scopeChain, catalog);

    public static IEnumerable<ColumnProvenance.BaseColumn> ResolveAgainstColumnFreeSide(
        ScalarExpression first, ScalarExpression second, string sourcePath,
        IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain,
        DatabaseCatalog? catalog = null)
    {
        var sides = new[]
        {
            (Column: first, Other: second),
            (Column: second, Other: first),
        };

        foreach (var (column, other) in sides)
        {
            if (ContainsColumnReference(other))
            {
                continue;
            }

            if (ResolveBaseColumn(column, sourcePath, scopeChain, catalog) is { } resolved)
            {
                yield return resolved;
            }
        }
    }

    internal static bool ContainsColumnReference(ScalarExpression expression)
    {
        var collector = new ColumnAliasHelpers.RawColumnReferenceCollector();
        expression.Accept(collector);
        return collector.References.Count > 0;
    }

    internal static bool ContainsColumnReferenceOutsideSubqueries(ScalarExpression expression)
    {
        var collector = new OutsideSubqueryColumnCollector();
        expression.Accept(collector);
        return collector.Found;
    }

    private sealed class OutsideSubqueryColumnCollector : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void ExplicitVisit(ColumnReferenceExpression node) => Found = true;

        public override void ExplicitVisit(ScalarSubquery node)
        {
            _ = node;
        }
    }

    public sealed class ColumnReferenceCollector(
        string sourcePath,
        IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain,
        HashSet<(string Table, string Column)> sink,
        DatabaseCatalog? catalog = null,
        bool valuePositionsOnly = false,
        bool skipOverwrittenColumns = false,
        ISet<ColumnReferenceExpression>? ignoredReferences = null) : TSqlFragmentVisitor
    {
        public override void ExplicitVisit(AssignmentSetClause node)
        {
            if (!skipOverwrittenColumns || node.AssignmentKind != AssignmentKind.Equals)
            {
                base.ExplicitVisit(node);
                return;
            }

            node.Variable?.Accept(this);
            node.NewValue?.Accept(this);
        }

        public override void ExplicitVisit(SearchedCaseExpression node)
        {
            if (!valuePositionsOnly)
            {
                base.ExplicitVisit(node);
                return;
            }

            foreach (var whenClause in node.WhenClauses)
            {
                whenClause.ThenExpression?.Accept(this);
            }

            node.ElseExpression?.Accept(this);
        }

        public override void ExplicitVisit(SimpleCaseExpression node)
        {
            if (!valuePositionsOnly)
            {
                base.ExplicitVisit(node);
                return;
            }

            foreach (var whenClause in node.WhenClauses)
            {
                whenClause.ThenExpression?.Accept(this);
            }

            node.ElseExpression?.Accept(this);
        }

        public override void ExplicitVisit(IIfCall node)
        {
            if (!valuePositionsOnly)
            {
                base.ExplicitVisit(node);
                return;
            }

            node.ThenExpression?.Accept(this);
            node.ElseExpression?.Accept(this);
        }

        public override void ExplicitVisit(OverClause node)
        {
            if (!valuePositionsOnly)
            {
                base.ExplicitVisit(node);
            }
        }

        public override void ExplicitVisit(ColumnReferenceExpression node)
        {
            if (ignoredReferences?.Contains(node) == true)
            {
                return;
            }

            if (node.ColumnType != ColumnType.Wildcard)
            {
                var provenance = ScalarExpressionResolver.ResolveColumnReference(node, scopeChain, sourcePath, ledger: null, catalog);
                if (provenance is ColumnProvenance.BaseColumn baseColumn && (baseColumn.Depth == 0 || valuePositionsOnly))
                {
                    sink.Add((baseColumn.TableQualifiedName, baseColumn.ColumnName));
                }
            }

            base.ExplicitVisit(node);
        }
    }
}
