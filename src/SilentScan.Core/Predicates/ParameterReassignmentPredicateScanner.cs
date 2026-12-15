using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Common;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates.Normalization;

namespace SilentScan.Core.Predicates;

public static class ParameterReassignmentPredicateScanner
{
    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    public static IReadOnlyList<ParameterReassignmentPredicateFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
    return Harvest(rule);
    }
    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<ParameterReassignmentPredicateFinding> Harvest(Rule rule) =>
            [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];


    internal readonly record struct FlowState(HashSet<string>? Reassigned, Dictionary<string, TSqlFragment>? ReassignmentSites, bool Declined)
    {
        public static FlowState Declined_() => new(null, null, true);
    }

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog) : IModuleRule, IStatementFlowPolicy<FlowState>
    {
        public List<ParameterReassignmentPredicateFinding> Findings { get; } = [];

        private HashSet<string> _formalParameterNames = new(StringComparer.OrdinalIgnoreCase);

        private ModuleWalker? _walker;

        public void OnEnterProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker)
        {
            _walker = walker;
            AnalyzeProcedure(node.Parameters, node.StatementList);
            _walker = null;
        }

        private void AnalyzeProcedure(IList<ProcedureParameter> parameters, StatementList? statementList)
        {
            _formalParameterNames = new HashSet<string>(parameters.Select(p => p.VariableName.Value), StringComparer.OrdinalIgnoreCase);
            if (_formalParameterNames.Count == 0 || statementList is null)
            {
                return;
            }

            var statements = statementList.Statements is [BeginEndBlockStatement singleBlock]
                ? singleBlock.StatementList.Statements
                : statementList.Statements;

            var entryState = new FlowState([], new Dictionary<string, TSqlFragment>(StringComparer.OrdinalIgnoreCase), false);
            ProcedureBodyFlowWalker.Walk(statements, entryState, this);
        }

        public bool IsDeclined(FlowState state) => state.Declined;

        public bool IsDone(FlowState state) => false;

        public FlowState PerStatement(TSqlStatement statement, FlowState state)
        {
            InspectStatementForFindings(statement, state);

            foreach (var (name, site, isUnconditional) in VariableWriteSites.InStatement(statement))
            {
                if (isUnconditional)
                {
                    Reassign(state, name, site);
                }
            }

            return state;
        }

        public FlowState OnReturn(FlowState state, TSqlStatement statement) => state with { Reassigned = [] };

        public FlowState OnThrow(FlowState state) => state with { Reassigned = [] };

        public FlowState OnGoTo(FlowState state) => FlowState.Declined_();

        public FlowState CloneForBranch(FlowState state) => CloneState(state);

        public FlowState Merge(FlowState a, FlowState b) => IntersectBranches(a, b);

        private void Reassign(FlowState state, string variableName, TSqlFragment site)
        {
            if (!_formalParameterNames.Contains(variableName))
            {

                return;
            }

            state.Reassigned!.Add(variableName);
            state.ReassignmentSites![variableName] = site;
        }

        private void InspectStatementForFindings(TSqlStatement statement, FlowState state)
        {
            if (state.Reassigned!.Count == 0)
            {
                return;
            }

            switch (statement)
            {
                case SelectStatement { QueryExpression: QuerySpecification spec } select when !DefeatsStaleSniffing(select.OptimizerHints, select):
                    InspectQuerySpecificationTree(spec, BuildScopeChain(spec.FromClause, select.WithCtesAndXmlNamespaces), state);
                    break;

                case UpdateStatement { UpdateSpecification: { } upd } update when !DefeatsStaleSniffing(update.OptimizerHints, update):
                    ModuleWalker.InspectAllPredicateLocations(
                        update, BuildDataModificationScopeChain(upd.Target, upd.FromClause, update.WithCtesAndXmlNamespaces), (condition, chain) => InspectSearchConditionCore(condition, chain, state));
                    InspectDerivedTablesInFromClause(upd.FromClause, state);
                    break;

                case DeleteStatement { DeleteSpecification: { } del } delete when !DefeatsStaleSniffing(delete.OptimizerHints, delete):
                    ModuleWalker.InspectAllPredicateLocations(
                        delete, BuildDataModificationScopeChain(del.Target, del.FromClause, delete.WithCtesAndXmlNamespaces), (condition, chain) => InspectSearchConditionCore(condition, chain, state));
                    InspectDerivedTablesInFromClause(del.FromClause, state);
                    break;

                case InsertStatement
                    {
                        InsertSpecification.InsertSource: SelectInsertSource { Select: QuerySpecification inserted },
                    } insert when !DefeatsStaleSniffing(insert.OptimizerHints, insert):
                    InspectQuerySpecificationTree(inserted, BuildScopeChain(inserted.FromClause, insert.WithCtesAndXmlNamespaces), state);
                    break;

                case MergeStatement { MergeSpecification: { } merged } merge when !DefeatsStaleSniffing(merge.OptimizerHints, merge):
                    InspectSearchConditionCore(merged.SearchCondition, BuildMergeScopeChain(merged, merge.WithCtesAndXmlNamespaces), state);
                    InspectDerivedTablesInFromClause(new FromClause { TableReferences = { merged.TableReference } }, state);
                    break;

                case IfStatement branch:
                    InspectSubqueries(branch.Predicate, state);
                    break;

                case WhileStatement loop:
                    InspectSubqueries(loop.Predicate, state);
                    break;

                case SetVariableStatement assignment:
                    InspectSubqueries(assignment.Expression, state);
                    break;

                case DeclareVariableStatement declaration:
                    foreach (var value in declaration.Declarations.Select(d => d.Value))
                    {
                        InspectSubqueries(value, state);
                    }

                    break;

                default:
                    break;
            }
        }

        private void InspectSubqueries(TSqlFragment? fragment, FlowState state)
        {
            if (fragment is null || ReadsTemporaryTable(fragment))
            {
                return;
            }

            var collector = new OutermostQueryCollector();
            fragment.Accept(collector);
            foreach (var specification in collector.Queries)
            {
                InspectQuerySpecificationTree(specification, BuildScopeChain(specification.FromClause, withClause: null), state);
            }
        }

        private sealed class OutermostQueryCollector : TSqlFragmentVisitor
        {
            public List<QuerySpecification> Queries { get; } = [];

            public override void ExplicitVisit(QuerySpecification node) => Queries.Add(node);
        }

        private ScopeChain BuildMergeScopeChain(MergeSpecification merge, WithCtesAndXmlNamespaces? withClause)
        {
            var cteRelations = CteResolver.Resolve(withClause, catalog, EmptyResolvedViews, sourcePath, ledger: null, _walker!.CurrentProcScope);
            var context = new FromScopeResolver.ResolutionContext(catalog, EmptyResolvedViews, sourcePath, Ledger: null, cteRelations, _walker!.CurrentProcScope);
            var (byAlias, ordered) = FromScopeResolver.ResolveForMerge(merge.Target, merge.TableAlias, merge.TableReference, context);
            return [((IReadOnlyDictionary<string, ScopeEntry>)byAlias, (IReadOnlyList<ScopeEntry>)ordered)];
        }

        private void InspectQuerySpecificationTree(QuerySpecification spec, ScopeChain scopeChain, FlowState state)
        {
            ModuleWalker.InspectAllPredicateLocations(spec, scopeChain, (condition, chain) => InspectSearchConditionCore(condition, chain, state));
            InspectDerivedTablesInFromClause(spec.FromClause, state);
        }

        private void InspectDerivedTablesInFromClause(FromClause? fromClause, FlowState state)
        {
            if (fromClause is null)
            {
                return;
            }

            foreach (var reference in fromClause.TableReferences)
            {
                foreach (var derived in FindDerivedTables(reference))
                {
                    if (derived.QueryExpression is QuerySpecification innerSpec)
                    {
                        InspectQuerySpecificationTree(innerSpec, BuildScopeChain(innerSpec.FromClause, withClause: null), state);
                    }
                }
            }
        }

        private static IEnumerable<QueryDerivedTable> FindDerivedTables(TableReference reference)
        {
            switch (reference)
            {
                case QueryDerivedTable derived:
                    yield return derived;
                    break;

                case QualifiedJoin qualified:
                    foreach (var d in FindDerivedTables(qualified.FirstTableReference))
                    {
                        yield return d;
                    }

                    foreach (var d in FindDerivedTables(qualified.SecondTableReference))
                    {
                        yield return d;
                    }

                    break;

                case UnqualifiedJoin unqualified:
                    foreach (var d in FindDerivedTables(unqualified.FirstTableReference))
                    {
                        yield return d;
                    }

                    foreach (var d in FindDerivedTables(unqualified.SecondTableReference))
                    {
                        yield return d;
                    }

                    break;

                case JoinParenthesisTableReference parenthesis:
                    foreach (var d in FindDerivedTables(parenthesis.Join))
                    {
                        yield return d;
                    }

                    break;

                default:
                    break;
            }
        }

        private bool DefeatsStaleSniffing(IList<OptimizerHint> hints, TSqlFragment statement) =>
            hints.Any(h => h.HintKind is OptimizerHintKind.Recompile or OptimizerHintKind.OptimizeFor
                || h is UseHintList useHints && useHints.Hints.Any(hint => string.Equals(hint.Value, "DISABLE_PARAMETER_SNIFFING", StringComparison.OrdinalIgnoreCase)))
            || StatementHints.QueryTraceOnFlags(hints).Contains(4136)
            || (catalog.EnabledGlobalTraceFlags?.Contains(4136) ?? false)
            || ReadsTemporaryTable(statement);

        private static bool ReadsTemporaryTable(TSqlFragment statement)
        {
            var finder = new TemporaryTableFinder();
            statement.Accept(finder);
            return finder.Found;
        }

        private sealed class TemporaryTableFinder : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void ExplicitVisit(NamedTableReference node)
            {
                if (node.SchemaObject.BaseIdentifier.Value.StartsWith('#'))
                {
                    Found = true;
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(VariableTableReference node) => Found = true;
        }

        private ScopeChain BuildScopeChain(FromClause? fromClause, WithCtesAndXmlNamespaces? withClause)
        {
            var cteRelations = CteResolver.Resolve(withClause, catalog, EmptyResolvedViews, sourcePath, ledger: null, _walker!.CurrentProcScope);
            var (byAlias, ordered) = FromScopeResolver.Resolve(fromClause, catalog, EmptyResolvedViews, sourcePath, ledger: null, cteRelations, _walker!.CurrentProcScope);
            return [((IReadOnlyDictionary<string, ScopeEntry>)byAlias, (IReadOnlyList<ScopeEntry>)ordered)];
        }

        private ScopeChain BuildDataModificationScopeChain(TableReference target, FromClause? extraFromClause, WithCtesAndXmlNamespaces? withClause)
        {
            var cteRelations = CteResolver.Resolve(withClause, catalog, EmptyResolvedViews, sourcePath, ledger: null, _walker!.CurrentProcScope);
            var context = new FromScopeResolver.ResolutionContext(catalog, EmptyResolvedViews, sourcePath, Ledger: null, cteRelations, _walker!.CurrentProcScope);
            var (byAlias, ordered) = FromScopeResolver.ResolveForDataModification(target, extraFromClause, context);
            return [((IReadOnlyDictionary<string, ScopeEntry>)byAlias, (IReadOnlyList<ScopeEntry>)ordered)];
        }

        private void InspectSearchConditionCore(BooleanExpression condition, ScopeChain scopeChain, FlowState state)
        {
            if (_walker is { } walker
                && PredicateSurvivalAnalyzer.IsUnsatisfiable(condition, columnRef => walker.ResolveColumnFacts(columnRef, scopeChain)))
            {
                return;
            }

            var firstNew = Findings.Count;
            foreach (var leaf in FindPredicateLeaves(condition))
            {
                switch (leaf)
                {
                    case BooleanComparisonExpression comparison when ToOperatorText(comparison.ComparisonType) is { } op:
                        TryMatchColumnAndVar(comparison.FirstExpression, comparison.SecondExpression, op, comparison, scopeChain, state);
                        TryMatchColumnAndVar(comparison.SecondExpression, comparison.FirstExpression, op, comparison, scopeChain, state);
                        break;

                    case LikePredicate like:
                        TryMatchColumnAndVar(like.FirstExpression, like.SecondExpression, like.NotDefined ? "NOT LIKE" : "LIKE", like, scopeChain, state);
                        break;

                    case BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between or BooleanTernaryExpressionType.NotBetween } between:
                        var betweenOp = between.TernaryExpressionType == BooleanTernaryExpressionType.NotBetween ? "NOT BETWEEN" : "BETWEEN";
                        TryMatchColumnAndVar(between.FirstExpression, between.SecondExpression, betweenOp, between, scopeChain, state);
                        TryMatchColumnAndVar(between.FirstExpression, between.ThirdExpression, betweenOp, between, scopeChain, state);
                        break;

                    case InPredicate inPred:
                        var inOp = inPred.NotDefined ? "NOT IN" : "IN";
                        foreach (var valueExpr in inPred.Values)
                        {
                            TryMatchColumnAndVar(inPred.Expression, valueExpr, inOp, inPred, scopeChain, state);
                        }

                        break;
                }
            }

            if (Findings.Count > firstNew)
            {
                RemoveFindingsOnPinnedUniqueKeys(condition, scopeChain, firstNew);
            }
        }

        private void RemoveFindingsOnPinnedUniqueKeys(BooleanExpression condition, ScopeChain scopeChain, int firstNew)
        {
            var pinned = new List<(string Table, string Column)>();
            foreach (var conjunct in PredicateTreeWalker.FlattenAnd(condition))
            {
                if (conjunct is not BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals } equality)
                {
                    continue;
                }

                foreach (var (columnSide, valueSide) in new[] { (equality.FirstExpression, equality.SecondExpression), (equality.SecondExpression, equality.FirstExpression) })
                {
                    if (columnSide is ColumnReferenceExpression columnRef
                        && valueSide is VariableReference or Literal
                        && ScalarExpressionResolver.ResolveColumnReference(columnRef, scopeChain, sourcePath, ledger: null, catalog) is ColumnProvenance.BaseColumn { Depth: 0 } baseColumn)
                    {
                        pinned.Add((baseColumn.TableQualifiedName, baseColumn.ColumnName));
                    }
                }
            }

            for (var i = Findings.Count - 1; i >= firstNew; i--)
            {
                var table = catalog.Find(Findings[i].TableQualifiedName);
                var pinnedColumns = pinned
                    .Where(p => catalog.IdentifierComparer.Equals(p.Table, Findings[i].TableQualifiedName))
                    .Select(p => p.Column)
                    .ToHashSet(catalog.IdentifierComparer);
                if (table is not null && table.Indexes.Any(index =>
                        index.IsUnique && !index.IsFiltered && !index.IsDisabled && index.KeyColumns.All(pinnedColumns.Contains)))
                {
                    Findings.RemoveAt(i);
                }
            }
        }

        private static IEnumerable<BooleanExpression> FindPredicateLeaves(BooleanExpression expression)
        {
            switch (expression)
            {
                case BooleanComparisonExpression or LikePredicate or BooleanTernaryExpression or InPredicate:
                    yield return expression;
                    break;

                case BooleanBinaryExpression binary:
                    foreach (var c in FindPredicateLeaves(binary.FirstExpression))
                    {
                        yield return c;
                    }

                    foreach (var c in FindPredicateLeaves(binary.SecondExpression))
                    {
                        yield return c;
                    }

                    break;

                case BooleanParenthesisExpression paren:
                    foreach (var c in FindPredicateLeaves(paren.Expression))
                    {
                        yield return c;
                    }

                    break;

                default:
                    break;
            }
        }

        private void TryMatchColumnAndVar(
            ScalarExpression? columnSide,
            ScalarExpression? variableSide,
            string operatorText,
            TSqlFragment predicateSite,
            ScopeChain scopeChain,
            FlowState state)
        {
            if (catalog.IsScopedConfigurationDisabled("PARAMETER_SNIFFING"))
            {
                return;
            }

            if (AstUnwrap.Scalar(columnSide) is not ColumnReferenceExpression columnRef
                || AstUnwrap.Scalar(variableSide) is not VariableReference variableRef
                || !state.Reassigned!.Contains(variableRef.Name))
            {
                return;
            }

            var provenance = ScalarExpressionResolver.ResolveColumnReference(columnRef, scopeChain, sourcePath, ledger: null, catalog);
            if (provenance is not ColumnProvenance.BaseColumn { Depth: 0 } baseColumn
                || baseColumn.TableQualifiedName.StartsWith('@'))
            {
                return;
            }

            var indexed = catalog.Find(baseColumn.TableQualifiedName)?.IsIndexedColumn(baseColumn.ColumnName, catalog.IdentifierComparer) ?? false;
            var site = state.ReassignmentSites![variableRef.Name];

            Findings.Add(new ParameterReassignmentPredicateFinding(
                baseColumn.TableQualifiedName, baseColumn.ColumnName, indexed, variableRef.Name, operatorText,
                site.StartLine, site.StartColumn,
                sourcePath, predicateSite.StartLine, predicateSite.StartColumn));
        }

        private static string? ToOperatorText(BooleanComparisonType comparisonType) =>
            Normalization.CmpOpHelper.ToOperatorText(comparisonType, includeNegatedAliases: false);

        private static FlowState CloneState(FlowState state) => state.Declined
            ? state
            : new FlowState([.. state.Reassigned!], new Dictionary<string, TSqlFragment>(state.ReassignmentSites!, StringComparer.OrdinalIgnoreCase), false);

        private static FlowState IntersectBranches(FlowState a, FlowState b)
        {
            if (a.Declined || b.Declined)
            {
                return FlowState.Declined_();
            }

            var merged = new HashSet<string>(a.Reassigned!, StringComparer.OrdinalIgnoreCase);
            merged.IntersectWith(b.Reassigned!);

            var sites = new Dictionary<string, TSqlFragment>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in merged)
            {

                sites[name] = b.ReassignmentSites!.TryGetValue(name, out var bSite) ? bSite : a.ReassignmentSites![name];
            }

            return new FlowState(merged, sites, false);
        }
    }
}
