using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Diagnostics;
using SilentScan.Core.Lineage;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates.Normalization;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static partial class NonSargablePredicateScanner
{
    public static IReadOnlyList<SargabilityFinding> Scan(SqlParseResult parseResult) =>
        Scan(parseResult, new DatabaseCatalog(), new LineageCatalog(new Dictionary<string, ResolvedRelation>(), new HashSet<string>(StringComparer.OrdinalIgnoreCase), new SkipLedger()));

    public static IReadOnlyList<SargabilityFinding> Scan(
        SqlParseResult parseResult, DatabaseCatalog catalog, LineageCatalog lineage, DynamicSqlScope? enclosingScope = null, SkipLedger? ledger = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? callerScopeByCalleeScope = null) =>
        ScanFull(parseResult, catalog, lineage, enclosingScope, ledger, callerScopeByCalleeScope).Findings;

    public static (IReadOnlyList<SargabilityFinding> Findings, IReadOnlyList<TemporalBoundaryPrecisionFinding> TemporalBoundaryFindings) ScanFull(
        SqlParseResult parseResult, DatabaseCatalog catalog, LineageCatalog lineage, DynamicSqlScope? enclosingScope = null, SkipLedger? ledger = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? callerScopeByCalleeScope = null)
    {
        var rule = new Rule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(
            parseResult.SourcePath, catalog, lineage.AllRelations, rules: [rule],
            callerContext: new ModuleWalkerCallerContext(ledger, enclosingScope?.ProcScope, callerScopeByCalleeScope));

        if (enclosingScope?.TriggerTarget is { } target)
        {
            walker.PushCteRelations(walker.BuildTriggerPseudoTableRelations(target, parseResult.Fragment));
        }

        rule.Prepare(parseResult.Fragment);
        parseResult.Fragment.Accept(walker);
        return (rule.Findings, rule.TemporalBoundaryFindings);
    }

    internal static bool CoversComparisonSide(ScalarExpression expression) => Rule.CoversSide(expression);

    private sealed partial class Rule(string sourcePath, DatabaseCatalog catalogSource) : VariableTrackingModuleRule(catalogSource), IModuleRule
    {
        private readonly DatabaseCatalog catalog = catalogSource;

        public List<SargabilityFinding> Findings { get; } = [];

        public List<TemporalBoundaryPrecisionFinding> TemporalBoundaryFindings { get; } = [];

        private IReadOnlyList<BooleanExpression> _companions = [];

        private HashSet<(string Table, string Column)> _seekable = [];

        private HashSet<(string Table, string Column)> _equalityBound = [];

        private ScalarExpression? _otherSide;

        private BooleanComparisonType? _currentComparisonType;

        private HashSet<BooleanExpression> _filteringLeaves = [];

        private IReadOnlyList<BooleanExpression> _conjuncts = [];

        private HashSet<TSqlFragment> _negatedLeaves = [];

        private bool _leafBlocksComputedColumnRewrite;
        private bool _conditionPrecedesNullExtension;
        private bool _jsonIndexBlocked;
        private HashSet<TSqlFragment> _leavesJsonIndexesCannotServe = [];

        private Dictionary<TSqlFragment, IReadOnlyList<TableHintsOptimizerHint>> _optionHintsByScope = [];

        private TableHintMap _hintMap = TableHintMap.Build(new TSqlScript(), []);

        public void Prepare(TSqlFragment root)
        {
            var collector = new OptionHintCollector();
            root.Accept(collector);
            _optionHintsByScope = collector.ByScope;
            _recompileScopes = collector.RecompileScopes;
            _adHocSelects = root is TSqlScript script
                ? [.. script.Batches.SelectMany(batch => batch.Statements).OfType<SelectStatement>()]
                : [];
        }

        private void EnterScanScope(TSqlFragment node) =>
            _hintMap = TableHintMap.Build(node, _optionHintsByScope.GetValueOrDefault(node) ?? []);

        private enum OtherSideKind
        {
            ColumnFree,
            SameRow,
            BareIndexedKeyElsewhere,
            Other,
        }

        private readonly Stack<bool> _contradictorySelects = new();

        private HashSet<TSqlFragment> _adHocSelects = [];

        private SelectStatement? _adHocSelect;

        public void OnEnterSelectStatementScope(SelectStatement node, ModuleWalker walker)
        {
            _adHocSelect = _adHocSelects.Contains(node) ? node : null;
            var bound = SqlAlgebrizer.Bind(node, catalog);
            bound.ColRefs.VariableTypes = VariableTypes;
            _contradictorySelects.Push(
                bound.Root is not RelUnmodeled
                && QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog, walker.LiteralBindingOf(node), bound.QueryHints) is RelConstTableGet { RowCount: 0 });
        }

        public void OnLeaveSelectStatementScope(SelectStatement node, ModuleWalker walker)
        {
            _adHocSelect = null;
            if (_contradictorySelects.Count > 0)
            {
                _contradictorySelects.Pop();
            }
        }

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (_contradictorySelects.Count > 0 && _contradictorySelects.Peek())
            {
                walker.Ledger?.Record(AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, ModuleWalker.NormalizationEliminatedConstructKind, ModuleWalker.NormalizationEliminatedLedgerReason);
                return;
            }

            EnterScanScope(node);
            var where = node.WhereClause?.SearchCondition;
            var unextended = ConditionsBelowEveryNullExtension(node.FromClause);
            var innerOnConditions = (node.FromClause?.TableReferences ?? [])
                .SelectMany(PredicateTreeWalker.FlattenJoinNodes)
                .Where(j => j.QualifiedJoinType == QualifiedJoinType.Inner && j.SearchCondition is not null)
                .Select(j => j.SearchCondition!)
                .ToList();
            List<BooleanExpression> shared = [.. innerOnConditions];
            if (where is not null)
            {
                shared.Add(where);
            }

            List<BooleanExpression> every = [];
            ModuleWalker.InspectAllPredicateLocations(node, scopeChain, (condition, _) => every.Add(condition));
            BeginPartitionStatement(node, every, shared);
            InspectNearestNeighbor(node, scopeChain, walker);
            ModuleWalker.InspectAllPredicateLocations(node, scopeChain, (condition, chain) =>
            {
                _companions = shared.Contains(condition) ? shared : [];
                _conditionPrecedesNullExtension = unextended.Contains(condition);
                InspectCondition(condition, chain, walker);
                _conditionPrecedesNullExtension = false;
                _companions = [];
            });
            CompletePartitionStatement();
        }

        private static HashSet<BooleanExpression> ConditionsBelowEveryNullExtension(FromClause? from) =>
        [
            .. (from?.TableReferences ?? [])
                .SelectMany(PredicateTreeWalker.FlattenJoinNodes)
                .Where(join => join.SearchCondition is not null && !SuppliesNulls(join.FirstTableReference) && !SuppliesNulls(join.SecondTableReference))
                .Select(join => join.SearchCondition!),
        ];

        private static bool SuppliesNulls(TableReference reference) => reference switch
        {
            QualifiedJoin join => join.QualifiedJoinType != QualifiedJoinType.Inner
                || SuppliesNulls(join.FirstTableReference) || SuppliesNulls(join.SecondTableReference),
            UnqualifiedJoin join => join.UnqualifiedJoinType == UnqualifiedJoinType.OuterApply
                || SuppliesNulls(join.FirstTableReference) || SuppliesNulls(join.SecondTableReference),
            JoinParenthesisTableReference parenthesis => SuppliesNulls(parenthesis.Join),
            _ => false,
        };

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            EnterScanScope(node);
            List<BooleanExpression> every = [];
            ModuleWalker.InspectAllPredicateLocations(node, scopeChain, (condition, _) => every.Add(condition));
            BeginPartitionStatement(node, every, node.UpdateSpecification.WhereClause?.SearchCondition is { } where ? [where] : []);
            ModuleWalker.InspectAllPredicateLocations(node, scopeChain, (condition, chain) => InspectCondition(condition, chain, walker));
            CompletePartitionStatement();
        }

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            EnterScanScope(node);
            List<BooleanExpression> every = [];
            ModuleWalker.InspectAllPredicateLocations(node, scopeChain, (condition, _) => every.Add(condition));
            BeginPartitionStatement(node, every, node.DeleteSpecification.WhereClause?.SearchCondition is { } where ? [where] : []);
            ModuleWalker.InspectAllPredicateLocations(node, scopeChain, (condition, chain) => InspectCondition(condition, chain, walker));
            CompletePartitionStatement();
        }

        public void OnEnterMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            EnterScanScope(node);
            _conjuncts = [];
            _seekable = [];
            _equalityBound = [];
            _filteringLeaves = [];
            var collector = new PredicateLeafCollector();
            node.Accept(collector);
            _negatedLeaves = collector.NegatedLeaves;
            foreach (var leaf in collector.Leaves)
            {
                InspectLeaf(leaf, scopeChain, dead: false, walker);
            }
        }

        private (HashSet<(string Table, string Column)> Seekable, HashSet<(string Table, string Column)> EqualityBound) CollectBareSeekableColumns(IEnumerable<BooleanExpression> conditions, ScopeChain scopeChain)
        {
            HashSet<(string Table, string Column)> result = [];
            HashSet<(string Table, string Column)> equalityBound = [];
            foreach (var conjunct in conditions.SelectMany(PredicateTreeWalker.FlattenAnd))
            {
                IEnumerable<ColumnProvenance.BaseColumn> columns = conjunct switch
                {
                    BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals or BooleanComparisonType.LessThan or BooleanComparisonType.GreaterThan or BooleanComparisonType.LessThanOrEqualTo or BooleanComparisonType.GreaterThanOrEqualTo or BooleanComparisonType.IsNotDistinctFrom } comparison
                        => BaseColumnResolver.ResolveAgainstColumnFreeSide(comparison, sourcePath, scopeChain, catalog),
                    DistinctPredicate { IsNot: true } distinct
                        => BaseColumnResolver.ResolveAgainstColumnFreeSide(distinct.FirstExpression, distinct.SecondExpression, sourcePath, scopeChain, catalog),
                    BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between } between
                        when IsColumnFree(between.SecondExpression) && IsColumnFree(between.ThirdExpression)
                            && BaseColumnResolver.ResolveBaseColumn(between.FirstExpression, sourcePath, scopeChain, catalog) is { } resolved
                        => [resolved],
                    _ => [],
                };

                var isEquality = conjunct is BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals or BooleanComparisonType.IsNotDistinctFrom }
                    or DistinctPredicate { IsNot: true };
                foreach (var column in columns)
                {
                    result.Add((column.TableQualifiedName, column.ColumnName));
                    if (isEquality)
                    {
                        equalityBound.Add((column.TableQualifiedName, column.ColumnName));
                    }
                }
            }

            return (result, equalityBound);
        }

        private static bool IsColumnFree(ScalarExpression expression)
        {
            var collector = new ColumnAliasHelpers.RawColumnReferenceCollector();
            expression.Accept(collector);
            return collector.References.Count == 0;
        }

        private bool IsResidualBesideBareSeek(ColumnReferenceExpression columnRef, ScopeChain scopeChain)
        {
            if (_seekable.Count == 0 || scopeChain.Count == 0)
            {
                return false;
            }

            if (BaseColumnResolver.ResolveBaseColumn(columnRef, sourcePath, scopeChain, catalog) is not { } baseColumn)
            {
                return false;
            }

            var table = catalog.Find(baseColumn.TableQualifiedName);
            return table is not null
                && ((_seekable.Contains((baseColumn.TableQualifiedName, baseColumn.ColumnName))
                        && table.IsIndexedColumn(baseColumn.ColumnName, catalog.IdentifierComparer))
                    || HasFullUniqueKeyEquality(table)
                    || HasEqualityLeadingAnIndex(table));
        }

        private bool HasEqualityLeadingAnIndex(CatalogTable table) =>
            table.Indexes.Any(i => SeekPrefixWalker.Seeks(
                i, k => _equalityBound.Contains((table.QualifiedName, k)) && table.FindColumn(k, catalog.IdentifierComparer)?.Type?.Category != SqlTypeCategory.Bit));

        private bool HasFullUniqueKeyEquality(CatalogTable table) =>
            table.Indexes.Any(i => i.IsUnique && SeekPrefixWalker.SeeksEveryKey(i, k => _equalityBound.Contains((table.QualifiedName, k))));

        private FindingConfidence ConfidenceFor(ColumnReferenceExpression columnRef, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (scopeChain.Count == 0
                || ScalarExpressionResolver.ResolveColumnReference(columnRef, scopeChain, sourcePath, walker.Ledger, catalog) is not ColumnProvenance.BaseColumn baseColumn
                || catalog.Find(baseColumn.TableQualifiedName, walker.CurrentProcScope) is not { } table)
            {
                return FindingConfidence.Medium;
            }

            if (!table.IsIndexedColumn(baseColumn.ColumnName, catalog.IdentifierComparer))
            {
                return FindingConfidence.Medium;
            }

            var otherDrivenAccess = _seekable.Any(s => catalog.IdentifierComparer.Equals(s.Table, baseColumn.TableQualifiedName)
                && !catalog.IdentifierComparer.Equals(s.Column, baseColumn.ColumnName)
                && table.IsIndexedColumn(s.Column, catalog.IdentifierComparer));
            if (otherDrivenAccess)
            {
                return FindingConfidence.Medium;
            }

            return ClassifyOtherSide(columnRef, scopeChain, walker) == OtherSideKind.ColumnFree
                ? FindingConfidence.High
                : FindingConfidence.Medium;
        }

        private bool IsSuppressedByOtherSide(ColumnReferenceExpression columnRef, ScopeChain scopeChain, ModuleWalker walker) =>
            ClassifyOtherSide(columnRef, scopeChain, walker) is OtherSideKind.SameRow or OtherSideKind.BareIndexedKeyElsewhere;

        private OtherSideKind ClassifyOtherSide(ColumnReferenceExpression wrapped, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (_otherSide is null)
            {
                return OtherSideKind.ColumnFree;
            }

            var other = UnwrapParentheses(_otherSide);
            var collector = new ColumnAliasHelpers.RawColumnReferenceCollector();
            other.Accept(collector);
            if (collector.References.Count == 0)
            {
                return OtherSideKind.ColumnFree;
            }

            var wrappedTable = ResolveIndexInfo(wrapped, scopeChain, walker).TableQualifiedName;
            var allSameRow = collector.References.All(r => IsSameRelation(wrapped, wrappedTable, r, scopeChain, walker));
            if (allSameRow)
            {
                return OtherSideKind.SameRow;
            }

            if (other is ColumnReferenceExpression bare
                && ResolveIndexInfo(bare, scopeChain, walker) is { TableQualifiedName: { } otherTable, Indexed: true }
                && !IsSameRelation(wrapped, wrappedTable, bare, scopeChain, walker)
                && catalog.Find(otherTable, walker.CurrentProcScope) is not null)
            {
                return OtherSideKind.BareIndexedKeyElsewhere;
            }

            return OtherSideKind.Other;
        }

        private bool IsSameRelation(ColumnReferenceExpression wrapped, string? wrappedTable, ColumnReferenceExpression other, ScopeChain scopeChain, ModuleWalker walker)
        {
            var wrappedQualifier = QualifierOf(wrapped);
            var otherQualifier = QualifierOf(other);
            if (wrappedQualifier is not null && otherQualifier is not null)
            {
                return catalog.IdentifierComparer.Equals(wrappedQualifier, otherQualifier);
            }

            if (wrappedQualifier is null && otherQualifier is null)
            {
                var otherTable = ResolveIndexInfo(other, scopeChain, walker).TableQualifiedName;
                return wrappedTable is not null && otherTable is not null && catalog.IdentifierComparer.Equals(wrappedTable, otherTable);
            }

            return false;
        }

        private static string? QualifierOf(ColumnReferenceExpression columnRef) =>
            columnRef.MultiPartIdentifier?.Identifiers is { Count: >= 2 } identifiers ? identifiers[^2].Value : null;

        private void InspectCondition(BooleanExpression condition, ScopeChain scopeChain, ModuleWalker walker)
        {
            PreparePartitionOrGroups(condition, scopeChain, walker);
            var dead = PredicateSurvivalAnalyzer.FindDeadComparisons(condition, columnRef => walker.ResolveColumnFacts(columnRef, scopeChain));
            var siblings = _companions.Contains(condition) ? _companions : [condition];
            _conjuncts = [.. siblings.SelectMany(PredicateTreeWalker.FlattenAnd)];
            (_seekable, _equalityBound) = CollectBareSeekableColumns(siblings, scopeChain);
            _filteringLeaves = [.. FilteringLeaves(condition)];
            _leavesJsonIndexesCannotServe = LeavesUnderMixedOr(condition, scopeChain, walker);

            var collector = new PredicateLeafCollector();
            condition.Accept(collector);
            _negatedLeaves = collector.NegatedLeaves;
            foreach (var leaf in collector.Leaves)
            {
                InspectLeaf(leaf, scopeChain, dead.Contains(leaf), walker);
            }
        }

        private void InspectLeaf(TSqlFragment leaf, ScopeChain scopeChain, bool dead, ModuleWalker walker)
        {
            if (dead)
            {
                walker.Ledger?.Record(AnalysisPass.Predicates, sourcePath, leaf.StartLine, leaf.StartColumn, ModuleWalker.NormalizationEliminatedConstructKind, ModuleWalker.NormalizationEliminatedLedgerReason);
                return;
            }

            _leafBlocksComputedColumnRewrite = leaf is LikePredicate like && (like.NotDefined || _negatedLeaves.Contains(leaf));
            _partitionLeaf = leaf;
            _jsonIndexBlocked = _leavesJsonIndexesCannotServe.Contains(leaf);
            switch (leaf)
            {
                case BooleanComparisonExpression comparison:
                    TryAddTemporalUpperBoundComparison(comparison, scopeChain, walker);
                    InspectComparison(comparison, scopeChain, walker);
                    break;

                case BooleanTernaryExpression ternary:
                    InspectTernary(ternary, scopeChain, walker);
                    break;

                case InPredicate inPredicate:
                    _otherSide = inPredicate is { NotDefined: false, Values.Count: > 0 }
                        ? HighestPrecedenceExpression(inPredicate.Values, scopeChain, walker)
                        : null;
                    InspectSide(inPredicate.Expression, scopeChain, walker);
                    _otherSide = null;
                    break;

                case LikePredicate likePredicate:
                    InspectLikePredicate(likePredicate, scopeChain, walker);
                    break;

                case RegexpLikePredicate regexpLikePredicate:
                    InspectRegexpLikePredicate(regexpLikePredicate, scopeChain, walker);
                    break;
            }

            RecordPartitionConversion(leaf, scopeChain, walker);
            _partitionLeaf = null;
        }

        private HashSet<TSqlFragment> LeavesUnderMixedOr(BooleanExpression condition, ScopeChain scopeChain, ModuleWalker walker)
        {
            var blocked = new HashSet<TSqlFragment>();
            var ors = new TopmostOrCollector();
            condition.Accept(ors);
            foreach (var or in ors.Found)
            {
                if (FlattenOr(or).All(disjunct => IsJsonIndexDisjunct(disjunct, scopeChain, walker)))
                {
                    continue;
                }

                var collector = new PredicateLeafCollector();
                or.Accept(collector);
                blocked.UnionWith(collector.Leaves);
            }

            return blocked;
        }

        private static IEnumerable<BooleanExpression> FlattenOr(BooleanExpression condition) => condition switch
        {
            BooleanParenthesisExpression parenthesis => FlattenOr(parenthesis.Expression),
            BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or } binary => FlattenOr(binary.FirstExpression).Concat(FlattenOr(binary.SecondExpression)),
            _ => [condition],
        };

        private bool IsJsonIndexDisjunct(BooleanExpression disjunct, ScopeChain scopeChain, ModuleWalker walker) => disjunct switch
        {
            InPredicate { NotDefined: false, Subquery: null } inPredicate =>
                inPredicate.Values.All(IsConstantOrVariable) && ReadsIndexedJsonPath(inPredicate.Expression, scopeChain, walker),
            BooleanComparisonExpression comparison when comparison.ComparisonType is BooleanComparisonType.Equals
                    or BooleanComparisonType.GreaterThan or BooleanComparisonType.LessThan
                    or BooleanComparisonType.GreaterThanOrEqualTo or BooleanComparisonType.LessThanOrEqualTo
                    or BooleanComparisonType.NotLessThan or BooleanComparisonType.NotGreaterThan =>
                IsConstantOrVariable(comparison.SecondExpression) && ReadsIndexedJsonPath(comparison.FirstExpression, scopeChain, walker)
                || IsConstantOrVariable(comparison.FirstExpression) && ReadsIndexedJsonPath(comparison.SecondExpression, scopeChain, walker),
            _ => false,
        };

        private static bool IsConstantOrVariable(ScalarExpression expression) => UnwrapParentheses(expression) is Literal or VariableReference;

        private bool ReadsIndexedJsonPath(ScalarExpression expression, ScopeChain scopeChain, ModuleWalker walker)
        {
            var operand = UnwrapParentheses(expression) switch
            {
                CastCall cast => cast.Parameter,
                ConvertCall convert => convert.Parameter,
                TryCastCall tryCast => tryCast.Parameter,
                TryConvertCall tryConvert => tryConvert.Parameter,
                var other => other,
            };

            return UnwrapParentheses(operand) is FunctionCall { Parameters: [var first, ..] } call
                && JsonIndexPathCoverage.QueriedPath(call) is { } path
                && first is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [.., var column] } reference
                && ResolveIndexInfo(reference, scopeChain, walker).TableQualifiedName is { } table
                && JsonIndexPathCoverage.FindJsonIndex(catalog, table, column.Value) is { } index
                && JsonIndexPathCoverage.Covers(index, path);
        }

        private sealed class TopmostOrCollector : TSqlFragmentVisitor
        {
            public List<BooleanBinaryExpression> Found { get; } = [];

            public override void ExplicitVisit(BooleanBinaryExpression node)
            {
                if (node.BinaryExpressionType == BooleanBinaryExpressionType.Or)
                {
                    Found.Add(node);
                    return;
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(ScalarSubquery node)
            {
            }

            public override void ExplicitVisit(QueryDerivedTable node)
            {
            }
        }

        private static IEnumerable<BooleanExpression> FilteringLeaves(BooleanExpression condition) => condition switch
        {
            RegexpLikePredicate or LikePredicate => [condition],
            BooleanParenthesisExpression parenthesis => FilteringLeaves(parenthesis.Expression),
            BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } binary => FilteringLeaves(binary.FirstExpression).Concat(FilteringLeaves(binary.SecondExpression)),
            _ => [],
        };

        private void InspectComparison(BooleanComparisonExpression node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (TryAddSpatialFinding(node, scopeChain, walker) || TryAddSelectiveXmlFinding(node, scopeChain, walker))
            {
                return;
            }

            if (TryUnwrapIifComparisonConstant(node))
            {
                return;
            }

            _currentComparisonType = node.ComparisonType;
            _otherSide = node.SecondExpression;
            if (!TryAddCharindexOrLeftFinding(node.FirstExpression, node.SecondExpression, node.ComparisonType, scopeChain, walker))
            {
                InspectSide(node.FirstExpression, scopeChain, walker);
            }

            _otherSide = node.FirstExpression;
            if (!TryAddCharindexOrLeftFinding(node.SecondExpression, node.FirstExpression, node.ComparisonType, scopeChain, walker))
            {
                InspectSide(node.SecondExpression, scopeChain, walker);
            }

            _otherSide = null;
            _currentComparisonType = null;
        }

        private void InspectTernary(BooleanTernaryExpression node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (node.TernaryExpressionType == BooleanTernaryExpressionType.Between
                || node.TernaryExpressionType == BooleanTernaryExpressionType.NotBetween)
            {
                _otherSide = node.TernaryExpressionType == BooleanTernaryExpressionType.Between
                    ? HighestPrecedenceExpression([node.SecondExpression, node.ThirdExpression], scopeChain, walker)
                    : null;
                InspectSide(node.FirstExpression, scopeChain, walker);
                _otherSide = null;
                InspectSide(node.SecondExpression, scopeChain, walker);
                InspectSide(node.ThirdExpression, scopeChain, walker);
            }

            if (node.TernaryExpressionType == BooleanTernaryExpressionType.Between && node.FirstExpression is ColumnReferenceExpression boundedColumn)
            {
                TryAddTemporalBoundaryFinding(boundedColumn, node.ThirdExpression, node, scopeChain, walker);
            }
        }

        private bool IsRangedByTrailingTrim(LikePredicate node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (node.NotDefined
                || UnwrapParentheses(node.FirstExpression) is not FunctionCall { CallTarget: null, Parameters: [ColumnReferenceExpression column, ..] parameters } call
                || parameters.Count > 2
                || !call.FunctionName.Value.Equals("RTRIM", StringComparison.OrdinalIgnoreCase)
                || walker.ResolveCatalogColumn(column, scopeChain) is not { } trimmed)
            {
                return false;
            }

            var pattern = new RunTimeValueFinder(
                other => IsSameRelation(column, trimmed.TableQualifiedName, other, scopeChain, walker), scopeChain, walker);
            node.SecondExpression.Accept(pattern);
            return pattern.ReadsRunTimeValue && !pattern.ReadsFilteredTable;
        }

        private sealed class RunTimeValueFinder(Func<ColumnReferenceExpression, bool> readsFilteredRow, ScopeChain scopeChain, ModuleWalker walker) : TSqlFragmentVisitor
        {
            public bool ReadsRunTimeValue { get; private set; }

            public bool ReadsFilteredTable { get; private set; }

            public override void Visit(VariableReference node) => ReadsRunTimeValue = true;

            public override void Visit(ColumnReferenceExpression node)
            {
                if (walker.ResolveCatalogColumn(node, scopeChain) is null)
                {
                    return;
                }

                ReadsRunTimeValue = true;
                ReadsFilteredTable |= readsFilteredRow(node);
            }
        }

        private void InspectLikePredicate(LikePredicate node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (IsRangedByTrailingTrim(node, scopeChain, walker))
            {
                return;
            }

            var firstExpression = UnwrapParentheses(node.FirstExpression);
            if (firstExpression is FunctionCall or OdbcFunctionCall or ParseCall or TryParseCall or CoalesceExpression or NullIfExpression or LeftFunctionCall or RightFunctionCall)
            {
                var pattern = UnwrapParentheses(node.SecondExpression);
                var escape = node.EscapeExpression is not null ? UnwrapParentheses(node.EscapeExpression) : null;
                var savedOtherSide = _otherSide;
                var savedComparisonType = _currentComparisonType;
                if (firstExpression is FunctionCall fn
                    && fn.FunctionName.Value.Equals("JSON_VALUE", StringComparison.OrdinalIgnoreCase)
                    && !node.NotDefined
                    && pattern is Literal
                    && escape is null or Literal)
                {
                    _otherSide = pattern;
                    _currentComparisonType = BooleanComparisonType.Equals;
                }
                else if (firstExpression is FunctionCall fn2
                    && fn2.FunctionName.Value.Equals("JSON_VALUE", StringComparison.OrdinalIgnoreCase))
                {
                    _otherSide = null;
                    _currentComparisonType = BooleanComparisonType.NotEqualToBrackets;
                }

                try
                {
                    InspectSide(firstExpression, scopeChain, walker);
                }
                finally
                {
                    _otherSide = savedOtherSide;
                    _currentComparisonType = savedComparisonType;
                }

                return;
            }

            if (firstExpression is CastCall or ConvertCall or TryCastCall or TryConvertCall)
            {
                if (IsSeekablePattern(node))
                {
                    _inLikePredicate = true;
                    try
                    {
                        InspectSide(firstExpression, scopeChain, walker);
                    }
                    finally
                    {
                        _inLikePredicate = false;
                    }
                }

                return;
            }

            if (firstExpression is ColumnReferenceExpression columnRef && ColumnName(columnRef) is { } columnName)
            {
                InspectColumnLike(node, columnRef, columnName, scopeChain, walker);
            }
        }

        private void InspectColumnLike(LikePredicate node, ColumnReferenceExpression columnRef, string columnName, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (PatternWithoutRange(node, walker.ResolveCatalogColumn(columnRef, scopeChain)?.Column.Type) is { } pattern)
            {
                Add(SargabilityFindingKind.LeadingWildcardLike, columnName, pattern, node, columnRef, scopeChain, walker);
            }
            else if (HoldsEmptyNegatedSet(node))
            {
                var (_, indexed, _) = ResolveIndexInfo(columnRef, scopeChain, walker);
                if (SeekReachable(node, indexed, columnRef, scopeChain))
                {
                    Add(SargabilityFindingKind.LikeSeekDropsMatches, columnName, Rules.LikePatternSets.EmptyNegatedSet, node, columnRef, scopeChain, walker);
                }
            }
        }

        private static string? PatternWithoutRange(LikePredicate node, SqlType? columnType)
        {
            if (!TryReadEscape(node, out var escape) || LeadingPatternLiteral(node.SecondExpression) is not { } literal)
            {
                return null;
            }

            var complete = UnwrapParentheses(node.SecondExpression) is StringLiteral;
            if (complete && literal.Value == LoneAnyString)
            {
                return null;
            }

            var outcome = Rules.LikePrefixExtraction.Extract(literal.Value, complete, escape, Rules.LikePrefixExtraction.RegularityOf(columnType));
            return outcome == Rules.LikeRangeOutcome.NoRange ? literal.Value : null;
        }

        private static bool TryReadEscape(LikePredicate node, out char? escape)
        {
            escape = null;
            switch (node.EscapeExpression)
            {
                case null:
                    return true;
                case StringLiteral { Value: [var marker] }:
                    escape = marker;
                    return true;
                default:
                    return false;
            }
        }

        private static bool HoldsEmptyNegatedSet(LikePredicate node) =>
            !node.NotDefined
            && node.EscapeExpression is null
            && UnwrapParentheses(node.SecondExpression) is StringLiteral { Value: var pattern }
            && Rules.LikePatternSets.HoldsEmptyNegatedSet(pattern);

        private static StringLiteral? LeadingPatternLiteral(ScalarExpression pattern) => UnwrapParentheses(pattern) switch
        {
            StringLiteral literal => literal,
            BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add or BinaryExpressionType.Concat, FirstExpression: var first } => LeadingPatternLiteral(first),
            FunctionCall { CallTarget: null, Parameters: [var first, _, ..] } concat when concat.FunctionName.Value.Equals("CONCAT", StringComparison.OrdinalIgnoreCase) => LeadingPatternLiteral(first),
            _ => null,
        };

        private static bool IsSeekablePattern(LikePredicate node) =>
            !node.NotDefined
            && UnwrapParentheses(node.SecondExpression) switch
            {
                StringLiteral => PatternWithoutRange(node, null) is null,
                VariableReference => true,
                _ => false,
            };

        private const string LoneAnyString = "%";

        private void InspectRegexpLikePredicate(RegexpLikePredicate node, ScopeChain scopeChain, ModuleWalker walker)
        {
            var text = UnwrapParentheses(node.Text);
            if (text is not ColumnReferenceExpression columnRef || ColumnName(columnRef) is not { } columnName)
            {
                if (node.Pattern is StringLiteral seekableLiteral && RegexSeekPrefix.CanBeDerived(seekableLiteral.Value))
                {
                    InspectSide(text, scopeChain, walker);
                }

                return;
            }

            if (node.Pattern is not StringLiteral literal)
            {
                return;
            }

            if (!RegexSeekPrefix.CanBeDerived(literal.Value))
            {
                Add(SargabilityFindingKind.RegexpPatternNoLiteralPrefix, columnName, detail: null, node, columnRef, scopeChain, walker);
            }
            else if (FlagTheSeekRangeIgnores(node, literal.Value, columnRef, scopeChain, walker) is { } flag)
            {
                Add(SargabilityFindingKind.RegexpSeekDropsMatches, columnName, flag, node, columnRef, scopeChain, walker);
            }
        }

        private string? FlagTheSeekRangeIgnores(RegexpLikePredicate node, string pattern, ColumnReferenceExpression columnRef, ScopeChain scopeChain, ModuleWalker walker)
        {
            var (_, indexed, _) = ResolveIndexInfo(columnRef, scopeChain, walker);
            if (!SeekReachable(node, indexed, columnRef, scopeChain))
            {
                return null;
            }

            var flags = node.Flags switch
            {
                null => string.Empty,
                StringLiteral { Value: { } literalFlags } => literalFlags,
                _ => null,
            };
            if (flags is null)
            {
                return null;
            }

            var column = walker.ResolveCatalogColumn(columnRef, scopeChain);
            if (flags.Contains('m', StringComparison.Ordinal))
            {
                return "m";
            }

            if (RegexpSeekability.LastCaseFlag(flags) == 'i'
                && RegexpSeekability.RangeHoldsALetter(pattern)
                && column is { Column.Type.Collation.IsBinary: true })
            {
                return "i";
            }

            return column is { Column.Type: { } type }
                && RegexpSeekability.MaximumValueLength(type, flags) is { } maximumLength
                ? RegexSeekRangeGaps.Find(pattern, maximumLength, RegexpSeekability.PadsToItsLength(type), RegexpSeekability.RangeEndOf(type))
                : null;
        }

        private bool HintsLeaveSeekReachable(ColumnReferenceExpression columnRef, ScopeChain scopeChain) =>
            BaseColumnResolver.ResolveBaseColumn(columnRef, sourcePath, scopeChain, catalog) is { } baseColumn
            && catalog.Find(baseColumn.TableQualifiedName) is { } table
            && _hintMap.SeekReachable(table, baseColumn.ColumnName, catalog.IdentifierComparer);

        private bool SeekReachable(BooleanExpression node, bool? indexed, ColumnReferenceExpression columnRef, ScopeChain scopeChain) =>
            _filteringLeaves.Contains(node) && indexed == true && HintsLeaveSeekReachable(columnRef, scopeChain) && !ValuesConstrainedElsewhere(node, columnRef, scopeChain);

        private bool ValuesConstrainedElsewhere(BooleanExpression node, ColumnReferenceExpression columnRef, ScopeChain scopeChain)
        {
            if (BaseColumnResolver.ResolveBaseColumn(columnRef, sourcePath, scopeChain, catalog) is not { } baseColumn)
            {
                return false;
            }

            foreach (var conjunct in _conjuncts)
            {
                if (UnwrapBooleanParentheses(conjunct) == node)
                {
                    continue;
                }

                var references = new ColumnAliasHelpers.RawColumnReferenceCollector();
                conjunct.Accept(references);
                if (references.References.Any(reference =>
                    BaseColumnResolver.ResolveBaseColumn(reference, sourcePath, scopeChain, catalog) is { } other
                    && catalog.IdentifierComparer.Equals(other.TableQualifiedName, baseColumn.TableQualifiedName)
                    && catalog.IdentifierComparer.Equals(other.ColumnName, baseColumn.ColumnName)))
                {
                    return true;
                }
            }

            return catalog.CheckConstraints.Any(check =>
                !check.IsDisabled
                && catalog.IdentifierComparer.Equals(check.TableQualifiedName, baseColumn.TableQualifiedName)
                && check.DefinitionText.Contains(baseColumn.ColumnName, StringComparison.OrdinalIgnoreCase));
        }

        private static BooleanExpression UnwrapBooleanParentheses(BooleanExpression expression) =>
            SilentScan.Core.Common.AstUnwrap.Boolean(expression);

        private static ScalarExpression UnwrapParentheses(ScalarExpression expression) =>
            SilentScan.Core.Common.AstUnwrap.Scalar(expression);

        private readonly record struct ConvertParts(ScalarExpression Parameter, DataTypeReference DataType);

        private static ScalarExpression? StyleOf(ScalarExpression expression) => expression switch
        {
            ConvertCall convert => convert.Style,
            TryConvertCall tryConvert => tryConvert.Style,
            _ => null,
        };

        private static ConvertParts? Unpack(ScalarExpression expression) => expression switch
        {
            CastCall cast => new ConvertParts(cast.Parameter, cast.DataType),
            ConvertCall convert => new ConvertParts(convert.Parameter, convert.DataType),
            TryCastCall tryCast => new ConvertParts(tryCast.Parameter, tryCast.DataType),
            TryConvertCall tryConvert => new ConvertParts(tryConvert.Parameter, tryConvert.DataType),
            _ => null,
        };

        private bool ConvertChainKeepsSeek(
            ScalarExpression outermost, ColumnReferenceExpression column, SqlType? sourceType, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (sourceType is null)
            {
                return false;
            }

            var layers = new List<ConvertSeekability.ConvertLayer>();
            var current = outermost;
            while (Unpack(current) is { } parts)
            {
                if (SqlTypeReferenceResolver.Resolve(parts.DataType, columnCollation: null, catalog.TypeAliases, unsizedStringOrBinaryDefaultLength: 30) is not { } target)
                {
                    return false;
                }

                var explicitCollation = (current as PrimaryExpression)?.Collation?.Value;
                if (explicitCollation is not null && target.IsStringFamily)
                {
                    layers.Add(new ConvertSeekability.ConvertLayer(
                        target,
                        HasStyle: false,
                        ExplicitCollation: explicitCollation,
                        NonLiteralStyle: false));
                }

                layers.Add(new ConvertSeekability.ConvertLayer(
                    target,
                    HasStyle: current is ConvertCall { Style: not null } or TryConvertCall { Style: not null },
                    ExplicitCollation: null,
                    NonLiteralStyle: StyleOf(current) is { } style && ReadsVariableOrColumn(style)));
                current = UnwrapParentheses(parts.Parameter);
            }

            if (column.Collation?.Value is { } columnCollate && sourceType.IsStringFamily)
            {
                layers.Add(new ConvertSeekability.ConvertLayer(
                    sourceType,
                    HasStyle: false,
                    ExplicitCollation: columnCollate,
                    NonLiteralStyle: false));
            }

            layers.Reverse();
            var otherType = _otherSide is null
                ? null
                : ScalarExpressionResolver.ResolveScalarType(
                    _otherSide,
                    scopeChain,
                    sourcePath,
                    new ScalarExpressionResolver.ScalarTypeContext(walker.Ledger, catalog.TypeAliases, catalog, VariableTypes));
            if (ReducerFor(scopeChain, walker).Reduce(current) is null)
            {
                return false;
            }

            var isNotNull = IsKnownNotNullColumn(column, scopeChain, walker);
            if (_inLikePredicate)
            {
                if (ConvertSeekability.RemoveRedundantLayers(sourceType, isNotNull, layers, catalog.CompatibilityLevel).Count == 0)
                {
                    return true;
                }

                var isLiteralPattern = _otherSide is not null && UnwrapParentheses(_otherSide) is StringLiteral;
                return isLiteralPattern && ConvertSeekability.ChainKeepsSeek(sourceType, isNotNull, layers, otherType, catalog.CompatibilityLevel);
            }

            return ConvertSeekability.ChainKeepsSeek(sourceType, isNotNull, layers, otherType, catalog.CompatibilityLevel);
        }

        private bool _inLikePredicate;

        private ScalarExpression? HighestPrecedenceExpression(IList<ScalarExpression> expressions, ScopeChain scopeChain, ModuleWalker walker)
        {
            ScalarExpression? best = null;
            var bestRank = -1;
            var typeContext = new ScalarExpressionResolver.ScalarTypeContext(walker.Ledger, catalog.TypeAliases, catalog, VariableTypes);
            foreach (var expr in expressions)
            {
                var type = ScalarExpressionResolver.ResolveScalarType(expr, scopeChain, sourcePath, typeContext);
                var rank = type is null ? -1 : Rules.ConversionModel.PrecedenceRank(type.Category);
                if (best is null || rank > bestRank)
                {
                    best = expr;
                    bestRank = rank;
                }
            }

            return best;
        }

        internal static bool CoversSide(ScalarExpression expression) => UnwrapParentheses(expression) switch
        {
            FunctionCall { Parameters.Count: > 0 } functionCall =>
                !AggregateFunctions.Names.Contains(functionCall.FunctionName.Value)
                && (FirstNamedColumn(functionCall.Parameters) ?? NestedColumn(functionCall)) is not null,
            CastCall castCall => FindAnyColumn(castCall.Parameter) is not null,
            ConvertCall convertCall => FindAnyColumn(convertCall.Parameter) is not null,
            TryCastCall tryCast => FindAnyColumn(tryCast.Parameter) is not null,
            TryConvertCall tryConvert => FindAnyColumn(tryConvert.Parameter) is not null,
            ParseCall parseCall => FindAnyColumn(parseCall.StringValue) is not null,
            TryParseCall tryParse => FindAnyColumn(tryParse.StringValue) is not null,
            LeftFunctionCall { Parameters.Count: > 0 } leftCall => FindAnyColumn(leftCall.Parameters[0]) is not null,
            RightFunctionCall { Parameters.Count: > 0 } rightCall => FindAnyColumn(rightCall.Parameters[0]) is not null,
            OdbcFunctionCall { Parameters.Count: > 0 } odbcCall => odbcCall.Parameters.Select(FindAnyColumn).FirstOrDefault(r => r is not null) is not null,
            BinaryExpression binary => FindAnyColumn(binary.FirstExpression) is not null || FindAnyColumn(binary.SecondExpression) is not null,
            UnaryExpression { UnaryExpressionType: not UnaryExpressionType.Positive } unary => FindAnyColumn(unary.Expression) is not null,
            CoalesceExpression or NullIfExpression or IIfCall or SearchedCaseExpression or SimpleCaseExpression => FindAnyColumn(UnwrapParentheses(expression)) is not null,
            _ => false,
        };

        private BareColumnReducer ReducerFor(ScopeChain scopeChain, ModuleWalker walker) =>
            new(column => IsKnownNotNullColumn(column, scopeChain, walker), column => ResolveIndexInfo(column, scopeChain, walker).Type);

        private void InspectSide(ScalarExpression expression, ScopeChain scopeChain, ModuleWalker walker)
        {
            expression = UnwrapParentheses(expression);

            if (expression is not ColumnReferenceExpression && ReducerFor(scopeChain, walker).Reduce(expression) is not null)
            {
                return;
            }

            RecordPartitionCandidate(expression, scopeChain, walker);

            switch (expression)
            {
                case FunctionCall { Parameters.Count: > 0 } functionCall
                    when !AggregateFunctions.Names.Contains(functionCall.FunctionName.Value)
                        && (FirstNamedColumn(functionCall.Parameters) ?? NestedColumn(functionCall)) is { } named:
                    InspectFunctionCall(functionCall, named, scopeChain, walker);
                    break;

                case CastCall castCall when FindAnyColumn(castCall.Parameter) is { } found:
                    InspectCastOrConvert(castCall, "CAST", found, scopeChain, walker);
                    break;

                case ConvertCall convertCall when FindAnyColumn(convertCall.Parameter) is { } found:
                    InspectCastOrConvert(convertCall, "CONVERT", found, scopeChain, walker);
                    break;

                case TryCastCall tryCast when FindAnyColumn(tryCast.Parameter) is { } found:
                    InspectCastOrConvert(tryCast, "TRY_CAST", found, scopeChain, walker);
                    break;

                case TryConvertCall tryConvert when FindAnyColumn(tryConvert.Parameter) is { } found:
                    InspectCastOrConvert(tryConvert, "TRY_CONVERT", found, scopeChain, walker);
                    break;

                case ParseCall parseCall when FindAnyColumn(parseCall.StringValue) is { } found:
                    InspectWrappedColumn(parseCall, found, scopeChain, walker);
                    break;

                case TryParseCall tryParse when FindAnyColumn(tryParse.StringValue) is { } found:
                    InspectWrappedColumn(tryParse, found, scopeChain, walker);
                    break;

                case LeftFunctionCall { Parameters.Count: > 0 } leftCall when FindAnyColumn(leftCall.Parameters[0]) is { } leftColumn:
                    InspectWrappedColumn(leftCall, leftColumn, scopeChain, walker);
                    break;

                case RightFunctionCall { Parameters.Count: > 0 } rightCall when FindAnyColumn(rightCall.Parameters[0]) is { } rightColumn:
                    InspectWrappedColumn(rightCall, rightColumn, scopeChain, walker);
                    break;

                case OdbcFunctionCall { Parameters.Count: > 0 } odbcCall
                    when odbcCall.Parameters.Select(FindAnyColumn).FirstOrDefault(r => r is not null) is { } odbcColumn:
                    InspectWrappedColumn(odbcCall, odbcColumn, scopeChain, walker);
                    break;

                case BinaryExpression binary:
                    InspectArithmetic(binary, scopeChain, walker);
                    break;

                case UnaryExpression { UnaryExpressionType: not UnaryExpressionType.Positive } unary when FindAnyColumn(unary.Expression) is { } negated:
                    InspectArithmetic(unary, unary.UnaryExpressionType.ToString(), negated, scopeChain, walker);
                    break;

                case CoalesceExpression or NullIfExpression or IIfCall or SearchedCaseExpression or SimpleCaseExpression
                    when FindAnyColumn(expression) is { } wrapped:
                    InspectWrappedColumn(expression, wrapped, scopeChain, walker);
                    break;
            }
        }

        private bool HasRescuingComputedColumn(string tableQualifiedName, ScalarExpression expression) =>
            !_leafBlocksComputedColumnRewrite
            && ComputedColumnMatcher.HasIndexedMatchingComputedColumn(catalog, tableQualifiedName, expression)
            && !LosesMatchToParameterization(expression);

        private bool LosesMatchToParameterization(ScalarExpression expression) =>
            _adHocSelect is { } statement
            && HasLiteral(expression)
            && (catalog.IsParameterizationForced
                ? PredicateLiteralParameterization.ForcedParameterizes(statement, expression)
                : PredicateLiteralParameterization.Decide(statement, catalog, null) == PredicateLiteralFate.Parameterized);

        private static bool HasLiteral(ScalarExpression expression)
        {
            var finder = new ExpressionLiteralFinder();
            expression.Accept(finder);
            return finder.Found;
        }

        private sealed class ExpressionLiteralFinder : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void ExplicitVisit(SqlDataTypeReference node)
            {
            }

            public override void ExplicitVisit(ConvertCall node) => node.Parameter.Accept(this);

            public override void Visit(Literal node) => Found = true;
        }

        private static bool ReadsVariableOrColumn(ScalarExpression expression)
        {
            var finder = new VariableOrColumnFinder();
            expression.Accept(finder);
            return finder.Found;
        }

        private sealed class VariableOrColumnFinder : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void Visit(VariableReference node) => Found = true;

            public override void Visit(ColumnReferenceExpression node) => Found = true;
        }

        private void InspectCastOrConvert(ScalarExpression castOrConvert, string constructName, (ColumnReferenceExpression Ref, string Name) found, ScopeChain scopeChain, ModuleWalker walker)
        {
            var (tableQualifiedName, _, sourceType) = ResolveIndexInfo(found.Ref, scopeChain, walker);
            sourceType = StoredTypeBehindRecollation(found.Ref, scopeChain, walker) ?? sourceType;
            if (IsSeekableThroughJsonIndex(castOrConvert, tableQualifiedName, found))
            {
                return;
            }

            if (tableQualifiedName is { } table && HasRescuingComputedColumn(table, castOrConvert))
            {
                return;
            }

            if (ConvertChainKeepsSeek(castOrConvert, found.Ref, sourceType, scopeChain, walker)
                && !LosesSeekToComputedColumn(tableQualifiedName, castOrConvert, found.Ref, scopeChain, walker))
            {
                return;
            }

            Add(SargabilityFindingKind.CastOrConvertOnColumn, found.Name, constructName, castOrConvert, found.Ref, scopeChain, walker);
        }

        private SqlType? StoredTypeBehindRecollation(ColumnReferenceExpression columnRef, ScopeChain scopeChain, ModuleWalker walker) =>
            columnRef.Collation is not null
            && scopeChain.Count > 0
            && ScalarExpressionResolver.ResolveColumnReference(columnRef, scopeChain, sourcePath, walker.Ledger, catalog) is ColumnProvenance.Cast { Inner: ColumnProvenance.BaseColumn stored }
                ? stored.Type
                : null;

        private bool LosesSeekToComputedColumn(string? tableQualifiedName, ScalarExpression castOrConvert, ColumnReferenceExpression columnRef, ScopeChain scopeChain, ModuleWalker walker) =>
            tableQualifiedName is { } table
            && !_leafBlocksComputedColumnRewrite
            && ResolveIndexInfo(columnRef, scopeChain, walker).Indexed == true
            && HintsLeaveSeekReachable(columnRef, scopeChain)
            && ComputedColumnMatcher.Classify(catalog, table, castOrConvert) == ComputedColumnMatcher.RewriteOutcome.SeekLost;

        private void InspectWrappedColumn(ScalarExpression expression, (ColumnReferenceExpression Ref, string Name) wrapped, ScopeChain scopeChain, ModuleWalker walker)
        {
            var (wrappedTableQualifiedName, _, _) = ResolveIndexInfo(wrapped.Ref, scopeChain, walker);
            if (wrappedTableQualifiedName is { } wrappedTable && HasRescuingComputedColumn(wrappedTable, expression))
            {
                return;
            }

            Add(SargabilityFindingKind.FunctionWrappedColumn, wrapped.Name, WrapConstructName(expression), expression, wrapped.Ref, scopeChain, walker);
        }

        private void InspectFunctionCall(FunctionCall functionCall, (ColumnReferenceExpression Ref, string Name) named, ScopeChain scopeChain, ModuleWalker walker)
        {

            if (JsonComputedColumnMatcher.IsJsonPathFunction(functionCall.FunctionName.Value)
                && ResolveIndexInfo(named.Ref, scopeChain, walker).TableQualifiedName is { } jsonTable
                && JsonComputedColumnMatcher.HasIndexedMatchingComputedColumn(catalog, jsonTable, named.Name, functionCall))
            {
                return;
            }

            if (TryJudgeByJsonIndex(functionCall, named, scopeChain, walker))
            {
                return;
            }

            if (Rules.SargabilityClassifier.IsCaseFoldFunction(functionCall.FunctionName.Value))
            {
                AddCaseFold(functionCall, named, scopeChain, walker);
                return;
            }

            if (RemovesToABareColumn(functionCall, scopeChain, walker))
            {
                return;
            }

            if (Rules.SargabilityClassifier.IsDateFunction(functionCall.FunctionName.Value))
            {
                if (ResolveIndexInfo(named.Ref, scopeChain, walker).TableQualifiedName is { } dateTable
                    && HasRescuingComputedColumn(dateTable, functionCall))
                {
                    return;
                }

                Add(SargabilityFindingKind.DateFunctionOnColumn, named.Name, functionCall.FunctionName.Value, functionCall, named.Ref, scopeChain, walker);
                return;
            }

            if (ResolveIndexInfo(named.Ref, scopeChain, walker).TableQualifiedName is { } genericTable
                && HasRescuingComputedColumn(genericTable, functionCall))
            {
                return;
            }

            Add(SargabilityFindingKind.FunctionWrappedColumn, named.Name, functionCall.FunctionName.Value, functionCall, named.Ref, scopeChain, walker);
        }

        private bool IsSeekableThroughJsonIndex(
            ScalarExpression castOrConvert, string? tableQualifiedName, (ColumnReferenceExpression Ref, string Name) found)
        {
            var operand = castOrConvert switch
            {
                CastCall cast => cast.Parameter,
                ConvertCall convert => convert.Parameter,
                TryCastCall tryCast => tryCast.Parameter,
                TryConvertCall tryConvert => tryConvert.Parameter,
                _ => null,
            };

            return !_jsonIndexBlocked
                && tableQualifiedName is not null
                && _otherSide is not null
                && _currentComparisonType is null or BooleanComparisonType.Equals
                    or BooleanComparisonType.GreaterThan or BooleanComparisonType.LessThan
                    or BooleanComparisonType.GreaterThanOrEqualTo or BooleanComparisonType.LessThanOrEqualTo
                    or BooleanComparisonType.NotLessThan or BooleanComparisonType.NotGreaterThan
                && operand is not null
                && UnwrapParentheses(operand) is FunctionCall call
                && call.FunctionName.Value.Equals("JSON_VALUE", StringComparison.OrdinalIgnoreCase)
                && JsonIndexPathCoverage.QueriedPath(call) is { } path
                && JsonIndexPathCoverage.FindJsonIndex(catalog, tableQualifiedName, found.Name) is { } index
                && JsonIndexPathCoverage.Covers(index, path);
        }

        private bool TryJudgeByJsonIndex(FunctionCall functionCall, (ColumnReferenceExpression Ref, string Name) named, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (_jsonIndexBlocked
                || JsonIndexPathCoverage.QueriedPath(functionCall) is not { } path
                || ResolveIndexInfo(named.Ref, scopeChain, walker).TableQualifiedName is not { } table
                || JsonIndexPathCoverage.FindJsonIndex(catalog, table, named.Name) is not { } index)
            {
                return false;
            }

            var typeCtx = new ScalarExpressionResolver.ScalarTypeContext(walker.Ledger, catalog.TypeAliases, catalog, VariableTypes);
            SqlType? ResolveExpr(ScalarExpression expr) => ScalarExpressionResolver.ResolveScalarType(expr, scopeChain, sourcePath, typeCtx);
            var unwrappedOther = _otherSide is not null ? UnwrapParentheses(_otherSide) : null;
            var otherType = unwrappedOther is not null ? ResolveExpr(unwrappedOther) : null;
            if (!JsonIndexPathCoverage.IsPredicateEligible(functionCall, unwrappedOther, otherType, _currentComparisonType, ResolveExpr, catalog.DefaultCollation?.Name))
            {
                return false;
            }

            if (!JsonIndexPathCoverage.Covers(index, path))
            {
                Add(SargabilityFindingKind.JsonIndexPathNotCovered, named.Name, path, functionCall, named.Ref, scopeChain, walker);
            }

            return true;
        }

        private static bool TryUnwrapIifComparisonConstant(BooleanComparisonExpression node)
        {
            IIfCall? iif = null;
            long constVal = 0;
            var op = node.ComparisonType;

            if (UnwrapParentheses(node.FirstExpression) is IIfCall leftIif
                && TryReadIntConstant(node.SecondExpression, out constVal))
            {
                iif = leftIif;
            }
            else if (UnwrapParentheses(node.SecondExpression) is IIfCall rightIif
                && TryReadIntConstant(node.FirstExpression, out constVal))
            {
                iif = rightIif;
                op = FlipComparison(op);
            }

            if (iif is null
                || !TryReadIntConstant(iif.ThenExpression, out var thenVal) || thenVal != 1
                || !TryReadIntConstant(iif.ElseExpression, out var elseVal) || elseVal != 0
                || !TryEvalIntComparison(1, op, constVal, out var trueResult)
                || !TryEvalIntComparison(0, op, constVal, out var falseResult))
            {
                return false;
            }

            return (trueResult && !falseResult)
                || (!trueResult && falseResult && UnwrapBooleanParentheses(iif.Predicate) is ExistsPredicate);
        }

        private static bool TryReadIntConstant(ScalarExpression expression, out long value)
        {
            switch (UnwrapParentheses(expression))
            {
                case IntegerLiteral lit when long.TryParse(lit.Value, out value):
                    return true;
                case UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative, Expression: var inner }
                    when TryReadIntConstant(inner, out var innerVal):
                    value = -innerVal;
                    return true;
                case UnaryExpression { UnaryExpressionType: UnaryExpressionType.Positive, Expression: var inner }
                    when TryReadIntConstant(inner, out var innerVal):
                    value = innerVal;
                    return true;
                default:
                    value = 0;
                    return false;
            }
        }

        private static BooleanComparisonType FlipComparison(BooleanComparisonType op) => op switch
        {
            BooleanComparisonType.LessThan => BooleanComparisonType.GreaterThan,
            BooleanComparisonType.LessThanOrEqualTo => BooleanComparisonType.GreaterThanOrEqualTo,
            BooleanComparisonType.GreaterThan => BooleanComparisonType.LessThan,
            BooleanComparisonType.GreaterThanOrEqualTo => BooleanComparisonType.LessThanOrEqualTo,
            BooleanComparisonType.NotLessThan => BooleanComparisonType.NotGreaterThan,
            BooleanComparisonType.NotGreaterThan => BooleanComparisonType.NotLessThan,
            _ => op,
        };

        private static bool TryEvalIntComparison(long left, BooleanComparisonType op, long right, out bool result)
        {
            switch (op)
            {
                case BooleanComparisonType.Equals:
                    result = left == right;
                    return true;
                case BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation:
                    result = left != right;
                    return true;
                case BooleanComparisonType.LessThan or BooleanComparisonType.NotGreaterThan when op == BooleanComparisonType.LessThan:
                    result = left < right;
                    return true;
                case BooleanComparisonType.LessThanOrEqualTo or BooleanComparisonType.NotGreaterThan:
                    result = left <= right;
                    return true;
                case BooleanComparisonType.GreaterThan:
                    result = left > right;
                    return true;
                case BooleanComparisonType.GreaterThanOrEqualTo or BooleanComparisonType.NotLessThan:
                    result = left >= right;
                    return true;
                default:
                    result = false;
                    return false;
            }
        }

        private static string WrapConstructName(ScalarExpression expression) => expression switch
        {
            CoalesceExpression => "COALESCE",
            NullIfExpression => "NULLIF",
            IIfCall => "IIF",
            LeftFunctionCall => "LEFT",
            RightFunctionCall => "RIGHT",
            CaseExpression => "CASE",
            ParseCall => "PARSE",
            TryParseCall => "TRY_PARSE",
            _ => expression.GetType().Name,
        };

        private bool RemovesToABareColumn(ScalarExpression expression, ScopeChain scopeChain, ModuleWalker walker) =>
            UnwrapParentheses(expression) switch
            {
                ColumnReferenceExpression column => IsKnownNotNullColumn(column, scopeChain, walker),
                FunctionCall { Parameters: [var first, _] } call
                    when string.Equals(call.FunctionName.Value, "ISNULL", StringComparison.OrdinalIgnoreCase) =>
                    IsNullRemovesToABareColumn(call, first, scopeChain, walker),
                _ => false,
            };

        private bool IsNullRemovesToABareColumn(FunctionCall call, ScalarExpression first, ScopeChain scopeChain, ModuleWalker walker) =>
            UnwrapParentheses(first) switch
            {
                NullLiteral => UnwrapParentheses(call.Parameters[1]) is ColumnReferenceExpression
                    || RemovesToABareColumn(call.Parameters[1], scopeChain, walker),
                Literal => true,
                _ => RemovesToABareColumn(first, scopeChain, walker),
            };

        private void InspectArithmetic(BinaryExpression binary, ScopeChain scopeChain, ModuleWalker walker)
        {
            if ((FindAnyColumn(binary.FirstExpression) ?? FindAnyColumn(binary.SecondExpression)) is { } column)
            {
                InspectArithmetic(binary, binary.BinaryExpressionType.ToString(), column, scopeChain, walker);
            }
        }

        private void InspectArithmetic(
            ScalarExpression arithmetic, string operation, (ColumnReferenceExpression Ref, string Name) column, ScopeChain scopeChain, ModuleWalker walker)
        {
            var (tableQualifiedName, _, _) = ResolveIndexInfo(column.Ref, scopeChain, walker);
            if (tableQualifiedName is { } table && HasRescuingComputedColumn(table, arithmetic))
            {
                return;
            }

            Add(SargabilityFindingKind.ColumnArithmetic, column.Name, operation, arithmetic, column.Ref, scopeChain, walker);
        }

        private static (ColumnReferenceExpression Ref, string Name)? FindAnyColumn(ScalarExpression expression) => expression switch
        {
            ColumnReferenceExpression columnRef when ColumnName(columnRef) is { } name => (columnRef, name),
            ParenthesisExpression parenthesis => FindAnyColumn(parenthesis.Expression),
            UnaryExpression unary => FindAnyColumn(unary.Expression),
            CastCall castCall => FindAnyColumn(castCall.Parameter),
            ConvertCall convertCall => FindAnyColumn(convertCall.Parameter),
            TryCastCall tryCast => FindAnyColumn(tryCast.Parameter),
            TryConvertCall tryConvert => FindAnyColumn(tryConvert.Parameter),
            ParseCall parseCall => FindAnyColumn(parseCall.StringValue),
            TryParseCall tryParse => FindAnyColumn(tryParse.StringValue),
            LeftFunctionCall { Parameters.Count: > 0 } leftCall => FindAnyColumn(leftCall.Parameters[0]),
            RightFunctionCall { Parameters.Count: > 0 } rightCall => FindAnyColumn(rightCall.Parameters[0]),
            BinaryExpression binary => FindAnyColumn(binary.FirstExpression) ?? FindAnyColumn(binary.SecondExpression),
            FunctionCall functionCall => functionCall.Parameters.Select(FindAnyColumn).FirstOrDefault(r => r is not null),
            OdbcFunctionCall odbcCall => odbcCall.Parameters.Select(FindAnyColumn).FirstOrDefault(r => r is not null),
            CoalesceExpression coalesce => coalesce.Expressions.Select(FindAnyColumn).FirstOrDefault(r => r is not null),
            NullIfExpression nullIf => FindAnyColumn(nullIf.FirstExpression) ?? FindAnyColumn(nullIf.SecondExpression),

            IIfCall iif => FindAnyColumnInBoolean(iif.Predicate) ?? FindAnyColumn(iif.ThenExpression) ?? FindAnyColumn(iif.ElseExpression),
            SimpleCaseExpression simpleCase => FindAnyColumn(simpleCase.InputExpression)
                ?? simpleCase.WhenClauses.Select(w => FindAnyColumn(w.ThenExpression)).FirstOrDefault(r => r is not null)
                ?? (simpleCase.ElseExpression is { } elseExpr ? FindAnyColumn(elseExpr) : null),

            SearchedCaseExpression searchedCase => searchedCase.WhenClauses.Select(w => FindAnyColumnInBoolean(w.WhenExpression)).FirstOrDefault(r => r is not null)
                ?? searchedCase.WhenClauses.Select(w => FindAnyColumn(w.ThenExpression)).FirstOrDefault(r => r is not null)
                ?? (searchedCase.ElseExpression is { } elseExpr ? FindAnyColumn(elseExpr) : null),
            _ => null,
        };

        private static (ColumnReferenceExpression Ref, string Name)? FindAnyColumnInBoolean(BooleanExpression expression) => expression switch
        {
            BooleanComparisonExpression comparison => FindAnyColumn(comparison.FirstExpression) ?? FindAnyColumn(comparison.SecondExpression),
            BooleanBinaryExpression binary => FindAnyColumnInBoolean(binary.FirstExpression) ?? FindAnyColumnInBoolean(binary.SecondExpression),
            BooleanNotExpression not => FindAnyColumnInBoolean(not.Expression),
            BooleanParenthesisExpression parenthesis => FindAnyColumnInBoolean(parenthesis.Expression),
            BooleanIsNullExpression isNull => FindAnyColumn(isNull.Expression),
            _ => null,
        };

        private static readonly HashSet<string> DatePartFirstFunctions = new(StringComparer.OrdinalIgnoreCase)
        {
            "DATEADD", "DATEDIFF", "DATEDIFF_BIG", "DATEPART", "DATENAME", "DATETRUNC", "DATE_BUCKET",
        };

        private static (ColumnReferenceExpression Ref, string Name)? NestedColumn(FunctionCall call) =>
            call.Parameters
                .Skip(DatePartFirstFunctions.Contains(call.FunctionName.Value) ? 1 : 0)
                .Select(NestedColumnOf)
                .FirstOrDefault(column => column is not null);

        private static (ColumnReferenceExpression Ref, string Name)? NestedColumnOf(ScalarExpression expression) =>
            UnwrapParentheses(expression) switch
            {
                FunctionCall inner when AggregateFunctions.Names.Contains(inner.FunctionName.Value) => null,
                FunctionCall inner => FirstNamedColumn(inner.Parameters) is { } direct
                    && !DatePartFirstFunctions.Contains(inner.FunctionName.Value)
                        ? direct
                        : NestedColumn(inner),
                var other => FindAnyColumn(other),
            };

        private static (ColumnReferenceExpression Ref, string Name)? FirstNamedColumn(IList<ScalarExpression> parameters)
        {
            foreach (var parameter in parameters.OfType<ColumnReferenceExpression>())
            {
                if (ColumnName(parameter) is { } name)
                {
                    return (parameter, name);
                }
            }

            return null;
        }

        private static string? ColumnName(ColumnReferenceExpression columnRef) =>
            columnRef.MultiPartIdentifier?.Identifiers is { Count: > 0 } identifiers ? identifiers[^1].Value : null;

        private void Add(SargabilityFindingKind kind, string columnName, string? detail, TSqlFragment node, ColumnReferenceExpression columnRef, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (IsResidualBesideBareSeek(columnRef, scopeChain) || IsSuppressedByOtherSide(columnRef, scopeChain, walker))
            {
                return;
            }

            var (tableQualifiedName, indexed, _) = ResolveIndexInfo(columnRef, scopeChain, walker);
            Findings.Add(new SargabilityFinding(
                kind, columnName, detail, sourcePath, node.StartLine, node.StartColumn,
                TableQualifiedName: tableQualifiedName, Indexed: indexed, PredicateFragmentText: Common.FragmentTextRenderer.Render(node),
                Confidence: ConfidenceFor(columnRef, scopeChain, walker)));
        }

        private bool IsKnownNotNullColumn(ColumnReferenceExpression columnRef, ScopeChain scopeChain, ModuleWalker walker)
        {
            var (tableQualifiedName, _, _) = ResolveIndexInfo(columnRef, scopeChain, walker);
            if (tableQualifiedName is not { } table || ColumnName(columnRef) is not { } columnName)
            {
                return false;
            }

            var column = catalog.Find(table, walker.CurrentProcScope)?.FindColumn(columnName, catalog.IdentifierComparer);
            return column is { IsNullable: false } && !IsNullSupplied(columnRef, scopeChain);
        }

        private bool IsNullSupplied(ColumnReferenceExpression columnRef, ScopeChain scopeChain) =>
            ScalarExpressionResolver.ResolveColumnReference(columnRef, scopeChain, sourcePath, ledger: null, catalog)
                is ColumnProvenance.BaseColumn { IsNullableSide: true } supplied
            && !(_conditionPrecedesNullExtension && supplied.Depth == 0);

        private bool TryAddCharindexOrLeftFinding(ScalarExpression candidateSide, ScalarExpression otherSide, BooleanComparisonType comparisonType, ScopeChain scopeChain, ModuleWalker walker)
        {
            candidateSide = UnwrapParentheses(candidateSide);
            otherSide = UnwrapParentheses(otherSide);

            if (candidateSide is LeftFunctionCall leftCall)
            {
                return TryAddLeftFinding(leftCall, otherSide, comparisonType, scopeChain, walker);
            }

            if (candidateSide is not FunctionCall { Parameters.Count: > 0 } functionCall
                || !string.Equals(functionCall.FunctionName.Value, "CHARINDEX", StringComparison.OrdinalIgnoreCase)
                || FirstNamedColumn(functionCall.Parameters) is not { } named)
            {
                return false;
            }

            var isExactPrefixMatch = comparisonType == BooleanComparisonType.Equals && otherSide is IntegerLiteral { Value: "1" };
            var detail = Rules.SargabilityClassifier.DescribeCharindexRemediation(isExactPrefixMatch);

            if (ResolveIndexInfo(named.Ref, scopeChain, walker).TableQualifiedName is { } table
                && HasRescuingComputedColumn(table, functionCall))
            {
                return true;
            }

            Add(SargabilityFindingKind.CharindexOrLeftOnColumn, named.Name, detail, functionCall, named.Ref, scopeChain, walker);
            return true;
        }

        private bool TryAddLeftFinding(LeftFunctionCall leftCall, ScalarExpression otherSide, BooleanComparisonType comparisonType, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (leftCall.Parameters is not [{ } columnCandidate, IntegerLiteral { Value: { } lengthText }]
                || FirstNamedColumn([columnCandidate]) is not { } named)
            {
                return false;
            }

            var isExactPrefixMatch = comparisonType == BooleanComparisonType.Equals
                && otherSide is StringLiteral { Value: { } literalValue } && literalValue.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) == lengthText;
            var detail = Rules.SargabilityClassifier.DescribeLeftRemediation(isExactPrefixMatch);

            if (ResolveIndexInfo(named.Ref, scopeChain, walker).TableQualifiedName is { } table
                && HasRescuingComputedColumn(table, leftCall))
            {
                return true;
            }

            Add(SargabilityFindingKind.CharindexOrLeftOnColumn, named.Name, detail, leftCall, named.Ref, scopeChain, walker);
            return true;
        }

        private void TryAddTemporalUpperBoundComparison(BooleanComparisonExpression node, ScopeChain scopeChain, ModuleWalker walker)
        {
            var (column, bound) = node switch
            {
                { ComparisonType: BooleanComparisonType.LessThanOrEqualTo or BooleanComparisonType.NotGreaterThan, FirstExpression: ColumnReferenceExpression left } => (left, node.SecondExpression),
                { ComparisonType: BooleanComparisonType.GreaterThanOrEqualTo or BooleanComparisonType.NotLessThan, SecondExpression: ColumnReferenceExpression right } => (right, node.FirstExpression),
                _ => (null, null),
            };

            if (column is not null && _conjuncts.Contains(node) && _conjuncts.Any(other => BoundsFromBelow(other, column)))
            {
                TryAddTemporalBoundaryFinding(column, bound!, node, scopeChain, walker);
            }
        }

        private bool BoundsFromBelow(BooleanExpression conjunct, ColumnReferenceExpression column) => conjunct switch
        {
            BooleanComparisonExpression { ComparisonType: BooleanComparisonType.GreaterThan or BooleanComparisonType.GreaterThanOrEqualTo or BooleanComparisonType.NotLessThan, FirstExpression: ColumnReferenceExpression left } => SameColumn(left, column),
            BooleanComparisonExpression { ComparisonType: BooleanComparisonType.LessThan or BooleanComparisonType.LessThanOrEqualTo or BooleanComparisonType.NotGreaterThan, SecondExpression: ColumnReferenceExpression right } => SameColumn(right, column),
            _ => false,
        };

        private bool SameColumn(ColumnReferenceExpression first, ColumnReferenceExpression second) =>
            first.MultiPartIdentifier is { } left && second.MultiPartIdentifier is { } right
            && left.Identifiers.Select(identifier => identifier.Value).SequenceEqual(right.Identifiers.Select(identifier => identifier.Value), catalog.IdentifierComparer);

        private void TryAddTemporalBoundaryFinding(ColumnReferenceExpression columnRef, ScalarExpression upperBound, TSqlFragment site, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (ColumnName(columnRef) is not { } columnName)
            {
                return;
            }

            var (tableQualifiedName, _, type) = ResolveIndexInfo(columnRef, scopeChain, walker);
            int? scale = type switch
            {
                { Category: SqlTypeCategory.DateTime } => 3,
                { Category: SqlTypeCategory.SmallDateTime } => 0,
                { Category: SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset or SqlTypeCategory.Time } => type.Scale ?? 7,
                _ => null,
            };
            if (tableQualifiedName is not { } table || scale is not { } columnScale)
            {
                return;
            }

            var holdsTimeOfDayAfterADate = type!.Category != SqlTypeCategory.Time;
            var fractionalDigits = 0;
            bool dateOnly;
            string boundText;
            string boundSql;
            upperBound = AstUnwrap.Scalar(upperBound);
            if (upperBound is StringLiteral { Value: { } literalText })
            {
                dateOnly = holdsTimeOfDayAfterADate && Rules.TemporalBoundaryClassifier.IsDateOnlyLiteral(literalText);
                if (!dateOnly && (type.Category == SqlTypeCategory.SmallDateTime
                    || !Rules.TemporalBoundaryClassifier.HasInsufficientFractionalPrecision(columnScale, literalText, out fractionalDigits)))
                {
                    return;
                }

                boundText = literalText;
                boundSql = $"'{literalText.Replace("'", "''", StringComparison.Ordinal)}'";
            }
            else
            {
                var context = new ScalarExpressionResolver.ScalarTypeContext(Ledger: null, catalog.TypeAliases, catalog, VariableTypes);
                if (!holdsTimeOfDayAfterADate
                    || ScalarExpressionResolver.ResolveScalarType(upperBound, scopeChain, sourcePath, context) is not { Category: SqlTypeCategory.Date })
                {
                    return;
                }

                dateOnly = true;
                boundText = boundSql = Common.FragmentTextRenderer.Render(upperBound);
            }

            TemporalBoundaryFindings.Add(new TemporalBoundaryPrecisionFinding(
                table, columnName, columnScale, fractionalDigits, boundText, boundSql, dateOnly, sourcePath, site.StartLine, site.StartColumn));
        }

        private void AddCaseFold(FunctionCall functionCall, (ColumnReferenceExpression Ref, string Name) named, ScopeChain scopeChain, ModuleWalker walker)
        {
            var (tableQualifiedName, indexed, type) = ResolveIndexInfo(named.Ref, scopeChain, walker);

            if (tableQualifiedName is { } table && HasRescuingComputedColumn(table, functionCall))
            {
                return;
            }

            if (IsResidualBesideBareSeek(named.Ref, scopeChain) || IsSuppressedByOtherSide(named.Ref, scopeChain, walker))
            {
                return;
            }

            var detail = Rules.SargabilityClassifier.DescribeCaseFoldRemediation(functionCall.FunctionName.Value, type?.Collation);

            Findings.Add(new SargabilityFinding(
                SargabilityFindingKind.CaseFoldOnColumn, named.Name, detail, sourcePath, functionCall.StartLine, functionCall.StartColumn,
                TableQualifiedName: tableQualifiedName, Indexed: indexed, PredicateFragmentText: Common.FragmentTextRenderer.Render(functionCall),
                Confidence: ConfidenceFor(named.Ref, scopeChain, walker)));
        }

        private (string? TableQualifiedName, bool? Indexed, SqlType? Type) ResolveIndexInfo(ColumnReferenceExpression columnRef, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (scopeChain.Count == 0)
            {
                return (null, null, null);
            }

            var provenance = ScalarExpressionResolver.ResolveColumnReference(columnRef, scopeChain, sourcePath, walker.Ledger, catalog);

            var result = provenance switch
            {

                ColumnProvenance.BaseColumn baseColumn => (
                    baseColumn.TableQualifiedName,
                    catalog.Find(baseColumn.TableQualifiedName, walker.CurrentProcScope)?.IsIndexedColumn(baseColumn.ColumnName, catalog.IdentifierComparer),
                    baseColumn.Type),

                ColumnProvenance.Cast { Inner: ColumnProvenance.BaseColumn recollated } recollation when columnRef.Collation is not null => (
                    recollated.TableQualifiedName,
                    catalog.Find(recollated.TableQualifiedName, walker.CurrentProcScope)?.IsIndexedColumn(recollated.ColumnName, catalog.IdentifierComparer),
                    recollation.ExplicitType),

                ColumnProvenance.Declared declared => (declared.TableQualifiedName, (bool?)false, declared.Type),

                _ => ((string?)null, (bool?)null, (SqlType?)null),
            };

            return result;
        }

        private sealed class OptionHintCollector : TSqlFragmentVisitor
        {
            public Dictionary<TSqlFragment, IReadOnlyList<TableHintsOptimizerHint>> ByScope { get; } = [];

            public HashSet<TSqlFragment> RecompileScopes { get; } = new(ReferenceEqualityComparer.Instance);

            public override void ExplicitVisit(SelectStatement node)
            {
                Collect(node, node.OptimizerHints);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(UpdateStatement node)
            {
                Collect(node, node.OptimizerHints);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(DeleteStatement node)
            {
                Collect(node, node.OptimizerHints);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(MergeStatement node)
            {
                Collect(node, node.OptimizerHints);
                base.ExplicitVisit(node);
            }

            private void Collect(TSqlFragment statement, IList<OptimizerHint> hints)
            {
                if (hints.Any(h => h.HintKind == OptimizerHintKind.Recompile))
                {
                    RecompileScopes.Add(statement);
                    statement.Accept(new RecompileSpecificationCollector(RecompileScopes));
                }

                var optionHints = TableHintMap.OptionHintsOf(hints);
                if (optionHints.Count > 0)
                {
                    ByScope[statement] = optionHints;
                    statement.Accept(new SpecificationCollector(ByScope, optionHints));
                }
            }
        }

        private sealed class RecompileSpecificationCollector(HashSet<TSqlFragment> scopes) : TSqlFragmentVisitor
        {
            public override void ExplicitVisit(QuerySpecification node)
            {
                scopes.Add(node);
                base.ExplicitVisit(node);
            }
        }

        private sealed class SpecificationCollector(
            Dictionary<TSqlFragment, IReadOnlyList<TableHintsOptimizerHint>> byScope, IReadOnlyList<TableHintsOptimizerHint> optionHints) : TSqlFragmentVisitor
        {
            public override void ExplicitVisit(QuerySpecification node)
            {
                byScope[node] = optionHints;
                base.ExplicitVisit(node);
            }
        }
    }
}
