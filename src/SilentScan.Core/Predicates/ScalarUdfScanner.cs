using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;
using SilentScan.Core.Common;

namespace SilentScan.Core.Predicates;

public static class ScalarUdfScanner
{
    public static IReadOnlyList<ScalarUdfFinding> Scan(
        SqlParseResult parseResult, DatabaseCatalog catalog, ScalarUdfViewDictionary scalarUdfMap)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog, scalarUdfMap);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog, ScalarUdfViewDictionary scalarUdfMap) =>
        new(sourcePath, catalog, scalarUdfMap);

    internal static IReadOnlyList<ScalarUdfFinding> Harvest(Rule rule) => rule.Findings;

    private static readonly BooleanComparisonType[] SeekableComparisons =
    [
        BooleanComparisonType.Equals,
        BooleanComparisonType.GreaterThan,
        BooleanComparisonType.GreaterThanOrEqualTo,
        BooleanComparisonType.LessThan,
        BooleanComparisonType.LessThanOrEqualTo,
    ];

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    private const int MaxInlinedReferencesPerStatement = 100;

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog, ScalarUdfViewDictionary scalarUdfMap) : IModuleRule
    {

        private readonly List<(int Start, int End, ScalarUdfContext Context)> _regions = [];

        private readonly List<(int Start, int End)> _rowSourceRegions = [];

        private readonly List<(int Start, int End)> _uncorrelatedFunctionArgumentRegions = [];

        private readonly HashSet<FunctionCall> _claimed = [];

        public List<ScalarUdfFinding> Findings { get; } = [];

        private readonly List<(int Start, int End)> _columnFreeConjunctRegions = [];

        private readonly List<(int Start, int End)> _indexSeekBoundRegions = [];

        private readonly List<(int Start, int End)> _conditionallyEvaluatedRegions = [];

        private readonly List<NamedTableReference> _namedReferences = [];

        private readonly List<InliningStatement> _inliningStatements = [];
        private readonly Dictionary<TableReference, ScalarUdfOrigin> _evaluatedReferences = [];

        private OptimizerEnvironment? _environment;

        private OptimizerEnvironment Optimizer => _environment ??= OptimizerEnvironment.From(catalog);

        private sealed record InliningStatement(int Start, int End, StatementOptimizerModel Model, bool ByHint, bool OverReferenceLimit)
        {
            public bool Disabled => ByHint || OverReferenceLimit;

            public bool Covers(int offset) => offset >= Start && offset < End;
        }

        private readonly List<(int Start, int End)> _statementOrderByRegions = [];

        private readonly List<(int Start, int End)> _multipleGroupingQueryRegions = [];

        public void OnEnterSelectStatementScope(SelectStatement node, ModuleWalker walker)
        {
            RecordInliningHints(node, node.OptimizerHints, walker);
            if (node.QueryExpression.OrderByClause is { } orderBy)
            {
                _statementOrderByRegions.Add((orderBy.StartOffset, orderBy.StartOffset + orderBy.FragmentLength));
            }
        }

        public void OnEnterInsertStatementScope(InsertStatement node, ModuleWalker walker) =>
            RecordInliningHints(node, node.OptimizerHints, walker);

        private void RecordInliningHints(TSqlFragment statement, IList<OptimizerHint> hints, ModuleWalker walker)
        {
            var model = Optimizer.ForStatement(statement, hints, walker.CurrentProcScope);
            var byHint = !model.IgnoresStatementPins
                && model.EffectiveHints.OfType<UseHintList>().SelectMany(list => list.Hints).Any(hint => DisablesInlining(hint.Value));
            var overLimit = InlineableReferenceCount(statement, model) > MaxInlinedReferencesPerStatement;
            _inliningStatements.Add(new InliningStatement(statement.StartOffset, statement.StartOffset + statement.FragmentLength, model, byHint, overLimit));
        }

        private int InlineableReferenceCount(TSqlFragment statement, StatementOptimizerModel model)
        {
            var counter = new InlineableReferenceCounter(this, model);
            statement.Accept(counter);
            return counter.Count;
        }

        private bool IsInlineableReference(FunctionCall node, StatementOptimizerModel model)
        {
            if (node.CallTarget is not MultiPartIdentifierCallTarget)
            {
                return false;
            }

            var rawQualifiedName = SchemaObjectNameHelper.QualifyFunctionCall(node);
            var qualifiedName = catalog.ResolveSynonymName(rawQualifiedName);
            if (!string.Equals(rawQualifiedName, qualifiedName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return catalog.TryGetScalarUdfInfo(qualifiedName, out var info)
                && info is not null
                && ScalarUdfInlineabilityClassifier.Classify(info, model.PreOptimizerLevel, catalog.IsScopedConfigurationDisabled("TSQL_SCALAR_UDF_INLINING")).Inlineability == ScalarUdfInlineability.Inlineable;
        }

        private sealed class InlineableReferenceCounter(Rule owner, StatementOptimizerModel model) : TSqlFragmentVisitor
        {
            public int Count { get; private set; }

            public override void ExplicitVisit(FunctionCall node)
            {
                if (owner.IsInlineableReference(node, model))
                {
                    Count++;
                }

                base.ExplicitVisit(node);
            }
        }

        private static bool DisablesInlining(string hint) =>
            string.Equals(hint, "DISABLE_TSQL_SCALAR_UDF_INLINING", StringComparison.OrdinalIgnoreCase);

        public void OnEnterNamedTableReference(NamedTableReference node, ModuleWalker walker) => _namedReferences.Add(node);

        public void OnEnterWhereClause(WhereClause node, ModuleWalker walker)
        {
            RecordRegion(node.SearchCondition, ScalarUdfContext.Where);
            RecordColumnFreeConjuncts(node.SearchCondition);
            RecordIndexSeekBounds(node.SearchCondition, walker);
        }

        private void RecordIndexSeekBounds(BooleanExpression? condition, ModuleWalker walker)
        {
            var scopeChain = walker.CurrentScopeChain();
            foreach (var comparison in PredicateTreeWalker.FlattenAnd(condition).OfType<BooleanComparisonExpression>())
            {
                if (!SeekableComparisons.Contains(comparison.ComparisonType))
                {
                    continue;
                }

                var isEquality = comparison.ComparisonType == BooleanComparisonType.Equals;
                var bound = IndexSeekBound(comparison.FirstExpression, comparison.SecondExpression, isEquality, scopeChain, walker)
                    ?? IndexSeekBound(comparison.SecondExpression, comparison.FirstExpression, isEquality, scopeChain, walker);
                if (bound is not null)
                {
                    _indexSeekBoundRegions.Add((bound.StartOffset, bound.StartOffset + bound.FragmentLength));
                }
            }
        }

        private FunctionCall? IndexSeekBound(ScalarExpression keySide, ScalarExpression boundSide, bool isEquality, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (keySide is not ColumnReferenceExpression columnRef || boundSide is not FunctionCall call)
            {
                return null;
            }

            var columnCollector = new ColumnAliasHelpers.RawColumnReferenceCollector();
            call.Accept(columnCollector);
            if (columnCollector.References.Count > 0 || walker.ResolveCatalogColumn(columnRef, scopeChain) is not { } resolved)
            {
                return null;
            }

            var table = catalog.Find(resolved.TableQualifiedName, walker.CurrentProcScope);
            var leadsUsableIndex = table is { Kind: CatalogTableKind.Table }
                && table.Indexes.Any(ix =>
                    (isEquality || !ix.IsClustered && !ix.IsUnique)
                    && SeekPrefixWalker.Seeks(ix, resolved.Column.Name, catalog.IdentifierComparer))
                && TableHintMap.Of(_namedReferences, []).SeekReachable(table, resolved.Column.Name, catalog.IdentifierComparer);
            if (!leadsUsableIndex)
            {
                return null;
            }

            var typeContext = new ScalarExpressionResolver.ScalarTypeContext(Ledger: null, catalog.TypeAliases, catalog);
            var boundType = ScalarExpressionResolver.ResolveScalarType(call, scopeChain, sourcePath, typeContext);
            return boundType is not null && boundType.Category == resolved.Column.Type?.Category ? call : null;
        }

        public void OnEnterHavingClause(HavingClause node, ModuleWalker walker) => RecordRegion(node.SearchCondition, ScalarUdfContext.Having);

        public void OnEnterJoinSearchCondition(QualifiedJoin node, ModuleWalker walker)
        {
            RecordRegion(node.SearchCondition, ScalarUdfContext.JoinOn);
            RecordColumnFreeConjuncts(node.SearchCondition);
        }

        public void OnEnterMergeSearchCondition(MergeSpecification node, ModuleWalker walker) => RecordRegion(node.SearchCondition, ScalarUdfContext.MergeOn);

        public void OnEnterSelectScalarExpression(SelectScalarExpression node, ModuleWalker walker) => RecordRegion(node.Expression, ScalarUdfContext.SelectList);

        public void OnEnterOrderByClause(OrderByClause node, ModuleWalker walker) => RecordRegion(node, ScalarUdfContext.OrderBy);

        public void OnEnterGroupByClause(GroupByClause node, ModuleWalker walker) => RecordRegion(node, ScalarUdfContext.GroupBy);

        public void OnEnterAssignmentSetClause(AssignmentSetClause node, ModuleWalker walker) =>
            RecordRegion(node.NewValue, node.Variable is not null ? ScalarUdfContext.VariableAssignment : ScalarUdfContext.SetAssignment);

        public void OnEnterSelectSetVariable(SelectSetVariable node, ModuleWalker walker) => RecordRegion(node.Expression, ScalarUdfContext.VariableAssignment);

        public void OnEnterSetVariableStatement(SetVariableStatement node, ModuleWalker walker) => RecordRegion(node.Expression, ScalarUdfContext.VariableAssignment);

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (node.FromClause is not null)
            {
                RecordRowSource(node);
            }

            if (node.GroupByClause?.GroupingSpecifications.Any(g =>
                g is GroupingSetsGroupingSpecification or RollupGroupingSpecification or CubeGroupingSpecification) == true)
            {
                _multipleGroupingQueryRegions.Add((node.StartOffset, node.StartOffset + node.FragmentLength));
            }
        }

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            RecordInliningHints(node, node.OptimizerHints, walker);
            RecordRowSource(node.UpdateSpecification);
        }

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            RecordInliningHints(node, node.OptimizerHints, walker);
            RecordRowSource(node.DeleteSpecification);
        }

        public void OnEnterMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            RecordInliningHints(node, node.OptimizerHints, walker);
            RecordRowSource(node.MergeSpecification);
        }

        public void OnEnterTSqlBatch(TSqlBatch node, ModuleWalker walker)
        {
            foreach (var (reference, origin) in scalarUdfMap.EvaluatedReferences(node))
            {
                _evaluatedReferences[reference] = origin;
            }

            var collector = new Batch8UdfCallSiteCollector(this);
            node.Accept(collector);
        }

        private readonly List<(int Start, int End)> _statementWithQueryRegions = [];
        private readonly List<(int Start, int End)> _viewOrItvfWithSystemAccessRegions = [];

        private sealed class Batch8UdfCallSiteCollector(Rule owner) : TSqlFragmentVisitor
        {
            public override void ExplicitVisit(IfStatement node)
            {
                CheckQuerySpan(node.Predicate);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(ReturnStatement node)
            {
                CheckQuerySpan(node.Expression);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(SetVariableStatement node)
            {
                CheckQuerySpan(node.Expression);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(CreateViewStatement node) => RecordViewIfSystemAccess(node.SelectStatement);
            public override void ExplicitVisit(AlterViewStatement node) => RecordViewIfSystemAccess(node.SelectStatement);
            public override void ExplicitVisit(CreateOrAlterViewStatement node) => RecordViewIfSystemAccess(node.SelectStatement);

            public override void ExplicitVisit(CreateFunctionStatement node) => RecordItvfIfSystemAccess(node);
            public override void ExplicitVisit(AlterFunctionStatement node) => RecordItvfIfSystemAccess(node);
            public override void ExplicitVisit(CreateOrAlterFunctionStatement node) => RecordItvfIfSystemAccess(node);

            private void CheckQuerySpan(TSqlFragment? expr)
            {
                if (expr is null)
                {
                    return;
                }

                var subCollector = new SubqueryDetector();
                expr.Accept(subCollector);
                if (subCollector.Found)
                {
                    owner._statementWithQueryRegions.Add((expr.StartOffset, expr.StartOffset + expr.FragmentLength));
                }
            }

            private void RecordViewIfSystemAccess(TSqlFragment? body)
            {
                if (body is null)
                {
                    return;
                }

                var sysDetector = new SysTableDetector();
                body.Accept(sysDetector);
                if (sysDetector.Found)
                {
                    owner._viewOrItvfWithSystemAccessRegions.Add((body.StartOffset, body.StartOffset + body.FragmentLength));
                }
            }

            private void RecordItvfIfSystemAccess(FunctionStatementBody fn)
            {
                if (fn.ReturnType is SelectFunctionReturnType { SelectStatement: { } sel })
                {
                    RecordViewIfSystemAccess(sel);
                }
            }

            private sealed class SubqueryDetector : TSqlFragmentVisitor
            {
                public bool Found { get; private set; }
                public override void ExplicitVisit(ScalarSubquery node) => Found = true;
            }

            private sealed class SysTableDetector : TSqlFragmentVisitor
            {
                public bool Found { get; private set; }

                public override void ExplicitVisit(NamedTableReference node)
                {
                    if (string.Equals(node.SchemaObject.SchemaIdentifier?.Value, "sys", StringComparison.OrdinalIgnoreCase))
                    {
                        Found = true;
                    }

                    base.ExplicitVisit(node);
                }
            }
        }

        public void OnEnterFromClause(FromClause node, ModuleWalker walker)
        {
            foreach (var tableReference in node.TableReferences)
            {
                Flatten(tableReference, isApplied: false);
            }
        }

        public void OnEnterFunctionCall(FunctionCall node, ModuleWalker walker)
        {
            if (_claimed.Contains(node))
            {
                return;
            }

            if (node.CallTarget is MultiPartIdentifierCallTarget)
            {
                var qualifiedName = catalog.ResolveSynonymName(SchemaObjectNameHelper.QualifyFunctionCall(node));
                if (catalog.TryGetScalarUdfInfo(qualifiedName, out var info) && info is not null && Emit(node, qualifiedName, info, walker))
                {
                    ClaimNestedFunctionCalls(node);
                }
            }
        }

        private void RecordRegion(TSqlFragment? region, ScalarUdfContext context)
        {
            if (region is not null)
            {
                _regions.Add((region.StartOffset, region.StartOffset + region.FragmentLength, context));
                var collector = new ConditionalExpressionCollector();
                region.Accept(collector);
                _conditionallyEvaluatedRegions.AddRange(collector.Spans);
            }
        }

        private void RecordRowSource(TSqlFragment fragment) =>
            _rowSourceRegions.Add((fragment.StartOffset, fragment.StartOffset + fragment.FragmentLength));

        private void RecordColumnFreeConjuncts(BooleanExpression? condition)
        {
            foreach (var conjunct in PredicateTreeWalker.FlattenAnd(condition))
            {
                var collector = new ColumnAliasHelpers.RawColumnReferenceCollector();
                conjunct.Accept(collector);
                if (collector.References.Count == 0)
                {
                    _columnFreeConjunctRegions.Add((conjunct.StartOffset, conjunct.StartOffset + conjunct.FragmentLength));
                }
            }
        }

        private bool IsEvaluatedPerRow(FunctionCall node) =>
            Contains(_rowSourceRegions, node)
            && !Contains(_uncorrelatedFunctionArgumentRegions, node)
            && !Contains(_columnFreeConjunctRegions, node)
            && !Contains(_indexSeekBoundRegions, node);

        private bool IsFoldedToOneEvaluation(FunctionCall node, ScalarUdfInfo info, ScalarUdfContext context) =>
            info.IsSchemaBound == true
            && !ScalarUdfClassifier.CannotBeFoldedToOneEvaluation(info)
            && !Contains(_conditionallyEvaluatedRegions, node)
            && node.Parameters.All(parameter => IsStatementConstant(parameter, allowVariables: context != ScalarUdfContext.VariableAssignment));

        private static bool IsStatementConstant(ScalarExpression expression, bool allowVariables) => expression switch
        {
            Literal or GlobalVariableExpression => true,
            VariableReference => allowVariables,
            ParenthesisExpression parenthesis => IsStatementConstant(parenthesis.Expression, allowVariables),
            UnaryExpression unary => IsStatementConstant(unary.Expression, allowVariables),
            BinaryExpression binary => IsStatementConstant(binary.FirstExpression, allowVariables) && IsStatementConstant(binary.SecondExpression, allowVariables),
            _ => false,
        };

        private static bool Contains(List<(int Start, int End)> regions, FunctionCall node) =>
            regions.Exists(region => node.StartOffset >= region.Start && node.StartOffset < region.End);

        private void Flatten(TableReference tableReference, bool isApplied)
        {
            switch (tableReference)
            {
                case UnqualifiedJoin { UnqualifiedJoinType: UnqualifiedJoinType.CrossApply or UnqualifiedJoinType.OuterApply } apply:
                    Flatten(apply.FirstTableReference, isApplied);
                    Flatten(apply.SecondTableReference, isApplied: true);
                    break;

                case JoinTableReference join:
                    Flatten(join.FirstTableReference, isApplied);
                    Flatten(join.SecondTableReference, isApplied);
                    break;

                case JoinParenthesisTableReference parenthesis:
                    Flatten(parenthesis.Join, isApplied);
                    break;

                case SchemaObjectFunctionTableReference function:
                    if (!isApplied)
                    {
                        foreach (var parameter in function.Parameters)
                        {
                            _uncorrelatedFunctionArgumentRegions.Add((parameter.StartOffset, parameter.StartOffset + parameter.FragmentLength));
                        }
                    }

                    var functionQualifiedName = catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(function.SchemaObject));
                    TryEmitNested(function, functionQualifiedName);
                    break;

                case NamedTableReference named:
                    var namedQualifiedName = catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(named.SchemaObject));
                    TryEmitNested(named, namedQualifiedName);
                    break;
            }

        }

        private void TryEmitNested(TableReference reference, string qualifiedName)
        {
            if (!_evaluatedReferences.TryGetValue(reference, out var origin) || origin.IsInlined)
            {
                return;
            }

            Findings.Add(new ScalarUdfFinding(
                ScalarUdfFindingKind.NestedUnderViewOrTvf,
                FunctionQualifiedName: origin.FunctionQualifiedName,
                ReferencedObjectQualifiedName: qualifiedName,
                UdfKind: origin.UdfKind,
                Inlineability: ScalarUdfInlineability.Unknown,
                InlineabilityBlocker: null,
                IsSchemaBound: null,
                ConstantArgumentsNotFolded: false,
                ClrDataAccess: null,
                Context: origin.OriginContext,
                SchemaDependencyKind: null,
                SourcePath: sourcePath,
                Line: reference.StartLine,
                Column: reference.StartColumn,
                Depth: origin.Depth,
                OriginSourcePath: origin.OriginSourcePath,
                OriginLine: origin.OriginLine,
                ReferenceFragmentText: FragmentTextRenderer.Render(reference)));
        }

        private bool HasHierarchyIdArgument(IList<ScalarExpression> parameters, ModuleWalker walker)
        {
            var chain = walker.CurrentScopeChain();
            var context = new ScalarExpressionResolver.ScalarTypeContext(null, catalog.TypeAliases, catalog);
            return parameters.Any(p => ScalarExpressionResolver.ResolveScalarType(p, chain, sourcePath, context)?.Category == TypeInference.SqlTypeCategory.HierarchyId);
        }

        private static bool ContainsAggregateWindowOrSubqueryArgument(IList<ScalarExpression> parameters)
        {
            if (parameters.Count == 0)
            {
                return false;
            }

            var detector = new NonInlinableArgumentDetector();
            foreach (var parameter in parameters)
            {
                parameter.Accept(detector);
                if (detector.Found)
                {
                    return true;
                }
            }

            return false;
        }

        private sealed class NonInlinableArgumentDetector : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void Visit(ScalarSubquery node) => Found = true;

            public override void Visit(OverClause node) => Found = true;

            public override void Visit(FunctionCall node)
            {
                if (node.CallTarget is null && node.FunctionName?.Value is { } name && AggregateFunctions.Names.Contains(name))
                {
                    Found = true;
                }
            }
        }

        private bool Emit(FunctionCall node, string qualifiedName, ScalarUdfInfo info, ModuleWalker walker)
        {
            var context = ResolveContext(node);
            var kind = ScalarUdfClassifier.ClassifyInvocationKind(context);
            if (!IsEvaluatedPerRow(node) || IsFoldedToOneEvaluation(node, info, context))
            {
                return false;
            }

            var enclosing = _inliningStatements.FindAll(r => r.Covers(node.StartOffset));
            var model = enclosing.OrderBy(r => r.End - r.Start).FirstOrDefault()?.Model ?? Optimizer.ForStatement([]);
            var (inlineability, blocker) = ScalarUdfInlineabilityClassifier.Classify(info, model.PreOptimizerLevel, catalog.IsScopedConfigurationDisabled("TSQL_SCALAR_UDF_INLINING"));
            if (inlineability == ScalarUdfInlineability.Inlineable && !enclosing.Exists(r => r.Disabled))
            {
                if (!string.Equals(SchemaObjectNameHelper.QualifyFunctionCall(node), qualifiedName, StringComparison.OrdinalIgnoreCase))
                {
                    (inlineability, blocker) = (ScalarUdfInlineability.NotInlineable, "a scalar UDF called through a synonym is not inlined");
                }
                else if (context == ScalarUdfContext.GroupBy)
                {
                    (inlineability, blocker) = (ScalarUdfInlineability.NotInlineable, "a scalar UDF call in GROUP BY is not inlined");
                }
                else if (_statementOrderByRegions.Exists(region => node.StartOffset >= region.Start && node.StartOffset < region.End))
                {
                    (inlineability, blocker) = (ScalarUdfInlineability.NotInlineable, "a scalar UDF call in the query's ORDER BY is not inlined");
                }
                else if (_multipleGroupingQueryRegions.Exists(region => node.StartOffset >= region.Start && node.StartOffset < region.End))
                {
                    (inlineability, blocker) = (ScalarUdfInlineability.NotInlineable, "a scalar UDF call in a GROUPING SETS, ROLLUP, or CUBE query is not inlined");
                }
                else if (ContainsAggregateWindowOrSubqueryArgument(node.Parameters))
                {
                    (inlineability, blocker) = (ScalarUdfInlineability.NotInlineable, "a scalar UDF call with an aggregate, window, or subquery argument is not inlined");
                }
                else if (HasHierarchyIdArgument(node.Parameters, walker))
                {
                    (inlineability, blocker) = (ScalarUdfInlineability.NotInlineable, "a scalar UDF call with a hierarchyid argument is not inlined");
                }
                else if (info.HasCrossDbMetadataBuiltin && node.CallTarget is MultiPartIdentifierCallTarget { MultiPartIdentifier.Identifiers.Count: >= 2 })
                {
                    (inlineability, blocker) = (ScalarUdfInlineability.NotInlineable, "a cross-database scalar UDF calling metadata built-ins is not inlined");
                }
                else if (_statementWithQueryRegions.Exists(region => node.StartOffset >= region.Start && node.StartOffset < region.End))
                {
                    (inlineability, blocker) = (ScalarUdfInlineability.NotInlineable, "a scalar UDF call inside a conditional, RETURN, or variable assignment subquery is not inlined");
                }
                else if (_viewOrItvfWithSystemAccessRegions.Exists(region => node.StartOffset >= region.Start && node.StartOffset < region.End))
                {
                    (inlineability, blocker) = (ScalarUdfInlineability.NotInlineable, "a scalar UDF call inside a view or inline TVF that accesses system objects is not inlined");
                }
                else
                {
                    return false;
                }
            }

            if (inlineability != ScalarUdfInlineability.NotInlineable && enclosing.Exists(r => r.ByHint))
            {
                (inlineability, blocker) = (ScalarUdfInlineability.NotInlineable, "scalar UDF inlining is switched off by a statement hint");
            }
            else if (inlineability != ScalarUdfInlineability.NotInlineable && enclosing.Exists(r => r.OverReferenceLimit))
            {
                (inlineability, blocker) = (ScalarUdfInlineability.NotInlineable, "statement exceeds the scalar UDF inlining reference limit");
            }

            var hintsUncertain = !model.HintsCertain;
            if (hintsUncertain)
            {
                blocker = (blocker is null ? string.Empty : blocker + "; ") + "a plan guide or Query Store hint that this scan cannot match to the statement may change the compatibility level it is optimized at";
            }

            var constantArgumentsNotFolded = info.IsSchemaBound == false && node.Parameters.Count > 0 && node.Parameters.All(p => p is Literal);

            Findings.Add(new ScalarUdfFinding(
                kind,
                FunctionQualifiedName: qualifiedName,
                ReferencedObjectQualifiedName: qualifiedName,
                UdfKind: info.Kind,
                Inlineability: inlineability,
                InlineabilityBlocker: blocker,
                IsSchemaBound: info.IsSchemaBound,
                ConstantArgumentsNotFolded: constantArgumentsNotFolded,
                ClrDataAccess: info.ClrDataAccess,
                Context: context,
                SchemaDependencyKind: null,
                SourcePath: sourcePath,
                Line: node.StartLine,
                Column: node.StartColumn,
                ReferenceFragmentText: FragmentTextRenderer.Render(node),
                Confidence: hintsUncertain ? FindingConfidence.Low : FindingConfidence.High));
            return true;
        }

        private ScalarUdfContext ResolveContext(FunctionCall node) =>
            ScalarUdfContextRegions.Resolve(_regions, node);

        private void ClaimNestedFunctionCalls(FunctionCall node)
        {
            var visitor = new NestedFunctionCallCollector();
            foreach (var parameter in node.Parameters)
            {
                parameter.Accept(visitor);
            }

            foreach (var nested in visitor.Found)
            {
                _claimed.Add(nested);
            }
        }

        private sealed class ConditionalExpressionCollector : TSqlFragmentVisitor
        {
            public List<(int Start, int End)> Spans { get; } = [];

            public override void ExplicitVisit(SearchedCaseExpression node) => Record(node);

            public override void ExplicitVisit(SimpleCaseExpression node) => Record(node);

            public override void ExplicitVisit(IIfCall node) => Record(node);

            public override void ExplicitVisit(CoalesceExpression node) => Record(node);

            public override void ExplicitVisit(NullIfExpression node) => Record(node);

            private void Record(TSqlFragment node) => Spans.Add((node.StartOffset, node.StartOffset + node.FragmentLength));
        }

        private sealed class NestedFunctionCallCollector : TSqlFragmentVisitor
        {
            public List<FunctionCall> Found { get; } = [];

            public override void ExplicitVisit(FunctionCall node)
            {
                Found.Add(node);
                base.ExplicitVisit(node);
            }
        }
    }
}
