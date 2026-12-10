using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class CompatibilityPerformanceScanner
{
    private const int InterleavedExecutionLevel = 140;

    private const int SpatialSridFilterLevel = 140;

    private const int OrIndexUnionLevel = 160;

    private const int NcciNarrowDmlLevel = 140;

    private const int LowCompatOrArmLimit = 64;

    private static readonly int HighCompatOrArmLimit = SelectToIndexUnionRule.MaxOrArms(OrIndexUnionLevel);

    private const int OrUnionDisableTraceFlag = 8727;

    private const int InterleavedDisableTraceFlag = 11005;

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    private static readonly HashSet<string> SpatialMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "STIntersects",
        "STContains",
        "STWithin",
        "STEquals",
        "STTouches",
        "STOverlaps",
        "STDistance",
        "Filter",
    };

    public static IReadOnlyList<CompatibilityPerformanceFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<CompatibilityPerformanceFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column)
                .ThenBy(f => f.Kind),
        ];

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog) : VariableTrackingModuleRule(catalog), IModuleRule
    {
        private readonly OptimizerEnvironment _environment = OptimizerEnvironment.From(catalog);

        private readonly Stack<StatementState> _statements = new();

        public List<CompatibilityPerformanceFinding> Findings { get; } = [];

        private sealed record StatementState(
            StatementOptimizerModel Model,
            bool IsDmlOrInto,
            bool HasConsumingOperator,
            Dictionary<string, CatalogTable> TablesByAlias,
            HashSet<string> ForceSeekTables);

        public void OnEnterSelectStatementScope(SelectStatement node, ModuleWalker walker)
        {
            var bound = SqlAlgebrizer.Bind(node, Catalog);
            if (bound.Root is not RelUnmodeled
                && QueryNormalizer.Normalize(bound.Root, bound.ColRefs, Catalog) is RelConstTableGet { RowCount: 0 })
            {
                _contradictoryStatements.Push(true);
            }
            else
            {
                _contradictoryStatements.Push(false);
            }

            var model = _environment.ForStatement(node, node.OptimizerHints, walker.CurrentProcScope);
            var probe = new SelectShapeProbe(Catalog, walker.CurrentProcScope);
            node.QueryExpression?.Accept(probe);
            _statements.Push(new StatementState(model, node.Into is not null, probe.HasConsumingOperator, probe.TablesByAlias, probe.ForceSeekTables));
        }

        private readonly Stack<bool> _contradictoryStatements = new();

        public void OnLeaveSelectStatementScope(SelectStatement node, ModuleWalker walker)
        {
            if (_contradictoryStatements.Count > 0)
            {
                _contradictoryStatements.Pop();
            }

            _statements.Pop();
        }

        public void OnEnterInsertStatementScope(InsertStatement node, ModuleWalker walker)
        {
            var model = _environment.ForStatement(node, node.OptimizerHints, walker.CurrentProcScope);
            var (tables, forceSeekTables) = CollectTables(node.InsertSpecification.InsertSource);
            _statements.Push(new StatementState(model, IsDmlOrInto: true, HasConsumingOperator: true, tables, forceSeekTables));
            InspectDmlTarget(node.InsertSpecification.Target, node, model, tables);
        }

        public void OnLeaveInsertStatementScope(InsertStatement node, ModuleWalker walker) => _statements.Pop();

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            var model = _environment.ForStatement(node, node.OptimizerHints, walker.CurrentProcScope);
            var (tables, forceSeekTables) = CollectTables(node.UpdateSpecification.FromClause);
            _statements.Push(new StatementState(model, IsDmlOrInto: true, HasConsumingOperator: true, tables, forceSeekTables));
            InspectDmlTarget(node.UpdateSpecification.Target, node, model, tables);
        }

        public void OnLeaveUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker) => _statements.Pop();

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            var model = _environment.ForStatement(node, node.OptimizerHints, walker.CurrentProcScope);
            var (tables, forceSeekTables) = CollectTables(node.DeleteSpecification.FromClause);
            _statements.Push(new StatementState(model, IsDmlOrInto: true, HasConsumingOperator: true, tables, forceSeekTables));
            InspectDmlTarget(node.DeleteSpecification.Target, node, model, tables);
        }

        public void OnLeaveDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker) => _statements.Pop();

        public void OnEnterMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            var model = _environment.ForStatement(node, node.OptimizerHints, walker.CurrentProcScope);
            var tables = new Dictionary<string, CatalogTable>(Catalog.IdentifierComparer);
            var forceSeekTables = new HashSet<string>(Catalog.IdentifierComparer);
            _statements.Push(new StatementState(model, IsDmlOrInto: true, HasConsumingOperator: true, tables, forceSeekTables));
            InspectDmlTarget(node.MergeSpecification.Target, node, model, tables);
        }

        public void OnLeaveMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker) => _statements.Pop();

        public void OnEnterFromClause(FromClause node, ModuleWalker walker)
        {
            if (!_statements.TryPeek(out var state) || !state.HasConsumingOperator)
            {
                return;
            }

            foreach (var tableReference in node.TableReferences)
            {
                InspectFromReference(tableReference, state, isApplySecondSide: false);
            }
        }

        private const int NcciWideDmlForceTraceFlag = 10223;

        private int _whereClauseDepth;

        private readonly HashSet<FunctionCall> _zeroComparedSpatialCalls = [];

        public void OnEnterFunctionCall(FunctionCall node, ModuleWalker walker)
        {
            if (_whereClauseDepth <= 0
                || _zeroComparedSpatialCalls.Contains(node)
                || !_statements.TryPeek(out var state)
                || node.CallTarget is not MultiPartIdentifierCallTarget target
                || node.FunctionName?.Value is not { } fn
                || !SpatialMethods.Contains(fn)
                || state.Model.GatedAtLeast(SpatialSridFilterLevel) != Knowledge.No)
            {
                return;
            }

            var columnRef = new ColumnReferenceExpression { MultiPartIdentifier = target.MultiPartIdentifier };
            var chain = walker.CurrentScopeChain();
            var type = TypeOf(columnRef, chain);
            if (type is not { Category: SqlTypeCategory.Geometry or SqlTypeCategory.Geography })
            {
                return;
            }

            if (ResolveTableAndColumn(columnRef, state) is not var (table, columnName)
                || !table.Indexes.Any(i => i.IsSpatialIndex && !i.IsDisabled && i.KeyColumns.Concat(i.IncludedColumns).Contains(columnName, Catalog.IdentifierComparer)))
            {
                return;
            }

            Findings.Add(new CompatibilityPerformanceFinding(
                CompatibilityPerformanceKind.SpatialSridFilterConversion,
                $"{table.QualifiedName}.{columnName}",
                $"{fn}()",
                state.Model.OptimizerLevel,
                sourcePath,
                node.StartLine,
                node.StartColumn,
                FindingConfidence.Medium));
        }

        public void OnEnterWhereClause(WhereClause node, ModuleWalker walker)
        {
            _whereClauseDepth++;
            CollectZeroComparedSpatialCalls(node.SearchCondition);
            if ((_contradictoryStatements.Count > 0 && _contradictoryStatements.Peek())
                || !_statements.TryPeek(out var state)
                || node.SearchCondition is null
                || state.Model.GatedAtLeast(OrIndexUnionLevel) != Knowledge.No
                || state.Model.TraceFlagActive(OrUnionDisableTraceFlag) == Knowledge.Yes)
            {
                return;
            }

            foreach (var conjunct in FlattenAnd(node.SearchCondition))
            {
                InspectOrConjunct(conjunct, state);
            }
        }

        public void OnLeaveWhereClause(WhereClause node, ModuleWalker walker)
        {
            if (_whereClauseDepth > 0)
            {
                _whereClauseDepth--;
            }
        }

        private void InspectOrConjunct(BooleanExpression conjunct, StatementState state)
        {
            if (conjunct is not BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or } orExpr)
            {
                return;
            }

            var arms = FlattenOr(orExpr);
            if (arms.Count <= LowCompatOrArmLimit || arms.Count > HighCompatOrArmLimit)
            {
                return;
            }

            CatalogTable? targetTable = null;
            var distinctColumns = new HashSet<string>(Catalog.IdentifierComparer);
            foreach (var arm in arms)
            {
                if (ExtractLeadingIndexedEqualityColumn(arm, state) is not var (armTable, armCol))
                {
                    return;
                }

                distinctColumns.Add(armCol);
                if (targetTable is null)
                {
                    targetTable = armTable;
                }
                else if (!Catalog.IdentifierComparer.Equals(targetTable.QualifiedName, armTable.QualifiedName))
                {
                    return;
                }
            }

            if (targetTable is null
                || distinctColumns.Count < 2
                || targetTable.RowCount is not { } tableRows
                || tableRows < 10L * arms.Count
                || HasForceSeekHint(targetTable, state))
            {
                return;
            }

            Findings.Add(new CompatibilityPerformanceFinding(
                CompatibilityPerformanceKind.OrIndexUnionLimitBelow160,
                targetTable.QualifiedName,
                $"{arms.Count} OR arms",
                state.Model.OptimizerLevel,
                sourcePath,
                conjunct.StartLine,
                conjunct.StartColumn,
                FindingConfidence.Medium));
        }

        private void CollectZeroComparedSpatialCalls(BooleanExpression? searchCondition)
        {
            if (searchCondition is null)
            {
                return;
            }

            foreach (var conjunct in FlattenAnd(searchCondition))
            {
                if (conjunct is BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals } cmp)
                {
                    if (cmp.FirstExpression is FunctionCall fn1 && IsZeroLiteral(cmp.SecondExpression))
                    {
                        _zeroComparedSpatialCalls.Add(fn1);
                    }
                    else if (cmp.SecondExpression is FunctionCall fn2 && IsZeroLiteral(cmp.FirstExpression))
                    {
                        _zeroComparedSpatialCalls.Add(fn2);
                    }
                }
            }
        }

        private static bool IsZeroLiteral(ScalarExpression expr) =>
            expr is IntegerLiteral { Value: "0" };

        private (CatalogTable Table, string ColumnName)? ExtractLeadingIndexedEqualityColumn(BooleanExpression arm, StatementState state)
        {
            var inner = UnwrapParens(arm);
            ColumnReferenceExpression? colRef = null;
            if (inner is BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals } cmp)
            {
                colRef = cmp.FirstExpression as ColumnReferenceExpression ?? cmp.SecondExpression as ColumnReferenceExpression;
            }
            else if (inner is InPredicate { NotDefined: false } inPred)
            {
                colRef = inPred.Expression as ColumnReferenceExpression;
            }

            if (colRef is null
                || ResolveTableAndColumn(colRef, state) is not var (table, columnName)
                || !HasLeadingIndexOn(table, columnName))
            {
                return null;
            }

            return (table, columnName);
        }

        private (CatalogTable Table, string ColumnName)? ResolveTableAndColumn(ColumnReferenceExpression colRef, StatementState state)
        {
            var identifiers = colRef.MultiPartIdentifier?.Identifiers;
            if (identifiers is null || identifiers.Count == 0)
            {
                return null;
            }

            var columnName = identifiers[^1].Value;
            if (identifiers.Count >= 2)
            {
                return state.TablesByAlias.TryGetValue(identifiers[^2].Value, out var aliased)
                    && aliased.FindColumn(columnName, Catalog.IdentifierComparer) is not null
                    ? (aliased, columnName)
                    : null;
            }

            var candidates = state.TablesByAlias.Values
                .Where(t => t.FindColumn(columnName, Catalog.IdentifierComparer) is not null)
                .Distinct()
                .ToList();
            return candidates.Count == 1 ? (candidates[0], columnName) : null;
        }

        private bool HasLeadingIndexOn(CatalogTable table, string columnName) =>
            table.Indexes.Any(i => !i.IsDisabled && !i.IsColumnstore && !i.IsSpatialIndex && !i.IsXmlIndex && !i.IsJsonIndex
                && i.KeyColumns.Count > 0 && Catalog.IdentifierComparer.Equals(i.KeyColumns[0], columnName));

        private static bool HasForceSeekHint(CatalogTable table, StatementState state) =>
            state.ForceSeekTables.Contains(table.QualifiedName);

        private void InspectFromReference(TableReference tableReference, StatementState state, bool isApplySecondSide)
        {
            switch (tableReference)
            {
                case JoinTableReference join:
                    var isApply = join is UnqualifiedJoin { UnqualifiedJoinType: UnqualifiedJoinType.CrossApply or UnqualifiedJoinType.OuterApply };
                    InspectFromReference(join.FirstTableReference, state, isApplySecondSide: false);
                    InspectFromReference(join.SecondTableReference, state, isApplySecondSide: isApply);
                    break;
                case JoinParenthesisTableReference parenthesis:
                    InspectFromReference(parenthesis.Join, state, isApplySecondSide);
                    break;
                case SchemaObjectFunctionTableReference function:
                    var qualifiedName = Catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(function.SchemaObject));
                    if (!Catalog.TryGetTableValuedFunctionKind(qualifiedName, out var kind) || kind != TableValuedFunctionKind.MultiStatement)
                    {
                        return;
                    }

                    if (isApplySecondSide && HasOuterColumnReference(function))
                    {
                        return;
                    }

                    if (!IsInterleavedExecutionBlocked(state))
                    {
                        return;
                    }

                    var estimatorVerdict = state.Model.UsesLegacyEstimator;
                    if (estimatorVerdict == Knowledge.Unknown)
                    {
                        return;
                    }

                    var detail = estimatorVerdict == Knowledge.Yes
                        ? "estimated at 1 row under the legacy estimator"
                        : "estimated at 100 rows under the new estimator";
                    Findings.Add(new CompatibilityPerformanceFinding(
                        CompatibilityPerformanceKind.MstvfFixedEstimate,
                        qualifiedName,
                        detail,
                        state.Model.OptimizerLevel,
                        sourcePath,
                        function.StartLine,
                        function.StartColumn,
                        FindingConfidence.High));
                    break;
            }
        }

        private bool IsInterleavedExecutionBlocked(StatementState state)
        {
            if (state.IsDmlOrInto
                || Catalog.IsScopedConfigurationDisabled("INTERLEAVED_EXECUTION_TVF")
                || state.Model.TraceFlagActive(InterleavedDisableTraceFlag) == Knowledge.Yes
                || StatementHints.UsesHint(state.Model.EffectiveHints, "DISABLE_INTERLEAVED_EXECUTION_TVF")
                || StatementHints.UsesHint(state.Model.EffectiveHints, "DISABLE_PARAMETER_SNIFFING"))
            {
                return true;
            }

            return state.Model.OptimizerLevelAtLeast(InterleavedExecutionLevel) == Knowledge.No;
        }

        private static bool HasOuterColumnReference(SchemaObjectFunctionTableReference function)
        {
            var probe = new ColumnReferenceProbe();
            foreach (var param in function.Parameters)
            {
                param.Accept(probe);
            }

            return probe.Found;
        }

        private void InspectDmlTarget(TableReference target, TSqlFragment statement, StatementOptimizerModel model, Dictionary<string, CatalogTable> tablesByAlias)
        {
            var forcedByTf = model.TraceFlagActive(NcciWideDmlForceTraceFlag) == Knowledge.Yes;
            if ((!forcedByTf && model.OptimizerLevelAtLeast(NcciNarrowDmlLevel) != Knowledge.No)
                || target is not NamedTableReference named)
            {
                return;
            }

            var rawName = SchemaObjectNameHelper.Qualify(named.SchemaObject);
            CatalogTable? table = null;
            if (named.SchemaObject.SchemaIdentifier is null && tablesByAlias.TryGetValue(named.SchemaObject.BaseIdentifier.Value, out var aliased))
            {
                table = aliased;
            }
            else
            {
                table = Catalog.Find(Catalog.ResolveSynonymName(rawName));
            }

            if (table is null)
            {
                return;
            }

            var nccis = table.Indexes.Where(i => i.IsColumnstore && !i.IsClustered && !i.IsDisabled).ToList();
            if (nccis.Count == 0)
            {
                return;
            }

            if (statement is UpdateStatement update && !UpdateTouchesAnyNcciColumn(update, nccis))
            {
                return;
            }

            Findings.Add(new CompatibilityPerformanceFinding(
                CompatibilityPerformanceKind.NcciWideDmlBelow140,
                table.QualifiedName,
                "separate wide NCCI maintenance branch",
                model.OptimizerLevel,
                sourcePath,
                statement.StartLine,
                statement.StartColumn,
                FindingConfidence.High));
        }

        private bool UpdateTouchesAnyNcciColumn(UpdateStatement update, List<CatalogIndex> nccis)
        {
            var modifiedColumns = update.UpdateSpecification.SetClauses
                .OfType<AssignmentSetClause>()
                .Select(c => c.Column?.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value)
                .OfType<string>()
                .ToHashSet(Catalog.IdentifierComparer);

            if (modifiedColumns.Count == 0)
            {
                return true;
            }

            foreach (var ncci in nccis)
            {
                var ncciCols = ncci.KeyColumns.Concat(ncci.IncludedColumns).ToList();
                if (ncciCols.Count == 0 || ncciCols.Any(modifiedColumns.Contains))
                {
                    return true;
                }
            }

            return false;
        }

        private (Dictionary<string, CatalogTable> Tables, HashSet<string> ForceSeekTables) CollectTables(TSqlFragment? fragment)
        {
            var tables = new Dictionary<string, CatalogTable>(Catalog.IdentifierComparer);
            var forceSeekTables = new HashSet<string>(Catalog.IdentifierComparer);
            if (fragment is null)
            {
                return (tables, forceSeekTables);
            }

            var collector = new NamedTableCollector(Catalog, tables, forceSeekTables);
            fragment.Accept(collector);
            return (tables, forceSeekTables);
        }

        private static IEnumerable<BooleanExpression> FlattenAnd(BooleanExpression expr)
        {
            var unwrapped = UnwrapParens(expr);
            if (unwrapped is BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } andExpr)
            {
                foreach (var left in FlattenAnd(andExpr.FirstExpression))
                {
                    yield return left;
                }

                foreach (var right in FlattenAnd(andExpr.SecondExpression))
                {
                    yield return right;
                }

                yield break;
            }

            yield return unwrapped;
        }

        private static List<BooleanExpression> FlattenOr(BooleanBinaryExpression orExpr)
        {
            var arms = new List<BooleanExpression>();
            Collect(orExpr, arms);
            return arms;

            static void Collect(BooleanExpression current, List<BooleanExpression> list)
            {
                var unwrapped = UnwrapParens(current);
                if (unwrapped is BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or } nested)
                {
                    Collect(nested.FirstExpression, list);
                    Collect(nested.SecondExpression, list);
                }
                else
                {
                    list.Add(unwrapped);
                }
            }
        }

        private static BooleanExpression UnwrapParens(BooleanExpression expr)
        {
            while (expr is BooleanParenthesisExpression p)
            {
                expr = p.Expression;
            }

            return expr;
        }

        private SqlType? TypeOf(ScalarExpression expression, ScopeChain chain) =>
            ScalarExpressionResolver.ResolveScalarType(
                expression, chain, sourcePath, new ScalarExpressionResolver.ScalarTypeContext(Ledger: null, Catalog.TypeAliases, Catalog, VariableTypes));

        private sealed class SelectShapeProbe(DatabaseCatalog catalog, string? procScope) : TSqlFragmentVisitor
        {
            public bool HasConsumingOperator { get; private set; }

            public Dictionary<string, CatalogTable> TablesByAlias { get; } = new(catalog.IdentifierComparer);

            public HashSet<string> ForceSeekTables { get; } = new(catalog.IdentifierComparer);

            public override void ExplicitVisit(BinaryQueryExpression node)
            {
                HasConsumingOperator = true;
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(QualifiedJoin node)
            {
                HasConsumingOperator = true;
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(UnqualifiedJoin node)
            {
                HasConsumingOperator = true;
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(OrderByClause node) => HasConsumingOperator = true;

            public override void ExplicitVisit(GroupByClause node) => HasConsumingOperator = true;

            public override void ExplicitVisit(HavingClause node) => HasConsumingOperator = true;

            public override void ExplicitVisit(WhereClause node) => HasConsumingOperator = true;

            public override void ExplicitVisit(NamedTableReference node)
            {
                var qualified = catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(node.SchemaObject));
                if (catalog.Find(qualified, procScope) is { } table)
                {
                    var key = node.Alias?.Value ?? node.SchemaObject.BaseIdentifier.Value;
                    TablesByAlias[key] = table;
                    if (node.TableHints.Any(h => h.HintKind == TableHintKind.ForceSeek))
                    {
                        ForceSeekTables.Add(table.QualifiedName);
                    }
                }
            }
        }

        private sealed class NamedTableCollector(
            DatabaseCatalog catalog,
            Dictionary<string, CatalogTable> tables,
            HashSet<string> forceSeekTables) : TSqlFragmentVisitor
        {
            public override void ExplicitVisit(NamedTableReference node)
            {
                var qualified = catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(node.SchemaObject));
                if (catalog.Find(qualified) is { } table)
                {
                    var key = node.Alias?.Value ?? node.SchemaObject.BaseIdentifier.Value;
                    tables[key] = table;
                    if (node.TableHints.Any(h => h.HintKind == TableHintKind.ForceSeek))
                    {
                        forceSeekTables.Add(table.QualifiedName);
                    }
                }
            }
        }

        private sealed class ColumnReferenceProbe : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void ExplicitVisit(ColumnReferenceExpression node) => Found = true;
        }
    }
}
