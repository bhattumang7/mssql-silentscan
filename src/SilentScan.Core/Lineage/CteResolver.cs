using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Diagnostics;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Lineage;

internal readonly record struct CteResolutionContext(
    DatabaseCatalog Catalog, IReadOnlyDictionary<string, ResolvedRelation> ResolvedViews, string SourcePath, string? ProcScope);

public static class CteResolver
{
    public static IReadOnlyDictionary<string, ResolvedRelation> Resolve(
        WithCtesAndXmlNamespaces? withClause, DatabaseCatalog catalog, IReadOnlyDictionary<string, ResolvedRelation> resolvedViews, string sourcePath, SkipLedger? ledger,
        string? procScope = null)
    {
        var ctes = new Dictionary<string, ResolvedRelation>(catalog.IdentifierComparer);
        if (withClause is null)
        {
            return ctes;
        }

        var context = new CteResolutionContext(catalog, resolvedViews, sourcePath, procScope);

        foreach (var cte in withClause.CommonTableExpressions)
        {
            var name = cte.ExpressionName.Value;
            var columns = ReferencesSelf(cte.QueryExpression, name, catalog.IdentifierComparer)
                ? ResolveRecursiveAnchor(cte, context, ctes, ledger)
                : QueryExpressionResolver.Resolve(cte.QueryExpression, catalog, resolvedViews, sourcePath, ledger, new QueryResolutionScope(ctes, procScope));

            if (cte.Columns.Count > 0)
            {
                if (columns.Count == cte.Columns.Count)
                {
                    columns = [.. columns.Zip(cte.Columns, (c, id) => c with { Name = id.Value })];
                }
                else
                {

                    ledger?.Record(
                        AnalysisPass.Lineage, sourcePath, cte.StartLine, cte.StartColumn, "CTE column list",
                        $"'{name}' declares {cte.Columns.Count} column name(s) but its query resolved {columns.Count} - column identity can't be trusted");
                    columns = [.. cte.Columns.Select(id => new ResolvedColumn(
                        id.Value, new ColumnProvenance.Unknown("CTE's declared column count does not match its resolved query")))];
                }
            }

            ctes[name] = new ResolvedRelation(QualifiedName: null, columns);
        }

        return ctes;
    }

    private static List<ResolvedColumn> ResolveRecursiveAnchor(
        CommonTableExpression cte, CteResolutionContext context, IReadOnlyDictionary<string, ResolvedRelation> priorCtes,
        SkipLedger? ledger)
    {
        var name = cte.ExpressionName.Value;
        var comparer = context.Catalog.IdentifierComparer;

        var anchorExpression = FindAnchorExpression(cte.QueryExpression, name, comparer);
        if (anchorExpression is null)
        {
            ledger?.Record(
                AnalysisPass.Lineage, context.SourcePath, cte.StartLine, cte.StartColumn, "recursive CTE",
                $"'{name}' is a recursive CTE whose members are not the anchor members followed by self-referencing members - its columns are left unresolved");
            return [];
        }

        var anchorColumns = QueryExpressionResolver.Resolve(
            anchorExpression, context.Catalog, context.ResolvedViews, context.SourcePath, ledger, new QueryResolutionScope(priorCtes, context.ProcScope));
        var finalColumns = anchorColumns.Select(c => c with
        {
            Provenance = c.Provenance switch
            {
                ColumnProvenance.BaseColumn { Type: { } type } => new ColumnProvenance.Declared(type, TableQualifiedName: name),
                ColumnProvenance.Union union => MergeAnchorBranches(name, union),

                ColumnProvenance.BaseColumn => new ColumnProvenance.Unknown($"recursive CTE '{name}' anchor column has an unresolved declared type"),
                _ => c.Provenance,
            },
        }).ToList();

        return finalColumns;
    }

    private static ColumnProvenance MergeAnchorBranches(string cteName, ColumnProvenance.Union union)
    {
        var merged = ExpressionTypeInferencer.MergeBranchTypes(LeafTypes(union));
        return merged is null
            ? new ColumnProvenance.Unknown($"recursive CTE '{cteName}' anchor members' column types could not be merged")
            : new ColumnProvenance.Declared(merged, TableQualifiedName: cteName);
    }

    private static IEnumerable<SqlType?> LeafTypes(ColumnProvenance provenance) => provenance is ColumnProvenance.Union union
        ? union.Branches.SelectMany(LeafTypes)
        : [ColumnProvenanceAnalysis.TryGetScalarType(provenance)];

    private static QueryExpression? FindAnchorExpression(QueryExpression queryExpression, string cteName, StringComparer comparer)
    {
        if (UnwrapParentheses(queryExpression) is not BinaryQueryExpression binary || !ReferencesSelf(binary.SecondQueryExpression, cteName, comparer))
        {
            return null;
        }

        return ReferencesSelf(binary.FirstQueryExpression, cteName, comparer)
            ? FindAnchorExpression(binary.FirstQueryExpression, cteName, comparer)
            : binary.FirstQueryExpression;
    }

    private static QueryExpression UnwrapParentheses(QueryExpression queryExpression) =>
        queryExpression is QueryParenthesisExpression parenthesis ? UnwrapParentheses(parenthesis.QueryExpression) : queryExpression;

    internal static bool ReferencesSelf(QueryExpression queryExpression, string cteName, StringComparer? identifierComparer = null)
    {
        var collector = new SelfReferenceDetector(cteName, identifierComparer ?? StringComparer.OrdinalIgnoreCase);
        queryExpression.Accept(collector);
        return collector.Found;
    }

    private sealed class SelfReferenceDetector(string cteName, StringComparer identifierComparer) : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void Visit(NamedTableReference node)
        {
            if (node.SchemaObject.SchemaIdentifier is null && identifierComparer.Equals(node.SchemaObject.BaseIdentifier.Value, cteName))
            {
                Found = true;
            }
        }
    }
}
