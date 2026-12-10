using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates.Normalization;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class CatchAllPredicateScanner
{
    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    public static IReadOnlyList<CatchAllPredicateFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
    return Harvest(rule);
    }
    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<CatchAllPredicateFinding> Harvest(Rule rule) =>
            [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog) : IModuleRule
    {
        public List<CatchAllPredicateFinding> Findings { get; } = [];

        private readonly HashSet<string> _formalParameterNames = new(StringComparer.OrdinalIgnoreCase);

        private readonly Stack<(bool Recompile, IList<OptimizerHint> Hints, TSqlFragment? Fragment)> _statementRecompileStack = new();

        private bool _statementHasOptionRecompile;

        private const int OptionalParameterOptimizationMinimumCompatibilityLevel = 170;

        private IList<OptimizerHint> _statementHints = [];

        private bool _queryTakesPlanPerBranch;

        private readonly Dictionary<string, SqlType?> _parameterTypes = new(StringComparer.OrdinalIgnoreCase);

        private HashSet<string> _previousFormalParameterNames = new(StringComparer.OrdinalIgnoreCase);

        public void OnEnterProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker)
        {
            _previousFormalParameterNames = new HashSet<string>(_formalParameterNames, StringComparer.OrdinalIgnoreCase);

            _formalParameterNames.Clear();
            _parameterTypes.Clear();
            foreach (var parameter in node.Parameters)
            {
                _formalParameterNames.Add(parameter.VariableName.Value);
                _parameterTypes[parameter.VariableName.Value] = SqlTypeReferenceResolver.Resolve(parameter.DataType, columnCollation: null, catalog.TypeAliases);
            }
        }

        public void OnLeaveProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker)
        {
            _formalParameterNames.Clear();
            foreach (var name in _previousFormalParameterNames)
            {
                _formalParameterNames.Add(name);
            }

        }

        public void OnEnterTriggerBody(TriggerStatementBody node, ModuleWalker walker)
        {
            _formalParameterNames.Clear();
        }

        public void OnEnterSelectStatementScope(SelectStatement node, ModuleWalker walker)
        {
            _statementRecompileStack.Push(BeginStatementOptimizerHints(node, node.OptimizerHints));
        }

        public void OnLeaveSelectStatementScope(SelectStatement node, ModuleWalker walker)
        {
            var prev = _statementRecompileStack.Pop();
            _statementHasOptionRecompile = prev.Recompile;
            _statementHints = prev.Hints;
            _statementFragment = prev.Fragment;
        }

        private readonly HashSet<QuerySpecification> _queriesWithoutAPlanPerBranch = [];

        public void OnEnterTSqlBatch(TSqlBatch node, ModuleWalker walker) =>
            node.Accept(new PlanPerBranchExclusions(_queriesWithoutAPlanPerBranch));

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (!_statementHasOptionRecompile)
            {
                _queryTakesPlanPerBranch = !_queriesWithoutAPlanPerBranch.Contains(node);
                _candidates.Clear();
                ModuleWalker.InspectAllPredicateLocations(node, scopeChain, (condition, chain) => InspectSearchCondition(condition, chain, walker));
                FlushStatementPredicates(walker);
            }
        }

        public void OnEnterInsertStatementScope(InsertStatement node, ModuleWalker walker) =>
            _statementRecompileStack.Push(BeginStatementOptimizerHints(node, node.OptimizerHints));

        public void OnLeaveInsertStatementScope(InsertStatement node, ModuleWalker walker)
        {
            var prev = _statementRecompileStack.Pop();
            _statementHasOptionRecompile = prev.Recompile;
            _statementHints = prev.Hints;
            _statementFragment = prev.Fragment;
        }

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            _statementRecompileStack.Push(BeginStatementOptimizerHints(node, node.OptimizerHints));
            if (!_statementHasOptionRecompile)
            {
                _queryTakesPlanPerBranch = true;
                _candidates.Clear();
                ModuleWalker.InspectAllPredicateLocations(node, scopeChain, (condition, chain) => InspectSearchCondition(condition, chain, walker));
                FlushStatementPredicates(walker);
            }
        }

        public void OnLeaveUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            var prev = _statementRecompileStack.Pop();
            _statementHasOptionRecompile = prev.Recompile;
            _statementHints = prev.Hints;
            _statementFragment = prev.Fragment;
        }

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            _statementRecompileStack.Push(BeginStatementOptimizerHints(node, node.OptimizerHints));
            if (!_statementHasOptionRecompile)
            {
                _queryTakesPlanPerBranch = true;
                _candidates.Clear();
                ModuleWalker.InspectAllPredicateLocations(node, scopeChain, (condition, chain) => InspectSearchCondition(condition, chain, walker));
                FlushStatementPredicates(walker);
            }
        }

        public void OnLeaveDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            var prev = _statementRecompileStack.Pop();
            _statementHasOptionRecompile = prev.Recompile;
            _statementHints = prev.Hints;
            _statementFragment = prev.Fragment;
        }

        public void OnEnterMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            _statementRecompileStack.Push(BeginStatementOptimizerHints(node, node.OptimizerHints));

        public void OnLeaveMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            var prev = _statementRecompileStack.Pop();
            _statementHasOptionRecompile = prev.Recompile;
            _statementHints = prev.Hints;
            _statementFragment = prev.Fragment;
        }

        private TSqlFragment? _statementFragment;

        private (bool Recompile, IList<OptimizerHint> Hints, TSqlFragment? Fragment) BeginStatementOptimizerHints(TSqlFragment statement, IList<OptimizerHint> hints)
        {
            var previous = (_statementHasOptionRecompile, _statementHints, _statementFragment);
            _statementFragment = statement;
            _statementHints = hints;
            _statementHasOptionRecompile = hints.Any(h => h.HintKind == OptimizerHintKind.Recompile);
            return previous;
        }

        private readonly List<CatchAllPredicateFinding> _candidates = [];

        private void FlushStatementPredicates(ModuleWalker walker)
        {
            var distinctParamCount = _candidates.Select(c => c.ParameterName).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            var eligibleParamCount = distinctParamCount == 1;
            Findings.AddRange(_candidates.Where(c => !(eligibleParamCount && CompilesAPlanPerBranch(c.ParameterName, walker.CurrentProcScope))));
        }

        private OptimizerEnvironment? _environment;

        private bool CompilesAPlanPerBranch(string variableName, string? moduleName)
        {
            if (!_queryTakesPlanPerBranch)
            {
                return false;
            }

            var env = _environment ??= OptimizerEnvironment.From(catalog);
            var model = _statementFragment is not null
                ? env.ForStatement(_statementFragment, _statementHints, moduleName)
                : env.ForStatement(_statementHints, moduleName);
            return model.OptimizerLevelAtLeast(OptionalParameterOptimizationMinimumCompatibilityLevel) == Knowledge.Yes
                && model.TraceFlagActive(4136) != Knowledge.Yes
                && !catalog.IsScopedConfigurationDisabled("OPTIONAL_PARAMETER_OPTIMIZATION")
                && !catalog.IsScopedConfigurationDisabled("PARAMETER_SNIFFING")
                && ParameterSensitivePlanEligibility.ParameterIsEligible(_parameterTypes.GetValueOrDefault(variableName)) != Knowledge.No
                && !StatementHints.UsesHint(model.EffectiveHints, "DISABLE_OPTIONAL_PARAMETER_OPTIMIZATION")
                && !StatementHints.OptimizesForUnknown(model.EffectiveHints, variableName);
        }

        private void InspectSearchCondition(BooleanExpression? searchCondition, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (searchCondition is null)
            {
                return;
            }

            var dead = PredicateSurvivalAnalyzer.FindDeadComparisons(searchCondition, columnRef => walker.ResolveColumnFacts(columnRef, scopeChain));

            var drivenTables = FindTablesDrivenBySargableConjunct(searchCondition, scopeChain);

            foreach (var orClause in FlattenOr(searchCondition))
            {
                InspectOrClause(orClause, scopeChain, dead, drivenTables);
            }
        }

        private HashSet<string> FindTablesDrivenBySargableConjunct(BooleanExpression searchCondition, ScopeChain scopeChain)
        {
            var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var conjunct in FlattenAnd(searchCondition))
            {
                if (conjunct is not BooleanComparisonExpression comparison
                    || comparison.ComparisonType is not (BooleanComparisonType.Equals or BooleanComparisonType.LessThan
                        or BooleanComparisonType.GreaterThan or BooleanComparisonType.LessThanOrEqualTo
                        or BooleanComparisonType.GreaterThanOrEqualTo))
                {
                    continue;
                }

                var column = comparison.FirstExpression as ColumnReferenceExpression;
                var other = comparison.SecondExpression;
                if (column is null)
                {
                    column = comparison.SecondExpression as ColumnReferenceExpression;
                    other = comparison.FirstExpression;
                }

                if (column is null || other is not (VariableReference or Literal))
                {
                    continue;
                }

                var provenance = ScalarExpressionResolver.ResolveColumnReference(column, scopeChain, sourcePath, ledger: null, catalog);
                if (provenance is ColumnProvenance.BaseColumn { Depth: 0 } baseColumn
                    && catalog.Find(baseColumn.TableQualifiedName)?.IsIndexedColumn(baseColumn.ColumnName, catalog.IdentifierComparer) == true)
                {
                    tables.Add(baseColumn.TableQualifiedName);
                }
            }

            return tables;
        }

        private static IEnumerable<BooleanExpression> FlattenAnd(BooleanExpression expression)
        {
            switch (expression)
            {
                case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } and:
                    foreach (var leaf in FlattenAnd(and.FirstExpression).Concat(FlattenAnd(and.SecondExpression)))
                    {
                        yield return leaf;
                    }

                    break;

                case BooleanParenthesisExpression paren:
                    foreach (var leaf in FlattenAnd(paren.Expression))
                    {
                        yield return leaf;
                    }

                    break;

                default:
                    yield return expression;
                    break;
            }
        }

        private static IEnumerable<IReadOnlyList<BooleanExpression>> FlattenOr(BooleanExpression expression)
        {
            switch (expression)
            {
                case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } and:
                    foreach (var group in FlattenOr(and.FirstExpression))
                    {
                        yield return group;
                    }

                    foreach (var group in FlattenOr(and.SecondExpression))
                    {
                        yield return group;
                    }

                    break;

                case BooleanParenthesisExpression paren:
                    foreach (var group in FlattenOr(paren.Expression))
                    {
                        yield return group;
                    }

                    break;

                case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or }:
                    yield return [.. FlattenOrLeaves(expression)];
                    break;

                default:
                    break;
            }
        }

        private static IEnumerable<BooleanExpression> FlattenOrLeaves(BooleanExpression expression)
        {
            switch (expression)
            {
                case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or } or_:
                    foreach (var leaf in FlattenOrLeaves(or_.FirstExpression))
                    {
                        yield return leaf;
                    }

                    foreach (var leaf in FlattenOrLeaves(or_.SecondExpression))
                    {
                        yield return leaf;
                    }

                    break;

                case BooleanParenthesisExpression paren:
                    foreach (var leaf in FlattenOrLeaves(paren.Expression))
                    {
                        yield return leaf;
                    }

                    break;

                default:
                    yield return expression;
                    break;
            }
        }

        private void InspectOrClause(
            IReadOnlyList<BooleanExpression> orLeaves,
            ScopeChain scopeChain,
            IReadOnlySet<TSqlFragment> dead,
            IReadOnlySet<string> drivenTables)
        {

            var isNullVariables = orLeaves
                .OfType<BooleanIsNullExpression>()
                .Where(n => !n.IsNot)
                .Select(n => n.Expression as VariableReference)
                .Where(v => v is not null)
                .Select(v => v!.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var equality in orLeaves.OfType<BooleanComparisonExpression>().Where(c => c.ComparisonType == BooleanComparisonType.Equals && !dead.Contains(c)))
            {
                TryMatchCatchAllPair(equality.FirstExpression, equality.SecondExpression, isNullVariables, scopeChain, drivenTables, equality);
                TryMatchCatchAllPair(equality.SecondExpression, equality.FirstExpression, isNullVariables, scopeChain, drivenTables, equality);
            }
        }

        private void TryMatchCatchAllPair(
            ScalarExpression columnSide, ScalarExpression variableSide, HashSet<string> isNullVariables,
            ScopeChain scopeChain,
            IReadOnlySet<string> drivenTables,
            TSqlFragment node)
        {
            if (columnSide is not ColumnReferenceExpression columnRef
                || variableSide is not VariableReference variableRef
                || !isNullVariables.Contains(variableRef.Name)
                || !_formalParameterNames.Contains(variableRef.Name))
            {
                return;
            }

            var provenance = ScalarExpressionResolver.ResolveColumnReference(columnRef, scopeChain, sourcePath, ledger: null, catalog);
            if (provenance is not ColumnProvenance.BaseColumn { Depth: 0 } baseColumn
                || drivenTables.Contains(baseColumn.TableQualifiedName))
            {
                return;
            }

            var table = catalog.Find(baseColumn.TableQualifiedName);
            var indexed = table?.IsIndexedColumn(baseColumn.ColumnName, catalog.IdentifierComparer) ?? false;
            if (table is not null && !indexed)
            {
                return;
            }

            _candidates.Add(new CatchAllPredicateFinding(
                baseColumn.TableQualifiedName, baseColumn.ColumnName, indexed, variableRef.Name,
                sourcePath, node.StartLine, node.StartColumn));
        }
    }
}
