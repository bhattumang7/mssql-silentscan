using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Diagnostics;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Lineage;

public static class LineageResolver
{
    public static LineageCatalog Resolve(DatabaseCatalog catalog, IEnumerable<SqlParseResult> parseResults, IScanStage? stage = null)
    {
        var ledger = new SkipLedger();
        var (views, tvfs) = ViewDefinitionExtractor.Extract(parseResults, catalog.DefaultCollation, catalog.TypeAliases, ledger, stage);
        var (order, cyclicViews) = ViewDependencyGraph.TopologicalSort(views, catalog);

        var resolved = new Dictionary<string, ResolvedRelation>(catalog.IdentifierComparer);

        foreach (var tvf in tvfs)
        {
            stage?.Advance(currentItem: tvf.QualifiedName);
            resolved[tvf.QualifiedName] = new ResolvedRelation(
                tvf.QualifiedName,
                [.. tvf.Columns.Select(c => new ResolvedColumn(
                    c.Name,
                    c.Type is { } type
                        ? new ColumnProvenance.Declared(type, tvf.QualifiedName)
                        : new ColumnProvenance.Unknown("multi-statement TVF column type could not be resolved")))]);
        }

        foreach (var view in order)
        {
            stage?.Advance(currentItem: view.QualifiedName);

            if (cyclicViews.Contains(view.QualifiedName))
            {
                ledger.Record(AnalysisPass.Lineage, view.SourcePath, view.SourceLine, 0, "view dependency", $"'{view.QualifiedName}' participates in a cyclic view dependency");
                resolved[view.QualifiedName] = CyclicRelation(view);
                continue;
            }

            resolved[view.QualifiedName] = ResolveView(view, catalog, resolved, ledger);
        }

        return new LineageCatalog(resolved, cyclicViews, ledger);
    }

    private static ResolvedRelation CyclicRelation(ViewDefinition view)
    {
        var reason = $"{view.QualifiedName} participates in a cyclic view dependency";
        var columnNames = view.ExplicitColumnNames ?? TryInferOutputNames(view.SelectStatement);
        return new ResolvedRelation(view.QualifiedName, [.. columnNames.Select(n => new ResolvedColumn(n, new ColumnProvenance.Unknown(reason)))]);
    }

    private static IReadOnlyList<string> TryInferOutputNames(SelectStatement selectStatement)
    {
        if (selectStatement.QueryExpression is not QuerySpecification { SelectElements: var elements })
        {
            return [];
        }

        return [.. elements.OfType<SelectScalarExpression>()
            .Select(e => e.ColumnName?.Value ?? InferColumnReferenceName(e.Expression))
            .Where(n => n is not null)
            .Select(n => n!)];
    }

    private static string? InferColumnReferenceName(ScalarExpression expression)
    {
        return expression is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [.., { Value: { } lastIdentifier }] }
            ? lastIdentifier
            : null;
    }

    private static bool HasOutermostStar(QueryExpression queryExpression) =>
        queryExpression switch
        {
            QueryParenthesisExpression parenthesis => HasOutermostStar(parenthesis.QueryExpression),
            QuerySpecification spec => spec.SelectElements.OfType<SelectStarExpression>().Any(),
            _ => false,
        };

    private static ResolvedRelation ResolveView(ViewDefinition view, DatabaseCatalog catalog, IReadOnlyDictionary<string, ResolvedRelation> resolvedViews, SkipLedger ledger)
    {

        var cteRelations = CteResolver.Resolve(view.SelectStatement.WithCtesAndXmlNamespaces, catalog, resolvedViews, view.SourcePath, ledger);
        var columns = QueryExpressionResolver.Resolve(view.SelectStatement.QueryExpression, catalog, resolvedViews, view.SourcePath, ledger, new QueryResolutionScope(cteRelations));

        if (view.ExplicitColumnNames is { Count: > 0 } explicitNames)
        {
            if (columns.Count == explicitNames.Count)
            {
                columns = [.. columns.Zip(explicitNames, (col, name) => col with { Name = name })];
            }
            else
            {

                ledger.Record(
                    AnalysisPass.Lineage, view.SourcePath, view.SourceLine, 0, "view column list",
                    $"'{view.QualifiedName}' declares {explicitNames.Count} column name(s) but its SELECT resolved {columns.Count} - column identity can't be trusted");
                columns = [.. explicitNames.Select(name => new ResolvedColumn(
                    name, new ColumnProvenance.Unknown("view's declared column count does not match its resolved SELECT list")))];
            }
        }
        else if (HasOutermostStar(view.SelectStatement.QueryExpression)
            && catalog.TryGetViewCompiledColumns(view.QualifiedName, out var compiledNames) && compiledNames.Count > 0
            && !compiledNames.SequenceEqual(columns.Select(c => c.Name), catalog.IdentifierComparer))
        {
            columns = compiledNames.Count <= columns.Count
                ? [.. columns.Take(compiledNames.Count).Zip(compiledNames, (col, name) => col with { Name = name })]
                : [.. compiledNames.Select(name => new ResolvedColumn(name, new ColumnProvenance.Unknown("the view's stored columns no longer exist in its base table")))];
        }

        return new ResolvedRelation(view.QualifiedName, columns);
    }
}
