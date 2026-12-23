using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class SelfReferencingDmlScanner
{
    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    public static IReadOnlyList<SelfReferencingDmlFinding> Scan(
        SqlParseResult parseResult, DatabaseCatalog catalog, IReadOnlyDictionary<string, ViewExpansionOrigin> viewExpansionMap)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog, viewExpansionMap);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog, IReadOnlyDictionary<string, ViewExpansionOrigin> viewExpansionMap) =>
        new(sourcePath, catalog, viewExpansionMap);

    internal static IReadOnlyList<SelfReferencingDmlFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog, IReadOnlyDictionary<string, ViewExpansionOrigin> viewExpansionMap) : IModuleRule
    {
        public List<SelfReferencingDmlFinding> Findings { get; } = [];

        public void OnEnterInsertStatementScope(InsertStatement node, ModuleWalker walker)
        {
            var spec = node.InsertSpecification;
            if (spec.Target is NamedTableReference targetRef && !TopPercentLiteralHelper.ReturnsAtMostOneRow(spec.TopRowFilter))
            {
                var targetQualifiedName = catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(targetRef.SchemaObject));
                var cteNames = CteNamesOf(node.WithCtesAndXmlNamespaces);

                var match = spec.InsertSource is SelectInsertSource select
                    && !VariableWriteSites.ProducesAtMostOneRow(select.Select)
                    && !IsTopOne(select.Select)
                    && !IsPinnedToOneRowByUniqueKeys(select.Select, cteNames)
                    ? FindMatchInFragment(select.Select, targetQualifiedName, cteNames)
                    : null;
                Report(match, "INSERT", targetQualifiedName, node, walker);
            }
        }

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            var spec = node.UpdateSpecification;
            var updateTargetAlias = (spec.Target as NamedTableReference)?.Alias?.Value ?? (spec.Target as NamedTableReference)?.SchemaObject.BaseIdentifier.Value;
            if (!TopPercentLiteralHelper.ReturnsAtMostOneRow(spec.TopRowFilter)
                && ResolveTargetQualifiedName(spec.Target, updateTargetAlias, scopeChain) is { } targetQualifiedName)
            {
                var cteNames = CteNamesOf(node.WithCtesAndXmlNamespaces);
                var match = IsTargetPinnedToOneRowByUniqueKey(spec.FromClause, spec.Target, spec.WhereClause, cteNames)
                    ? null
                    : FindMatchInFromClauseExtras(spec.FromClause, spec.Target, targetQualifiedName, cteNames)
                        ?? FindMatchInFragment(spec.WhereClause, targetQualifiedName, cteNames)
                        ?? spec.SetClauses.OfType<AssignmentSetClause>()
                            .Select(sc => FindMatchInFragment(sc.NewValue, targetQualifiedName, cteNames))
                            .FirstOrDefault(m => m is not null);
                Report(match, "UPDATE", targetQualifiedName, node, walker);
            }
        }

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            var spec = node.DeleteSpecification;
            var deleteTargetAlias = (spec.Target as NamedTableReference)?.Alias?.Value ?? (spec.Target as NamedTableReference)?.SchemaObject.BaseIdentifier.Value;
            if (!TopPercentLiteralHelper.ReturnsAtMostOneRow(spec.TopRowFilter)
                && ResolveTargetQualifiedName(spec.Target, deleteTargetAlias, scopeChain) is { } targetQualifiedName)
            {
                var cteNames = CteNamesOf(node.WithCtesAndXmlNamespaces);
                var match = IsTargetPinnedToOneRowByUniqueKey(spec.FromClause, spec.Target, spec.WhereClause, cteNames)
                    ? null
                    : FindMatchInFromClauseExtras(spec.FromClause, spec.Target, targetQualifiedName, cteNames)
                        ?? FindMatchInFragment(spec.WhereClause, targetQualifiedName, cteNames);
                Report(match, "DELETE", targetQualifiedName, node, walker);
            }
        }

        public void OnEnterMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            var spec = node.MergeSpecification;
            var cteNames = CteNamesOf(node.WithCtesAndXmlNamespaces);
            var mergeTargetAlias = spec.TableAlias?.Value ?? (spec.Target as NamedTableReference)?.SchemaObject.BaseIdentifier.Value;
            if (!TopPercentLiteralHelper.ReturnsAtMostOneRow(spec.TopRowFilter)
                && !MergeSourceAtMostOneRow(spec.TableReference, cteNames)
                && ResolveTargetQualifiedName(spec.Target, mergeTargetAlias, scopeChain) is { } targetQualifiedName)
            {
                var match = FindMatchInFragment(spec.TableReference, targetQualifiedName, cteNames)
                    ?? FindMatchInFragment(spec.SearchCondition, targetQualifiedName, cteNames)
                    ?? spec.ActionClauses
                        .Select(actionClause => FindMatchInFragment(actionClause, targetQualifiedName, cteNames))
                        .FirstOrDefault(m => m is not null);
                Report(match, "MERGE", targetQualifiedName, node, walker);
            }
        }

        private bool IsTargetPinnedToOneRowByUniqueKey(FromClause? fromClause, TableReference target, WhereClause? whereClause, HashSet<string> cteNames) =>
            target is NamedTableReference named
            && (fromClause is null
                ? SingleRowKeyPinning.PinsAtMostOneRow([named], PinningConjunct.From(whereClause?.SearchCondition), cteNames, catalog)
                : fromClause.TableReferences is [var only] && PinsEveryTable(only, SingleRowKeyPinning.AliasOf(named), whereClause, cteNames));

        private bool PinsEveryTable(TableReference reference, string? requiredAlias, WhereClause? whereClause, HashSet<string> cteNames)
        {
            var tables = new List<NamedTableReference>();
            var conjuncts = PinningConjunct.From(whereClause?.SearchCondition);
            return SingleRowKeyPinning.CollectPinnableTables(reference, tables, conjuncts, catalog.IdentifierComparer)
                && (requiredAlias is null
                    || tables.Exists(table => catalog.IdentifierComparer.Equals(SingleRowKeyPinning.AliasOf(table), requiredAlias)))
                && SingleRowKeyPinning.PinsAtMostOneRow(tables, conjuncts, cteNames, catalog);
        }

        private static QueryExpression Unparenthesized(QueryExpression query)
        {
            while (query is QueryParenthesisExpression parenthesized)
            {
                query = parenthesized.QueryExpression;
            }

            return query;
        }

        private static bool IsTopOne(QueryExpression query) =>
            Unparenthesized(query) is QuerySpecification spec && TopPercentLiteralHelper.ReturnsAtMostOneRow(spec.TopRowFilter);

        private bool IsPinnedToOneRowByUniqueKeys(QueryExpression query, HashSet<string> cteNames)
        {
            return Unparenthesized(query) is QuerySpecification { FromClause.TableReferences: [var only] } spec
                && PinsEveryTable(only, requiredAlias: null, spec.WhereClause, cteNames);
        }

        private bool MergeSourceAtMostOneRow(TableReference? source, HashSet<string> cteNames) => source switch
        {
            QueryDerivedTable derived => IsTopOne(derived.QueryExpression)
                || VariableWriteSites.ProducesAtMostOneRow(derived.QueryExpression)
                || IsPinnedToOneRowByUniqueKeys(derived.QueryExpression, cteNames),
            InlineDerivedTable inline => inline.RowValues.Count <= 1,
            _ => false,
        };

        private HashSet<string> CteNamesOf(WithCtesAndXmlNamespaces? withClause) =>
            CteNameHelper.Names(withClause, catalog.IdentifierComparer);

        private void Report(SelfReferencingDmlFinding? match, string statementKind, string targetQualifiedName, TSqlFragment locationNode, ModuleWalker walker)
        {
            if (match is { } finding && catalog.Find(targetQualifiedName)?.IsMemoryOptimized != true)
            {
                Findings.Add(finding with { StatementKind = statementKind, TargetTableQualifiedName = targetQualifiedName, Line = locationNode.StartLine, Column = locationNode.StartColumn, PlanProtection = PlanProtectionOf(locationNode, walker.CurrentProcScope) });
            }
        }

        private HalloweenOutcome? PlanProtectionOf(TSqlFragment statement, string? moduleName)
        {
            if (statement is not TSqlStatement sql || DmlTarget.From(sql, catalog) is not { UnsupportedShape: null })
            {
                return null;
            }

            var bound = SqlAlgebrizer.Bind(sql, catalog, moduleName);
            var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog, hints: bound.QueryHints);
            return CascadesEngine.OptimizeRelOp(
                normalized,
                bound.ColRefs,
                CardinalityModelOptions.From(catalog),
                CostModelContext.From(catalog),
                hints: bound.QueryHints,
                catalog: catalog,
                target: bound.Target).Halloween;
        }

        private static string? ResolveTargetQualifiedName(TableReference target, string? alias, ScopeChain scopeChain)
        {
            if (target is not NamedTableReference || alias is null || scopeChain.Count == 0)
            {
                return null;
            }

            return scopeChain[0].ByAlias.TryGetValue(alias, out var entry) ? entry.Relation.QualifiedName : null;
        }

        private SelfReferencingDmlFinding? FindMatchInFromClauseExtras(FromClause? fromClause, TableReference target, string targetQualifiedName, HashSet<string> cteNames)
        {
            if (fromClause is null)
            {
                return null;
            }

            var targetAlias = target is NamedTableReference named ? Common.SchemaObjectNameHelper.AliasOf(named) : null;

            var collector = new NamedTableReferenceCollector();
            fromClause.Accept(collector);

            var skippedTargetEntry = false;
            foreach (var reference in collector.References)
            {
                var alias = Common.SchemaObjectNameHelper.AliasOf(reference);
                if (!skippedTargetEntry && catalog.IdentifierComparer.Equals(alias, targetAlias))
                {
                    skippedTargetEntry = true;
                    continue;
                }

                if (TryClassify(reference, targetQualifiedName, cteNames) is { } finding)
                {
                    return finding;
                }
            }

            return null;
        }

        private SelfReferencingDmlFinding? FindMatchInFragment(TSqlFragment? fragment, string targetQualifiedName, HashSet<string> cteNames)
        {
            if (fragment is null)
            {
                return null;
            }

            var collector = new NamedTableReferenceCollector();
            fragment.Accept(collector);

            return collector.References
                .Select(reference => TryClassify(reference, targetQualifiedName, cteNames))
                .FirstOrDefault(finding => finding is not null);
        }

        private SelfReferencingDmlFinding? TryClassify(NamedTableReference reference, string targetQualifiedName, HashSet<string> cteNames)
        {
            if (Common.CteNameHelper.IsCteReference(reference.SchemaObject, cteNames))
            {
                return null;
            }

            var qualifiedName = catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(reference.SchemaObject));

            if (catalog.IdentifierComparer.Equals(qualifiedName, targetQualifiedName))
            {
                return new SelfReferencingDmlFinding(
                    SelfReferencingDmlFindingKind.DirectTableReference, StatementKind: "", targetQualifiedName, qualifiedName,
                    sourcePath, Line: 0, Column: 0);
            }

            if (catalog.Find(qualifiedName) is null
                && viewExpansionMap.TryGetValue(qualifiedName, out var origin)
                && origin.BaseTables.Contains(targetQualifiedName))
            {
                return new SelfReferencingDmlFinding(
                    SelfReferencingDmlFindingKind.ThroughView, StatementKind: "", targetQualifiedName, qualifiedName,
                    sourcePath, Line: 0, Column: 0);
            }

            if (catalog.Find(targetQualifiedName) is null
                && viewExpansionMap.TryGetValue(targetQualifiedName, out var targetOrigin)
                && targetOrigin.BaseTables.Count == 1
                && targetOrigin.BaseTables.Contains(qualifiedName))
            {
                return new SelfReferencingDmlFinding(
                    SelfReferencingDmlFindingKind.ThroughView, StatementKind: "", targetQualifiedName, qualifiedName,
                    sourcePath, Line: 0, Column: 0);
            }

            return null;
        }

        private sealed class NamedTableReferenceCollector : TSqlFragmentVisitor
        {
            public List<NamedTableReference> References { get; } = [];

            public override void ExplicitVisit(NamedTableReference node)
            {
                References.Add(node);
                base.ExplicitVisit(node);
            }
        }
    }
}
