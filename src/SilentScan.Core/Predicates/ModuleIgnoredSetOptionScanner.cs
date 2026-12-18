using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Predicates;

public static class ModuleIgnoredSetOptionScanner
{
    public static IReadOnlyList<ModuleIgnoredSetOptionFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<ModuleIgnoredSetOptionFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog) : IModuleRule
    {
        public List<ModuleIgnoredSetOptionFinding> Findings { get; } = [];

        private readonly Stack<string> _moduleStack = new();

        public void OnEnterProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker)
        {
            var name = node switch
            {
                ProcedureStatementBody proc => SchemaObjectNameHelper.Qualify(proc.ProcedureReference.Name),
                FunctionStatementBody fn => SchemaObjectNameHelper.Qualify(fn.Name),
                _ => null,
            };
            if (name is not null)
            {
                _moduleStack.Push(name);
            }
        }

        public void OnLeaveProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker)
        {
            if (_moduleStack.Count > 0)
            {
                _moduleStack.Pop();
            }
        }

        public void OnEnterPredicateSetStatement(PredicateSetStatement node, ModuleWalker walker)
        {
            if (_moduleStack.Count == 0)
            {
                return;
            }

            var moduleName = _moduleStack.Peek();
            if ((node.Options & SetOptions.AnsiNulls) != 0)
            {
                var effectiveAnsiNulls = !catalog.TryGetModuleUsesAnsiNulls(moduleName, out var known) || known;
                if (node.IsOn != effectiveAnsiNulls)
                {
                    Findings.Add(new ModuleIgnoredSetOptionFinding(
                        "ANSI_NULLS", node.IsOn ? "ON" : "OFF", moduleName,
                        sourcePath, node.StartLine, node.StartColumn));
                }
            }

            if ((node.Options & SetOptions.QuotedIdentifier) != 0)
            {
                var effectiveQuotedIdentifier = !catalog.TryGetModuleUsesQuotedIdentifier(moduleName, out var known) || known;
                if (node.IsOn != effectiveQuotedIdentifier)
                {
                    Findings.Add(new ModuleIgnoredSetOptionFinding(
                        "QUOTED_IDENTIFIER", node.IsOn ? "ON" : "OFF", moduleName,
                        sourcePath, node.StartLine, node.StartColumn));
                }
            }
        }
    }
}
