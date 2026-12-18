using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Predicates;

public static class ForXmlAutoMissingOrderScanner
{
    public static IReadOnlyList<ForXmlAutoMissingOrderFinding> Scan(SqlParseResult parseResult) =>
        Scan(parseResult, new DatabaseCatalog());

    public static IReadOnlyList<ForXmlAutoMissingOrderFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<ForXmlAutoMissingOrderFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog) : IModuleRule
    {
        public List<ForXmlAutoMissingOrderFinding> Findings { get; } = [];

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (node.ForClause is XmlForClause { Options: { } options }
                && options.Any(o => o.OptionKind == XmlForClauseOptions.Auto)
                && ForXmlPathMissingOrderScanner.HasMissingOrder(node, catalog)
                && FirstOrderedTarget(node, scopeChain, walker) is var target)
            {
                Findings.Add(new ForXmlAutoMissingOrderFinding(target.Table, target.Column, sourcePath, node.StartLine, node.StartColumn));
            }
        }

        private static (string? Table, string? Column) FirstOrderedTarget(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            foreach (var element in node.SelectElements.OfType<SelectScalarExpression>())
            {
                if (AstUnwrap.Scalar(element.Expression) is ColumnReferenceExpression colRef
                    && walker.ResolveCatalogColumn(colRef, scopeChain) is { } resolved)
                {
                    return (resolved.TableQualifiedName, resolved.Column.Name);
                }
            }

            return (null, null);
        }
    }
}
