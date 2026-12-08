using System.Collections.Concurrent;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class MaxTypedColumnScanner
{
    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    public static IReadOnlyList<MaxTypedColumnFinding> Scan(IReadOnlyList<SqlParseResult> parseResults, DatabaseCatalog catalog)
    {
        var searched = new ConcurrentDictionary<(string Table, string Column), bool>(TableColumnKeyComparer.For(catalog));
        foreach (var parseResult in parseResults)
        {
            var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [CreateRule(parseResult.SourcePath, catalog, searched)]);
            parseResult.Fragment.Accept(walker);
        }

        return Report(catalog, searched);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog, ConcurrentDictionary<(string Table, string Column), bool> searched) =>
        new(sourcePath, catalog, searched);

    internal static IReadOnlyList<MaxTypedColumnFinding> Report(DatabaseCatalog catalog, ConcurrentDictionary<(string Table, string Column), bool> searched)
    {
        var findings = new List<MaxTypedColumnFinding>();

        foreach (var table in catalog.Tables)
        {
            foreach (var column in table.Columns)
            {
                if (column.Type is { } type
                    && (type.IsMax || type.Category == SqlTypeCategory.Json)
                    && searched.ContainsKey((table.QualifiedName, column.Name)))
                {
                    findings.Add(new MaxTypedColumnFinding(
                        table.QualifiedName, column.Name, type.ToString(), table.SourcePath, table.SourceLine, NonIndexableColumnFindingKind.MaxLength));
                }
            }
        }

        return
        [
            .. findings
                .OrderBy(f => f.TableQualifiedName, StringComparer.Ordinal)
                .ThenBy(f => f.ColumnName, StringComparer.Ordinal),
        ];
    }

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog, ConcurrentDictionary<(string Table, string Column), bool> searched) : IModuleRule
    {
        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            ModuleWalker.InspectAllPredicateLocations(node, scopeChain, Collect);
            foreach (var ordering in node.OrderByClause?.OrderByElements ?? [])
            {
                Collect(ordering.Expression, scopeChain);
            }

            foreach (var grouping in node.GroupByClause?.GroupingSpecifications ?? [])
            {
                Collect(grouping, scopeChain);
            }
        }

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            ModuleWalker.InspectAllPredicateLocations(node, scopeChain, Collect);

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            ModuleWalker.InspectAllPredicateLocations(node, scopeChain, Collect);

        public void OnEnterMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            Collect(node.MergeSpecification.SearchCondition, scopeChain);

        private void Collect(TSqlFragment fragment, ScopeChain scopeChain)
        {
            var collector = new ColumnAliasHelpers.RawColumnReferenceCollector();
            fragment.Accept(collector);
            foreach (var reference in collector.References)
            {
                if (BaseColumnResolver.ResolveBaseColumn(reference, sourcePath, scopeChain, catalog) is { } column)
                {
                    searched.TryAdd((column.TableQualifiedName, column.ColumnName), true);
                }
            }
        }
    }
}
