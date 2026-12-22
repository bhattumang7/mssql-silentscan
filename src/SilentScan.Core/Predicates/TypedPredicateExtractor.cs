using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Diagnostics;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;
using SilentScan.Core.Common;

namespace SilentScan.Core.Predicates;

public static class TypedPredicateExtractor
{
    public static PredicateExtractionResult Extract(
        SqlParseResult parseResult, DatabaseCatalog catalog, LineageCatalog lineage, IReadOnlyDictionary<string, SqlType?>? externalVariables = null,
        DynamicSqlScope? enclosingScope = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? callerScopeByCalleeScope = null,
        ProcCallGraph? callGraph = null)
    {
        var resolvedViews = lineage.AllRelations;
        var ledger = new SkipLedger();
        var numericRoundAbortOn = SetOptionByStatementResolver.Resolve(parseResult.Fragment, SetOptions.NumericRoundAbort, setting: true);
        var settings = new StatementSettings(
            numericRoundAbortOn,
            SetOptionByStatementResolver.ResolveCertain(parseResult.Fragment, SetOptions.AnsiWarnings, setting: false),
            callGraph,
            ScalarStatementSetting.Resolve(parseResult.Fragment, numericRoundAbortOn),
            ScalarStatementSetting.Resolve(
                parseResult.Fragment, SetOptionByStatementResolver.ResolveCertain(parseResult.Fragment, SetOptions.NumericRoundAbort, setting: true)),
            PredicateBlocks.Build(parseResult.Fragment));
        var rule = new Rule(parseResult.SourcePath, catalog, resolvedViews, externalVariables, ledger, callerScopeByCalleeScope, settings);
        var walker = new ModuleWalker(
            parseResult.SourcePath, catalog, resolvedViews, rules: [rule],
            callerContext: new ModuleWalkerCallerContext(ledger, enclosingScope?.ProcScope, callerScopeByCalleeScope));

        if (enclosingScope?.TriggerTarget is { } target)
        {
            walker.PushCteRelations(walker.BuildTriggerPseudoTableRelations(target, parseResult.Fragment));
        }

        parseResult.Fragment.Accept(walker);
        rule.ResolveEncryptedSites(StatementParameterization.Analyze(parseResult.Fragment));
        return new PredicateExtractionResult(
            rule.Findings, rule.ExpressionDerivedFindings, rule.WriteLossFindingsWithTracedLengths(), ledger.Entries,
            rule.UnderLengthParametersThatCanTruncate(), rule.AnsiPaddingMismatchFindings,
            rule.LocalVariablePredicateFindings, rule.FilteredIndexParameterMismatchFindings);
    }

    private sealed record StatementSettings(
        IReadOnlyDictionary<TSqlStatement, bool> NumericRoundAbortOn,
        IReadOnlyDictionary<TSqlStatement, bool> AnsiWarningsOff,
        ProcCallGraph? CallGraph,
        IReadOnlyDictionary<TSqlFragment, bool> NumericRoundAbortOnAtExpression,
        IReadOnlyDictionary<TSqlFragment, bool> NumericRoundAbortCertainlyOnAtExpression,
        PredicateBlocks PredicateBlocks);

    private sealed class Rule(
        string sourcePath,
        DatabaseCatalog catalog,
        IReadOnlyDictionary<string, ResolvedRelation> resolvedViews,
        IReadOnlyDictionary<string, SqlType?>? externalVariables,
        SkipLedger ledger,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? callerScopeByCalleeScope,
        StatementSettings settings) : IModuleRule
    {
        private const string PredicateOperandConstructKind = "predicate operand";

        private const string NonSeekableOperatorConstructKind = "non-seekable operator";

        private const string WriteTargetConstructKind = "write target";

        private const string WriteSourceConstructKind = "write source";

        private const string OperandPositionConstructKind = "comparison inside scalar expression";

        private const string OperandPositionLedgerReason = "not a seek position - nested inside a CASE/IIF/COALESCE/NULLIF branch (or similar operand position) within an enclosing filter clause";

        private const string NoColumnOperandConstructKind = "no column operand";

        private const string UnresolvedColumnComparisonConstructKind = "unresolved column comparison";

        private const string FoldableLiteralComparisonConstructKind = "foldable literal comparison";

        private enum PredicatePosition
        {
            NotSeekable,

            Seekable,

            SuppressedOperand,
        }

        private PredicatePosition _position;

        private readonly Stack<PredicatePosition> _positionStack = new();

        private bool _negated;

        private bool _recordEncryptedOnly;

        private readonly Stack<bool> _negatedStack = new();

        private TSqlFragment? _currentPredicateFragment;

        private ColumnReferenceExpression? _directPredicateOperand;

        private readonly Dictionary<string, SqlType?> _variables = externalVariables is null
            ? new Dictionary<string, SqlType?>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, SqlType?>(externalVariables, StringComparer.OrdinalIgnoreCase);

        private readonly HashSet<string> _formalParameterNames = externalVariables is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(externalVariables.Keys, StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, IReadOnlyList<(SqlType? Type, TSqlFragment Source)>> _cursorSelectSourcesByName =
            new(StringComparer.OrdinalIgnoreCase);

        private string? _pendingCursorDeclarationName;

        private readonly HashSet<QuerySpecification> _pendingCursorBranches = new(ReferenceEqualityComparer.Instance);

        private readonly List<QuerySpecification> _pendingCursorBranchOrder = [];

        private readonly Dictionary<QuerySpecification, List<InsertSourceColumn>?> _collectedCursorBranches = new(ReferenceEqualityComparer.Instance);

        public List<TypedPredicateFinding> Findings { get; } = [];

        public List<EncryptedSite> EncryptedSites { get; } = [];

        public void ResolveEncryptedSites(StatementParameterization parameterization) => EncryptedSiteResolver.Apply(Findings, EncryptedSites, parameterization, Optimizer.Ir.BindSession.For(catalog));

        public List<ExpressionDerivedFinding> ExpressionDerivedFindings { get; } = [];

        public List<WriteLossFinding> WriteLossFindings { get; } = [];

        private readonly List<(UnderLengthParameterFinding Finding, VariableSourceCollector? Sources, SqlType DeclaredType)> _underLengthCandidates = [];

        private readonly Dictionary<ColumnReferenceExpression, SqlType?> _assignedColumnTypes = [];

        public List<UnderLengthParameterFinding> UnderLengthParametersThatCanTruncate() =>
            [.. _underLengthCandidates.Where(c => !EverySourceFits(c.Finding, c.Sources, c.DeclaredType)).Select(c => c.Finding)];

        public List<AnsiPaddingMismatchFinding> AnsiPaddingMismatchFindings { get; } = [];

        public List<LocalVariablePredicateFinding> LocalVariablePredicateFindings { get; } = [];

        public List<FilteredIndexParameterMismatchFinding> FilteredIndexParameterMismatchFindings { get; } = [];

        private sealed record ParsedFilteredIndex(string? Name, string FilterDefinition, FilteredIndexFilter Filter);

        private readonly Dictionary<CatalogTable, IReadOnlyList<ParsedFilteredIndex>> _filteredIndexesByTable = new(ReferenceEqualityComparer.Instance);

        private IReadOnlyList<ParsedFilteredIndex> FilteredIndexesOf(CatalogTable table)
        {
            if (_filteredIndexesByTable.TryGetValue(table, out var cached))
            {
                return cached;
            }

            var parsed = new List<ParsedFilteredIndex>();
            foreach (var index in table.Indexes.Where(i => i.IsFiltered && !i.IsDisabled && i.FilterDefinition is not null))
            {
                if (FilteredIndexFilter.TryParse(index.FilterDefinition!, catalog.CompatibilityLevel, table, catalog.IdentifierComparer) is { } filter
                    && !TableConstrainsAnyColumnOf(table, filter))
                {
                    parsed.Add(new ParsedFilteredIndex(index.Name, index.FilterDefinition!, filter));
                }
            }

            _filteredIndexesByTable[table] = parsed;
            return parsed;
        }

        private bool TableConstrainsAnyColumnOf(CatalogTable table, FilteredIndexFilter filter) =>
            catalog.CheckConstraints.Any(check =>
                !check.IsDisabled
                && catalog.IdentifierComparer.Equals(check.TableQualifiedName, table.QualifiedName)
                && (string.IsNullOrWhiteSpace(check.DefinitionText) || filter.IsMentionedIn(check.DefinitionText)));

        private SqlType? _scalarReturnType;

        private bool _statementHasOptionRecompile;

        private readonly Stack<(bool Recompile, HashSet<string> OptimizeFor)> _statementRecompileStack = new();

        private HashSet<string> _statementOptimizeForVariables = new(StringComparer.OrdinalIgnoreCase);

        private IReadOnlyList<CatalogColumn?>? _pendingInsertTargetColumns;

        private string? _pendingInsertTargetTable;

        private readonly HashSet<QuerySpecification> _pendingInsertBranches = new(ReferenceEqualityComparer.Instance);

        private readonly List<QuerySpecification> _pendingInsertBranchOrder = [];

        private readonly Dictionary<QuerySpecification, List<InsertSourceColumn>?> _collectedInsertBranches = new(ReferenceEqualityComparer.Instance);

        private readonly record struct InsertSourceColumn(SqlType? Type, TSqlFragment Source, ScalarExpression? Expression, ScopeChain Scope, ModuleWalker Walker);

        private TSqlStatement? _currentWriteStatement;

        private bool IsNumericRoundAbortOnForCurrentStatement =>
            _currentWriteStatement is { } statement
            && settings.NumericRoundAbortOn.TryGetValue(statement, out var isOn)
            && isOn;

        private bool IsNumericRoundAbortOnAt(TSqlFragment fragment) =>
            settings.NumericRoundAbortOnAtExpression.TryGetValue(fragment, out var isOn) ? isOn : IsNumericRoundAbortOnForCurrentStatement;

        private bool IsAnsiWarningsOffForCurrentStatement =>
            _currentWriteStatement is { } statement
            && settings.AnsiWarningsOff.TryGetValue(statement, out var isOff)
            && isOff;

        private VariableSourceCollector _variableSources = new();

        private VariableValueLengths _valueLengths = new();

        private readonly List<(WriteLossFinding Finding, string Variable, int Limit, VariableValueLengths Lengths)> _lengthCandidates = [];

        public List<WriteLossFinding> WriteLossFindingsWithTracedLengths() =>
            [.. WriteLossFindings, .. _lengthCandidates.Where(c => c.Lengths.CanExceed(c.Variable, c.Limit)).Select(c => c.Finding)];

        private void RecordCallerArgumentLengths(IList<ProcedureParameter> parameters, ModuleWalker walker)
        {
            if (settings.CallGraph is not { } callGraph || walker.CurrentProcScope is not { } procedure)
            {
                return;
            }

            var passed = callGraph.EdgesCalling(procedure).SelectMany(edge => edge.Arguments).ToList();
            foreach (var name in parameters.Select(parameter => parameter.VariableName.Value))
            {
                _valueLengths.Record(name, passed
                    .Where(argument => catalog.IdentifierComparer.Equals(argument.FormalParameterName, name))
                    .Select(argument => LengthTerm.OfType(argument.CallerArgumentType)));
            }
        }

        private IReadOnlyList<LengthTerm> LengthTerms(ScalarExpression expression, ScopeChain scopeChain, ModuleWalker walker)
        {
            IReadOnlyList<LengthTerm> Terms(ScalarExpression inner) => LengthTerms(inner, scopeChain, walker);

            IReadOnlyList<LengthTerm> Joined(IEnumerable<ScalarExpression> parts) =>
                parts.Aggregate(
                    (IReadOnlyList<LengthTerm>)[LengthTerm.Of(0)],
                    (joined, part) => [.. joined.SelectMany(head => Terms(part).DefaultIfEmpty(LengthTerm.Of(0)).Select(head.Then)).Take(MaxLengthTerms)]);

            return expression switch
            {
                ParenthesisExpression parenthesis => Terms(parenthesis.Expression),
                StringLiteral literal => [LengthTerm.Of(literal.Value.Length)],
                VariableReference variable => [LengthTerm.OfVariable(variable.Name)],
                BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add or BinaryExpressionType.Concat } addition =>
                    Joined([addition.FirstExpression, addition.SecondExpression]),
                FunctionCall { CallTarget: null } call when call.FunctionName.Value.Equals("CONCAT", StringComparison.OrdinalIgnoreCase) =>
                    Joined(call.Parameters),
                FunctionCall { CallTarget: null, Parameters: [StringLiteral repeated, IntegerLiteral times] } call
                    when call.FunctionName.Value.Equals("REPLICATE", StringComparison.OrdinalIgnoreCase)
                        && int.TryParse(times.Value, System.Globalization.CultureInfo.InvariantCulture, out var count) =>
                    [LengthTerm.Of((int)Math.Min((long)repeated.Value.Length * count, int.MaxValue))],
                SearchedCaseExpression searched => [.. searched.WhenClauses.Select(when => when.ThenExpression)
                    .Append(searched.ElseExpression).Where(branch => branch is not null).SelectMany(branch => Terms(branch!))],
                SimpleCaseExpression simple => [.. simple.WhenClauses.Select(when => when.ThenExpression)
                    .Append(simple.ElseExpression).Where(branch => branch is not null).SelectMany(branch => Terms(branch!))],
                CoalesceExpression coalesce => [.. coalesce.Expressions.SelectMany(Terms)],
                _ => [LengthTerm.OfType(OperandType(ResolveOperand(expression, scopeChain, walker)))],
            };
        }

        private const int MaxLengthTerms = 32;

        private void RecordNumericUse(BooleanComparisonExpression node, ModuleWalker walker)
        {
            var (variable, other) = node switch
            {
                { FirstExpression: VariableReference first, SecondExpression: ColumnReferenceExpression second } => (first, second),
                { FirstExpression: ColumnReferenceExpression first, SecondExpression: VariableReference second } => (second, first),
                _ => (null, null),
            };
            if (variable is not null && other is not null
                && OperandType(ResolveOperand(other, walker.CurrentScopeChain(), walker)) is { IsNumericFamily: true })
            {
                _valueLengths.RecordNumericUse(variable.Name);
            }
        }

        public void OnEnterProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker)
        {
            _variableSources = VariableSourceCollector.Collect(node);
            _variables.Clear();
            _formalParameterNames.Clear();
            _cursorSelectSourcesByName.Clear();
            _valueLengths = new VariableValueLengths();
            RecordParameters(node.Parameters);
            foreach (var name in node.Parameters.Select(parameter => parameter.VariableName.Value))
            {
                _valueLengths.Declare(name, _variables.GetValueOrDefault(name));
            }

            RecordCallerArgumentLengths(node.Parameters, walker);
            EmitParameterDefaultFindings(node.Parameters, walker);

            _scalarReturnType = node is FunctionStatementBody { ReturnType: ScalarFunctionReturnType scalarReturn }
                ? SqlTypeReferenceResolver.Resolve(scalarReturn.DataType, columnCollation: null, catalog.TypeAliases)
                : null;

        }

        public void OnLeaveProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker)
        {
            _scalarReturnType = null;
        }

        public void OnEnterSelectSetVariable(SelectSetVariable node, ModuleWalker walker)
        {
            if (node.Expression is { } sourceExpression)
            {
                AssignToVariable(node.Variable.Name, sourceExpression, walker);
            }
        }

        private void EmitParameterDefaultFindings(IList<ProcedureParameter> parameters, ModuleWalker walker)
        {
            foreach (var parameter in parameters)
            {
                if (parameter.Value is { } defaultValue)
                {
                    AssignToVariable(parameter.VariableName.Value, defaultValue, walker, WriteLossTarget.ParameterDefault);
                }
            }
        }

        public void OnEnterReturnStatement(ReturnStatement node, ModuleWalker walker)
        {
            if (_scalarReturnType is { } returnType && node.Expression is { } returned)
            {
                EmitResolvedAssignment(WriteLossTarget.FunctionReturn, tableQualifiedName: null, "RETURN", returnType, returned, walker);
            }
        }

        public void OnEnterTriggerBody(TriggerStatementBody node, ModuleWalker walker)
        {
            _valueLengths = new VariableValueLengths();
            _variableSources = VariableSourceCollector.Collect(node);
            _variables.Clear();
            _formalParameterNames.Clear();
            _cursorSelectSourcesByName.Clear();
        }

        public void OnEnterSelectStatementScope(SelectStatement node, ModuleWalker walker) =>
            _statementRecompileStack.Push(BeginStatementOptimizerHints(node.OptimizerHints));

        public void OnLeaveSelectStatementScope(SelectStatement node, ModuleWalker walker) =>
            EndStatementOptimizerHints();

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (_pendingInsertTargetColumns is { } pendingColumns && _pendingInsertBranches.Remove(node))
            {
                _collectedInsertBranches[node] = CollectSelectListSources(node.SelectElements, scopeChain, walker);
                if (_pendingInsertBranches.Count == 0)
                {
                    AnalyzeInsertBranches(pendingColumns, _pendingInsertTargetTable!);
                    _pendingInsertBranchOrder.Clear();
                    _collectedInsertBranches.Clear();
                    _pendingInsertTargetColumns = null;
                    _pendingInsertTargetTable = null;
                }
            }

            if (_pendingCursorDeclarationName is { } pendingCursorName && _pendingCursorBranches.Remove(node))
            {
                _collectedCursorBranches[node] = CollectSelectListSources(node.SelectElements, scopeChain, walker);
                if (_pendingCursorBranches.Count == 0)
                {
                    if (CombineCursorBranchSources() is { } cursorSources)
                    {
                        _cursorSelectSourcesByName[pendingCursorName] = cursorSources;
                    }

                    _pendingCursorDeclarationName = null;
                    _pendingCursorBranchOrder.Clear();
                    _collectedCursorBranches.Clear();
                }
            }

            _positionStack.Push(_position);
            _position = PredicatePosition.NotSeekable;

            _negatedStack.Push(_negated);
            _negated = false;
        }

        public void OnLeaveQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            _negated = _negatedStack.Pop();
            _position = _positionStack.Pop();
        }

        private readonly Stack<WhereEqualityScope> _whereEqualityScopes = new();

        private sealed record WhereEqualityScope(
            HashSet<BooleanExpression> TopLevelConjuncts,
            List<(LocalVariablePredicateFinding Finding, string Table, string Column)> Equalities,
            List<(string Table, string Column)> PinnedByValue,
            List<(string Table, string Column)> SeekingEqualities,
            int FirstFinding,
            int FirstExpressionDerivedFinding);

        public void OnEnterWhereClause(WhereClause node, ModuleWalker walker)
        {
            _positionStack.Push(_position);
            _position = PredicatePosition.Seekable;
            _whereEqualityScopes.Push(new WhereEqualityScope([.. PredicateTreeWalker.FlattenAnd(node.SearchCondition)], [], [], [], Findings.Count, ExpressionDerivedFindings.Count));
        }

        public void OnLeaveWhereClause(WhereClause node, ModuleWalker walker)
        {
            _position = _positionStack.Pop();
            var scope = _whereEqualityScopes.Pop();
            DropConversionsBesideAnotherSeek(scope);
            foreach (var tableGroup in scope.Equalities.GroupBy(e => e.Table, catalog.IdentifierComparer))
            {
                var pinnedColumns = tableGroup.Select(e => e.Column).ToHashSet(catalog.IdentifierComparer);
                pinnedColumns.UnionWith(scope.PinnedByValue
                    .Where(p => catalog.IdentifierComparer.Equals(p.Table, tableGroup.Key))
                    .Select(p => p.Column));
                if (catalog.Find(tableGroup.Key) is { } table && table.Indexes.Any(index => IsFullyPinnedUniqueKey(index, pinnedColumns)))
                {
                    LocalVariablePredicateFindings.RemoveAll(f => tableGroup.Any(e => ReferenceEquals(e.Finding, f)));
                }
            }
        }

        private void DropConversionsBesideAnotherSeek(WhereEqualityScope scope)
        {
            var conjuncts = scope.TopLevelConjuncts.Select(c => (c.StartLine, c.StartColumn)).ToHashSet();
            for (var index = Findings.Count - 1; index >= scope.FirstFinding; index--)
            {
                var finding = Findings[index];
                if (finding.Verdict == Verdict.ScanForced
                    && conjuncts.Contains((finding.Line, finding.ColumnPosition))
                    && AnotherColumnSeeks(finding.Column.TableQualifiedName, finding.Column.ColumnName, scope))
                {
                    Findings.RemoveAt(index);
                }
            }

            DropDerivedColumnsBesideAnotherSeek(scope);
        }

        private void DropDerivedColumnsBesideAnotherSeek(WhereEqualityScope scope)
        {
            var references = new ColumnAliasHelpers.RawColumnReferenceCollector();
            foreach (var conjunct in scope.TopLevelConjuncts)
            {
                conjunct.Accept(references);
            }

            var filtering = references.References.Select(r => (r.StartLine, r.StartColumn)).ToHashSet();
            for (var index = ExpressionDerivedFindings.Count - 1; index >= scope.FirstExpressionDerivedFinding; index--)
            {
                var finding = ExpressionDerivedFindings[index];
                if (filtering.Contains((finding.Line, finding.ColumnPosition))
                    && finding.UnderlyingBaseColumns.All(c => AnotherColumnSeeks(c.TableQualifiedName, c.ColumnName, scope)))
                {
                    ExpressionDerivedFindings.RemoveAt(index);
                }
            }
        }

        private bool AnotherColumnSeeks(string tableName, string columnName, WhereEqualityScope scope) =>
            catalog.Find(tableName) is { } table
            && table.Indexes.Any(i => SeekPrefixWalker.Seeks(
                i,
                key => !catalog.IdentifierComparer.Equals(key, columnName)
                    && table.FindColumn(key, catalog.IdentifierComparer)?.Type?.Category != SqlTypeCategory.Bit
                    && scope.SeekingEqualities.Exists(e => catalog.IdentifierComparer.Equals(e.Table, tableName)
                        && catalog.IdentifierComparer.Equals(e.Column, key))));

        private static bool IsFullyPinnedUniqueKey(CatalogIndex index, HashSet<string> pinnedColumns) =>
            index.IsUnique
            && index.KeyColumns.Count > 1
            && SeekPrefixWalker.SeeksEveryKey(index, pinnedColumns.Contains);

        public void OnEnterHavingClause(HavingClause node, ModuleWalker walker)
        {
            _positionStack.Push(_position);
            _position = PredicatePosition.Seekable;
        }

        public void OnLeaveHavingClause(HavingClause node, ModuleWalker walker) => _position = _positionStack.Pop();

        public void OnEnterJoinSearchCondition(QualifiedJoin node, ModuleWalker walker)
        {
            _positionStack.Push(_position);
            _position = PredicatePosition.Seekable;
        }

        public void OnLeaveJoinSearchCondition(QualifiedJoin node, ModuleWalker walker) => _position = _positionStack.Pop();

        public void OnEnterMergeSearchCondition(MergeSpecification node, ModuleWalker walker)
        {
            _positionStack.Push(_position);
            _position = PredicatePosition.Seekable;
        }

        public void OnLeaveMergeSearchCondition(MergeSpecification node, ModuleWalker walker) => _position = _positionStack.Pop();

        public void OnEnterMergeActionSearchCondition(MergeActionClause node, ModuleWalker walker)
        {
            _positionStack.Push(_position);
            _position = PredicatePosition.Seekable;
        }

        public void OnLeaveMergeActionSearchCondition(MergeActionClause node, ModuleWalker walker) => _position = _positionStack.Pop();

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            _currentWriteStatement = node;
            _statementRecompileStack.Push(BeginStatementOptimizerHints(node.OptimizerHints));
        }

        public void OnLeaveUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            EndStatementOptimizerHints();
            _currentWriteStatement = null;
        }

        public void OnEnterInsertStatementScope(InsertStatement node, ModuleWalker walker)
        {
            _currentWriteStatement = node;
            _statementRecompileStack.Push(BeginStatementOptimizerHints(node.OptimizerHints));
            AnalyzeInsertWriteLoss(node.InsertSpecification, walker);
        }

        public void OnLeaveInsertStatementScope(InsertStatement node, ModuleWalker walker)
        {
            EndStatementOptimizerHints();
            _currentWriteStatement = null;
        }

        public void OnEnterOutputIntoClause(OutputIntoClause node, ModuleWalker walker)
        {
            var statementTarget = _currentWriteStatement switch
            {
                InsertStatement insert => insert.InsertSpecification.Target,
                UpdateStatement update => update.UpdateSpecification.Target,
                DeleteStatement delete => delete.DeleteSpecification.Target,
                MergeStatement merge => merge.MergeSpecification.Target,
                _ => null,
            };

            if (statementTarget is null
                || ResolveWriteTargetTable(statementTarget, walker) is not { } sourceTable
                || ResolveWriteTargetTable(node.IntoTable, walker) is not { } intoTable
                || node.SelectColumns.Any(element => element is not SelectScalarExpression))
            {
                return;
            }

            var targetColumns = ResolveInsertTargetColumns(node.IntoTableColumns, intoTable);
            var count = Math.Min(node.SelectColumns.Count, targetColumns.Count);
            for (var i = 0; i < count; i++)
            {
                if (targetColumns[i]?.Type is not { } targetType
                    || ((SelectScalarExpression)node.SelectColumns[i]).Expression is not ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [{ Value: var pseudoTable }, { Value: var columnName }] }
                    || !(string.Equals(pseudoTable, "inserted", StringComparison.OrdinalIgnoreCase) || string.Equals(pseudoTable, "deleted", StringComparison.OrdinalIgnoreCase))
                    || sourceTable.FindColumn(columnName, catalog.IdentifierComparer)?.Type is not { } sourceType)
                {
                    continue;
                }

                EmitAssignment(new AssignmentSite(WriteLossTarget.Column, intoTable.QualifiedName, targetColumns[i]!.Name, targetType, sourceType, node));
            }
        }

        public void OnEnterInsertMergeAction(InsertMergeAction node, ModuleWalker walker)
        {
            if (_currentWriteStatement is not MergeStatement { MergeSpecification: { } merge }
                || ResolveWriteTargetTable(merge.Target, walker) is not { } table
                || node.Source is null)
            {
                return;
            }

            AnalyzeValuesInsertSource(node.Source, ResolveInsertTargetColumns(node.Columns, table), table.QualifiedName, walker);
        }

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            _currentWriteStatement = node;
            _statementRecompileStack.Push(BeginStatementOptimizerHints(node.OptimizerHints));
        }

        public void OnLeaveDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            EndStatementOptimizerHints();
            _currentWriteStatement = null;
        }

        public void OnEnterMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            _currentWriteStatement = node;
            _statementRecompileStack.Push(BeginStatementOptimizerHints(node.OptimizerHints));
        }

        public void OnLeaveMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            EndStatementOptimizerHints();
            _currentWriteStatement = null;
        }

        public void OnEnterFunctionCallSetClause(FunctionCallSetClause node, ModuleWalker walker)
        {
            if (node.MutatorFunction is not
                {
                    FunctionName.Value: var name,
                    CallTarget: MultiPartIdentifierCallTarget target,
                    Parameters: [var value, _, _],
                }
                || !name.Equals("WRITE", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var column = new ColumnReferenceExpression { ColumnType = ColumnType.Regular, MultiPartIdentifier = target.MultiPartIdentifier };
            var scopeChain = walker.CurrentModificationTargetScopeChain() ?? walker.CurrentScopeChain();
            if (ResolveOperand(column, scopeChain, walker) is PredicateOperand.Column resolved && resolved.Type is { } targetType)
            {
                EmitResolvedAssignment(WriteLossTarget.Column, resolved.TableQualifiedName, resolved.ColumnName, targetType, value, walker);
            }
        }

        public void OnEnterAssignmentSetClause(AssignmentSetClause node, ModuleWalker walker)
        {
            if (node.Column is not { } columnRef)
            {
                return;
            }

            var scopeChain = walker.CurrentModificationTargetScopeChain() ?? walker.CurrentScopeChain();
            if (ResolveOperand(columnRef, scopeChain, walker) is PredicateOperand.Column target && target.Type is { } targetType)
            {
                EmitResolvedAssignment(WriteLossTarget.Column, target.TableQualifiedName, target.ColumnName, targetType, Combined(columnRef, node.AssignmentKind, node.NewValue, targetType), walker);
            }
        }

        private static ScalarExpression Combined(ScalarExpression target, AssignmentKind assignment, ScalarExpression value, SqlType targetType)
        {
            BinaryExpressionType? operation = assignment switch
            {
                AssignmentKind.AddEquals => BinaryExpressionType.Add,
                AssignmentKind.SubtractEquals => BinaryExpressionType.Subtract,
                AssignmentKind.MultiplyEquals => BinaryExpressionType.Multiply,
                AssignmentKind.DivideEquals => BinaryExpressionType.Divide,
                AssignmentKind.ModEquals => BinaryExpressionType.Modulo,
                _ => null,
            };

            return operation is { } combine && !targetType.IsStringFamily
                ? new BinaryExpression
                {
                    FirstExpression = target,
                    SecondExpression = value,
                    BinaryExpressionType = combine,
                    ScriptTokenStream = value.ScriptTokenStream,
                    FirstTokenIndex = value.FirstTokenIndex,
                    LastTokenIndex = value.LastTokenIndex,
                }
                : value;
        }

        public void OnEnterSetVariableStatement(SetVariableStatement node, ModuleWalker walker)
        {
            _currentWriteStatement = node;
            if (node is { AssignmentKind: not AssignmentKind.Equals, Variable.Name: var appendedTo })
            {
                _valueLengths.Record(appendedTo, [LengthTerm.Of(int.MaxValue)]);
            }

            if (node.Expression is { } sourceExpression)
            {
                var assigned = _variables.GetValueOrDefault(node.Variable.Name) is { } declared
                    ? Combined(new VariableReference { Name = node.Variable.Name }, node.AssignmentKind, sourceExpression, declared)
                    : sourceExpression;
                AssignToVariable(node.Variable.Name, assigned, walker);
            }
        }

        public void OnEnterTSqlBatch(TSqlBatch node, ModuleWalker walker)
        {
            _valueLengths = new VariableValueLengths();
            _variableSources = VariableSourceCollector.Collect(node);
            _variables.Clear();
            _formalParameterNames.Clear();
            _cursorSelectSourcesByName.Clear();
            _pendingCursorDeclarationName = null;
            if (externalVariables is not null)
            {
                foreach (var (name, type) in externalVariables)
                {
                    _variables[name] = type;
                    _formalParameterNames.Add(name);
                }
            }
        }

        public void OnEnterDeclareCursorStatement(DeclareCursorStatement node, ModuleWalker walker)
        {
            var name = node.Name.Value;
            _cursorSelectSourcesByName.Remove(name);

            if (DmlWriteTargetResolver.FlattenInsertBranches(node.CursorDefinition.Select.QueryExpression) is { Count: > 0 } branches
                && branches.All(b => b.SelectElements.Count > 0 && b.SelectElements.All(e => e is SelectScalarExpression))
                && branches.Select(b => b.SelectElements.Count).Distinct().Count() == 1)
            {
                _pendingCursorDeclarationName = name;
                _pendingCursorBranches.Clear();
                _pendingCursorBranches.UnionWith(branches);
                _pendingCursorBranchOrder.Clear();
                _pendingCursorBranchOrder.AddRange(branches);
                _collectedCursorBranches.Clear();
                return;
            }

            ledger.Record(
                AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn,
                WriteSourceConstructKind, $"cursor '{name}' is defined by a query this pass does not resolve a flat scalar select list for (top level is not a SELECT, a parenthesized SELECT or a set operation over plain scalar select lists) - FETCH INTO write-loss analysis skipped for it");
        }

        public void OnEnterCastCall(CastCall node, ModuleWalker walker)
        {
            CheckConcatenationCutBeforeUse(node.DataType, node.Parameter, walker);
            CheckConversionWithoutLength(node, "CAST", node.DataType, node.Parameter, walker);
            CheckUnstyledTextConversion(node, "CAST", node.DataType, node.Parameter, walker);
        }

        public void OnEnterTryCastCall(TryCastCall node, ModuleWalker walker)
        {
            CheckConversionWithoutLength(node, "TRY_CAST", node.DataType, node.Parameter, walker);
            CheckUnstyledTextConversion(node, "TRY_CAST", node.DataType, node.Parameter, walker);
            CheckTryConversionUnderNumericRoundAbort(node, node.DataType, node.Parameter, walker);
        }

        public void OnEnterConvertCall(ConvertCall node, ModuleWalker walker)
        {
            CheckConcatenationCutBeforeUse(node.DataType, node.Parameter, walker);
            CheckConversionWithoutLength(node, "CONVERT", node.DataType, node.Parameter, walker);
            if (node.Style is null)
            {
                CheckUnstyledTextConversion(node, "CONVERT", node.DataType, node.Parameter, walker);
            }
            else
            {
                CheckStyledTextConversion(node, "CONVERT", node.DataType, node.Parameter, node.Style, walker);
            }
        }

        public void OnEnterTryConvertCall(TryConvertCall node, ModuleWalker walker)
        {
            CheckConversionWithoutLength(node, "TRY_CONVERT", node.DataType, node.Parameter, walker);
            if (node.Style is null)
            {
                CheckUnstyledTextConversion(node, "TRY_CONVERT", node.DataType, node.Parameter, walker);
            }
            else
            {
                CheckStyledTextConversion(node, "TRY_CONVERT", node.DataType, node.Parameter, node.Style, walker);
            }
            CheckTryConversionUnderNumericRoundAbort(node, node.DataType, node.Parameter, walker);
        }

        private void CheckConcatenationCutBeforeUse(DataTypeReference target, ScalarExpression source, ModuleWalker walker) =>
            CheckConcatenationCutBeforeUse(
                target is SqlDataTypeReference { Parameters: [{ LiteralType: LiteralType.Max }] }, source, walker);

        private void CheckConcatenationCutBeforeUse(bool consumerIsMax, ScalarExpression source, ModuleWalker walker)
        {
            var scopeChain = walker.CurrentScopeChain();
            if (!consumerIsMax
                || Rules.ConcatenationLength.Measure(source, leaf => OperandType(ResolveOperand(leaf, scopeChain, walker)))
                    is not { TruncatedLength: { } truncatedLength, IsUnicode: var isUnicode, DependsOnData: var dependsOnData, IsBinary: var isBinary })
            {
                return;
            }

            var category = VariableLengthCategory(isBinary, isUnicode);
            var variables = new VariableReferenceCollector();
            source.Accept(variables);
            WriteLossFindings.Add(new WriteLossFinding(
                null, variables.First ?? "concatenation", WriteLossKind.ConcatenationTruncation, new SqlType(category, IsMax: true),
                new SqlType(category, truncatedLength), sourcePath, source.StartLine, source.StartColumn,
                Confidence: dependsOnData ? FindingConfidence.Low : FindingConfidence.High, Site: WriteLossTarget.Variable));
        }

        private sealed class VariableReferenceCollector : TSqlFragmentVisitor
        {
            public string? First { get; private set; }

            public override void Visit(VariableReference node) => First ??= node.Name;
        }

        private void CheckTryConversionUnderNumericRoundAbort(
            ScalarExpression node, DataTypeReference dataType, ScalarExpression source, ModuleWalker walker)
        {
            if (!settings.NumericRoundAbortCertainlyOnAtExpression.GetValueOrDefault(node)
                || DecimalScaleOf(dataType) is not { } targetScale
                || ReferencedName(source) is not { } name
                || OperandType(ResolveOperand(source, walker.CurrentScopeChain(), walker)) is not { } sourceType
                || ExactScaleOf(sourceType) is not { } sourceScale
                || sourceScale <= targetScale)
            {
                return;
            }

            AddFunctionArgumentFinding(
                name, WriteLossKind.TryConversionNullUnderNumericRoundAbort, new SqlType(SqlTypeCategory.Decimal, Scale: targetScale), sourceType, node);
        }

        private static int? DecimalScaleOf(DataTypeReference dataType)
        {
            if (dataType is not SqlDataTypeReference { SqlDataTypeOption: SqlDataTypeOption.Decimal or SqlDataTypeOption.Numeric } target)
            {
                return null;
            }

            if (target.Parameters.Count < 2)
            {
                return 0;
            }

            return int.TryParse(target.Parameters[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var scale) ? scale : null;
        }

        private static int? ExactScaleOf(SqlType type) => type.Category switch
        {
            SqlTypeCategory.Decimal => type.Scale,
            SqlTypeCategory.Money or SqlTypeCategory.SmallMoney => MoneyScale,
            _ => null,
        };

        private const int MoneyScale = 4;

        public void OnEnterFunctionCall(FunctionCall node, ModuleWalker walker)
        {
            if (node.CallTarget is not null)
            {
                return;
            }

            switch (node.FunctionName.Value.ToUpperInvariant())
            {
                case "QUOTENAME" when node.Parameters.Count > 0:
                    CheckQuoteName(node.Parameters[0], walker);
                    break;
                case "HASHBYTES" when node.Parameters.Count == 2:
                    CheckConcatenationCutBeforeUse(consumerIsMax: true, node.Parameters[1], walker);
                    break;
                case "ASCII" or "SOUNDEX" or "ISNUMERIC" when node.Parameters.Count == 1:
                    CheckNarrowOnlyArgument(node.Parameters[0], walker);
                    break;
                case "DIFFERENCE" when node.Parameters.Count == 2:
                    CheckNarrowOnlyArgument(node.Parameters[0], walker);
                    CheckNarrowOnlyArgument(node.Parameters[1], walker);
                    break;

                case "REGEXP_REPLACE" when node.Parameters.Count is >= 3 and <= 6:
                    CheckRegexpReplaceUnicodeLoss(node.Parameters[0], node.Parameters[2], walker);
                    break;
                case "PATINDEX" when node.Parameters.Count == 2:
                    CheckPatternRange(node.Parameters[1], node.Parameters[0], node, walker);
                    break;
                case "PRODUCT" when node.Parameters.Count == 1:
                    CheckProduct(node.Parameters[0], node, walker);
                    break;
                case "BINARY_CHECKSUM":
                    CheckBinaryChecksum(node, walker);
                    break;
                case "STR" when node.Parameters.Count > 0:
                    CheckStr(node, walker);
                    break;
                case "PERCENTILE_CONT" or "APPROX_PERCENTILE_CONT" when node.WithinGroupClause?.OrderByClause.OrderByElements is [var ordered]:
                    CheckPercentileCont(ordered.Expression, node, walker);
                    break;
                case "FORMAT" when node.Parameters.Count > 1:
                    CheckFormat(node, walker);
                    break;
                case "CONCAT" or "CONCAT_WS":
                    CheckConcatArguments(node, walker);
                    break;
                case "FORMATMESSAGE" when node.Parameters.Count > 1:
                    CheckFormatMessage(node, walker);
                    break;
                case "DATEADD" when node.Parameters.Count == 3:
                    CheckDateAdd(node, DateAddArithmetic.PartName(node.Parameters[0]), walker);
                    break;
                case "POWER" when node.Parameters.Count == 2:
                    CheckPower(node, walker);
                    break;
                case "LEFT_SHIFT" or "RIGHT_SHIFT" when node.Parameters.Count == 2:
                    CheckShift(node.Parameters[0], node.Parameters[1], node, walker);
                    break;
                case "CHAR" or "NCHAR" when node.Parameters.Count == 1:
                    CheckCharacterCode(node);
                    break;
                case "JSON_VALUE" when node.Parameters.Count > 1:
                    CheckJsonValue(node, walker);
                    break;
            }
        }

        private void CheckConcatArguments(FunctionCall node, ModuleWalker walker)
        {
            var scopeChain = walker.CurrentScopeChain();
            foreach (var argument in node.Parameters)
            {
                if (ReferencedName(argument) is not { } argumentName)
                {
                    continue;
                }

                var operand = ResolveOperand(argument, scopeChain, walker);
                if (OperandType(operand) is { } argumentType && Rules.WriteLossClassifier.DefaultTextFormDropsDigits(argumentType))
                {
                    var column = operand as PredicateOperand.Column;
                    WriteLossFindings.Add(new WriteLossFinding(
                        column?.TableQualifiedName, column?.ColumnName ?? argumentName, WriteLossKind.TextConversionPrecisionLoss,
                        new SqlType(SqlTypeCategory.VarChar, IsMax: true), argumentType,
                        sourcePath, argument.StartLine, argument.StartColumn, Site: WriteLossTarget.ConcatArgument));
                }
            }
        }

        private const int FormatMessageCap = 2047;

        private const int JsonValueCap = 4000;

        private void CheckFormatMessage(FunctionCall node, ModuleWalker walker)
        {
            if (node.Parameters.Count <= 1)
            {
                return;
            }

            if (node.Parameters[0] is StringLiteral formatLit)
            {
                var (specs, literalLength) = ParseFormatSpecifiers(formatLit.Value);
                var room = Math.Max(FormatMessageCap - literalLength, 0);
                var argIndex = 1;
                foreach (var spec in specs)
                {
                    if (spec.HasStarWidth)
                    {
                        argIndex++;
                    }

                    if (spec.HasStarPrecision)
                    {
                        argIndex++;
                    }

                    if (argIndex >= node.Parameters.Count)
                    {
                        break;
                    }

                    var arg = node.Parameters[argIndex++];
                    if (spec.IsString && (spec.Precision is null || spec.Precision > FormatMessageCap))
                    {
                        CheckLongArgument(arg, WriteLossKind.FormatMessageTruncation, room, walker);
                    }
                }

                return;
            }

            foreach (var argument in node.Parameters.Skip(1))
            {
                CheckLongArgument(argument, WriteLossKind.FormatMessageTruncation, FormatMessageCap, walker);
            }
        }

        private readonly record struct FormatSpecifier(bool IsString, bool HasStarWidth, bool HasStarPrecision, int? Precision);

        private static (List<FormatSpecifier> Specifiers, int LiteralLength) ParseFormatSpecifiers(string format)
        {
            var specs = new List<FormatSpecifier>();
            var literalLength = 0;
            var i = -1;
            while (++i < format.Length)
            {
                if (format[i] != '%')
                {
                    literalLength++;
                    continue;
                }

                i++;
                if (i >= format.Length)
                {
                    break;
                }

                if (format[i] == '%')
                {
                    literalLength++;
                    continue;
                }

                while (i < format.Length && format[i] is '-' or '+' or '0' or ' ' or '#')
                {
                    i++;
                }

                var hasStarWidth = false;
                if (i < format.Length && format[i] == '*')
                {
                    hasStarWidth = true;
                    i++;
                }
                else
                {
                    while (i < format.Length && char.IsAsciiDigit(format[i]))
                    {
                        i++;
                    }
                }

                var hasStarPrecision = false;
                int? precision = null;
                if (i < format.Length && format[i] == '.')
                {
                    i++;
                    if (i < format.Length && format[i] == '*')
                    {
                        hasStarPrecision = true;
                        i++;
                    }
                    else
                    {
                        var start = i;
                        while (i < format.Length && char.IsAsciiDigit(format[i]))
                        {
                            i++;
                        }

                        if (i > start && int.TryParse(format[start..i], System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                        {
                            precision = parsed;
                        }
                        else
                        {
                            precision = 0;
                        }
                    }
                }

                while (i < format.Length && format[i] is 'h' or 'l' or 'I')
                {
                    if (format[i] == 'I' && i + 2 < format.Length && format[i + 1] == '6' && format[i + 2] == '4')
                    {
                        i += 3;
                    }
                    else
                    {
                        i++;
                    }
                }

                if (i < format.Length)
                {
                    var isString = format[i] is 's' or 'S';
                    specs.Add(new FormatSpecifier(isString, hasStarWidth, hasStarPrecision, precision));
                }
            }

            return (specs, literalLength);
        }

        private void CheckJsonValue(FunctionCall node, ModuleWalker walker)
        {
            if (node.Parameters[1] is StringLiteral path && path.Value.TrimStart().StartsWith("strict", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (node.ReturnType is [var returnTypeRef]
                && SqlTypeReferenceResolver.Resolve(returnTypeRef, null, catalog.TypeAliases) is { } returningType
                && (returningType.IsMax || !returningType.IsStringFamily))
            {
                return;
            }

            CheckLongArgument(node.Parameters[0], WriteLossKind.JsonValueNull, JsonValueCap, walker);
        }

        private void CheckLongArgument(ScalarExpression argument, WriteLossKind kind, int limit, ModuleWalker walker)
        {
            if (ReferencedName(argument) is not { } name
                || OperandType(ResolveOperand(argument, walker.CurrentScopeChain(), walker)) is not { IsStringFamily: true } type
                || !(type.IsMax || type.Length > limit))
            {
                return;
            }

            AddWhereALongerValueCanArrive(
                new WriteLossFinding(
                    null, name, kind, new SqlType(SqlTypeCategory.NVarChar, limit), type,
                    sourcePath, argument.StartLine, argument.StartColumn, Site: WriteLossTarget.FunctionArgument),
                argument, limit);
        }

        public void OnEnterOpenJsonTableReference(OpenJsonTableReference node, ModuleWalker walker)
        {
            if (node.Variable is not { } document || ReferencedName(document) is not { } name
                || OperandType(ResolveOperand(document, walker.CurrentScopeChain(), walker)) is not { } documentType)
            {
                return;
            }

            foreach (var item in node.SchemaDeclarationItems.OfType<SchemaDeclarationItemOpenjson>().Where(item => !item.AsJson))
            {
                var columnType = SqlTypeReferenceResolver.Resolve(item.ColumnDefinition.DataType, item.ColumnDefinition.Collation, catalog.TypeAliases);
                if (columnType is null)
                {
                    continue;
                }

                var targetCollation = columnType.Collation ?? catalog.DefaultCollation;
                if (columnType is { IsNonUnicodeString: true }
                    && targetCollation is not { IsUtf8: true }
                    && (documentType.IsUnicodeString
                        || documentType.Category == SqlTypeCategory.Json
                        || (documentType.IsNonUnicodeString && documentType.Collation is { IsUtf8: true })))
                {
                    AddFunctionArgumentFinding(name, WriteLossKind.UnicodeToNonUnicodeReplacement, columnType, documentType, item);
                }

                if (columnType is { IsStringFamily: true, IsMax: false, Length: { } length }
                    && (documentType.IsStringFamily || documentType.Category == SqlTypeCategory.Json)
                    && (documentType.IsMax || documentType.Category == SqlTypeCategory.Json || documentType.Length > length))
                {
                    AddWhereALongerValueCanArrive(
                        new WriteLossFinding(
                            null, name, WriteLossKind.OpenJsonTruncation, columnType, documentType,
                            sourcePath, item.StartLine, item.StartColumn, Site: WriteLossTarget.FunctionArgument),
                        document, length);
                }
            }
        }

        public void OnEnterBinaryExpression(BinaryExpression node, ModuleWalker walker)
        {
            if (node.BinaryExpressionType is BinaryExpressionType.Multiply or BinaryExpressionType.Divide or BinaryExpressionType.Add or BinaryExpressionType.Subtract)
            {
                CheckDecimalScale(node, walker);
            }

            if (node.BinaryExpressionType is BinaryExpressionType.LeftShift or BinaryExpressionType.RightShift)
            {
                CheckShift(node.FirstExpression, node.SecondExpression, node, walker);
            }

            if (node.BinaryExpressionType != BinaryExpressionType.Divide)
            {
                return;
            }

            var scopeChain = walker.CurrentScopeChain();
            var first = OperandType(ResolveOperand(node.FirstExpression, scopeChain, walker));
            var second = OperandType(ResolveOperand(node.SecondExpression, scopeChain, walker));
            if (first is null || second is null || !(IsMoney(first) || IsMoney(second)) || !KeepsMoneyResult(first) || !KeepsMoneyResult(second))
            {
                return;
            }

            var operand = IsMoney(first) ? node.FirstExpression : node.SecondExpression;
            if (ReferencedName(operand) is { } name)
            {
                AddFunctionArgumentFinding(
                    name, WriteLossKind.MoneyDivision, new SqlType(SqlTypeCategory.Money), IsMoney(first) ? first : second, node);
            }
        }

        private void CheckDateAdd(FunctionCall node, string part, ModuleWalker walker)
        {
            var number = node.Parameters[1];
            var date = node.Parameters[2];
            var scopeChain = walker.CurrentScopeChain();

            if (DateAddArithmetic.FractionalLiteral(number) is { } literal)
            {
                AddFunctionArgumentFinding(
                    literal, WriteLossKind.DateAddFractionDropped, new SqlType(SqlTypeCategory.Int),
                    new SqlType(SqlTypeCategory.Decimal), number);
            }
            else if (ReferencedName(number) is { } numberName
                && OperandType(ResolveOperand(number, scopeChain, walker)) is { } numberType
                && DateAddArithmetic.CanCarryAFraction(numberType))
            {
                AddFunctionArgumentFinding(
                    numberName, WriteLossKind.DateAddFractionDropped, new SqlType(SqlTypeCategory.Int), numberType, number);
            }

            if (IntegerLiterals.ValueOf(number) is { } amount
                && ReferencedName(date) is { } dateName
                && OperandType(ResolveOperand(date, scopeChain, walker)) is { } dateType
                && DateAddArithmetic.LeavesTheValueUnchanged(part, amount, dateType))
            {
                AddFunctionArgumentFinding(dateName, WriteLossKind.DateAddNoEffect, dateType, dateType, date);
            }
        }

        private void CheckPower(FunctionCall node, ModuleWalker walker)
        {
            var raised = node.Parameters[0];
            var exponent = node.Parameters[1];
            if ((ReferencedName(raised) ?? Rules.PowerArithmetic.LiteralText(raised)) is not { } name
                || OperandType(ResolveOperand(raised, walker.CurrentScopeChain(), walker)) is not { } raisedType
                || !Rules.PowerArithmetic.TruncatesResult(raisedType, raised, exponent))
            {
                return;
            }

            AddFunctionArgumentFinding(name, WriteLossKind.PowerResultTruncated, raisedType, raisedType, node);
        }

        private void CheckShift(ScalarExpression shifted, ScalarExpression count, TSqlFragment node, ModuleWalker walker)
        {
            if (IntegerLiterals.ValueOf(count) is not { } bits
                || (ReferencedName(shifted) ?? Rules.PowerArithmetic.LiteralText(shifted)) is not { } name
                || OperandType(ResolveOperand(shifted, walker.CurrentScopeChain(), walker)) is not { } shiftedType
                || !Rules.BuiltinConstantResults.ShiftClearsEveryBit(shiftedType, bits))
            {
                return;
            }

            AddFunctionArgumentFinding(name, WriteLossKind.ShiftClearsAllBits, shiftedType, shiftedType, node);
        }

        private void CheckCharacterCode(FunctionCall node)
        {
            var unicode = string.Equals(node.FunctionName.Value, "NCHAR", StringComparison.OrdinalIgnoreCase);
            if (IntegerLiterals.ValueOf(node.Parameters[0]) is not { } code
                || Rules.PowerArithmetic.LiteralText(node.Parameters[0]) is not { } text
                || !Rules.BuiltinConstantResults.CharacterCodeReturnsNull(unicode, code, catalog.DefaultCollation))
            {
                return;
            }

            var result = (unicode ? SupplementaryCharacters.NcharResult("NCHAR", node.Parameters, catalog.DefaultCollation) : null)
                ?? new SqlType(unicode ? SqlTypeCategory.NChar : SqlTypeCategory.Char, Length: 1);
            AddFunctionArgumentFinding(text, WriteLossKind.CharacterCodeNull, result, result, node);
        }

        private void CheckDecimalScale(BinaryExpression node, ModuleWalker walker)
        {
            if (!DecimalArithmetic.IsDeclaredOperand(node.FirstExpression) || !DecimalArithmetic.IsDeclaredOperand(node.SecondExpression))
            {
                return;
            }

            var scopeChain = walker.CurrentScopeChain();
            var first = OperandType(ResolveOperand(node.FirstExpression, scopeChain, walker));
            var second = OperandType(ResolveOperand(node.SecondExpression, scopeChain, walker));
            if (first is null || second is null
                || OperandType(ResolveOperand(node, scopeChain, walker)) is not { } result
                || !DecimalArithmetic.CutsScale(node.BinaryExpressionType, first, second, result))
            {
                return;
            }

            var wider = (first.Scale ?? 0) >= (second.Scale ?? 0)
                ? (Expression: node.FirstExpression, Type: first)
                : (Expression: node.SecondExpression, Type: second);
            var named = wider.Expression is FunctionCall { Parameters: [var summed] } ? summed : wider.Expression;
            if (ReferencedName(named) is { } name && !IsNumericRoundAbortOnAt(node))
            {
                AddFunctionArgumentFinding(name, WriteLossKind.DecimalScaleCut, result, wider.Type, node);
            }
        }

        private static bool IsMoney(SqlType type) => type.Category is SqlTypeCategory.Money or SqlTypeCategory.SmallMoney;

        private static bool KeepsMoneyResult(SqlType type) =>
            IsMoney(type) || type.Category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt;

        private void CheckStr(FunctionCall node, ModuleWalker walker)
        {
            var source = node.Parameters[0];
            int? length = null;
            if (node.Parameters.Count > 1)
            {
                if (IntegerLiterals.ValueOf(node.Parameters[1]) is not { } parsed || parsed > int.MaxValue || parsed < int.MinValue)
                {
                    return;
                }

                length = (int)parsed;
            }

            int? decimalDigits = null;
            if (node.Parameters.Count > 2)
            {
                if (IntegerLiterals.ValueOf(node.Parameters[2]) is not { } parsedDecimal || parsedDecimal > int.MaxValue || parsedDecimal < int.MinValue)
                {
                    return;
                }

                decimalDigits = (int)parsedDecimal;
            }

            if (ReferencedName(source) is { } name
                && OperandType(ResolveOperand(source, walker.CurrentScopeChain(), walker)) is { } sourceType
                && Rules.SilentBuiltinConditions.StrCanLoseDigits(sourceType, length, decimalDigits))
            {
                AddFunctionArgumentFinding(name, WriteLossKind.StrOutputLoss, new SqlType(SqlTypeCategory.VarChar, length ?? 10), sourceType, node);
            }
        }

        private void CheckBinaryChecksum(FunctionCall node, ModuleWalker walker)
        {
            foreach (var argument in node.Parameters)
            {
                if (ReferencedName(argument) is { } name
                    && OperandType(ResolveOperand(argument, walker.CurrentScopeChain(), walker)) is
                        { Category: SqlTypeCategory.Xml or SqlTypeCategory.Text or SqlTypeCategory.NText or SqlTypeCategory.Image
                            or SqlTypeCategory.Geometry or SqlTypeCategory.Geography or SqlTypeCategory.Vector or SqlTypeCategory.Json } sourceType)
                {
                    AddFunctionArgumentFinding(name, WriteLossKind.BinaryChecksumIgnoredArgument, new SqlType(SqlTypeCategory.Int), sourceType, argument);
                }
            }
        }

        private void CheckProduct(ScalarExpression factor, FunctionCall node, ModuleWalker walker)
        {
            if (ReferencedName(factor) is { } name
                && OperandType(ResolveOperand(factor, walker.CurrentScopeChain(), walker)) is { Category: SqlTypeCategory.Decimal, Scale: > 6 } sourceType)
            {
                AddFunctionArgumentFinding(name, WriteLossKind.ProductScaleNarrowing, new SqlType(SqlTypeCategory.Decimal, Precision: 38, Scale: 6), sourceType, node);
            }
        }

        private void CheckPercentileCont(ScalarExpression ordered, FunctionCall node, ModuleWalker walker)
        {
            var name = ReferencedName(ordered) ?? (ordered is BinaryExpression ? GlobalReadAfterResetDetector.TextOf(ordered, ordered) : null);
            if (name is not null
                && OperandType(ResolveOperand(ordered, walker.CurrentScopeChain(), walker)) is { } sourceType
                && Rules.SilentBuiltinConditions.FloatCannotHoldEveryValue(sourceType))
            {
                AddFunctionArgumentFinding(name, WriteLossKind.PercentileContRounding, new SqlType(SqlTypeCategory.Float), sourceType, node);
            }
        }

        private void CheckFormat(FunctionCall node, ModuleWalker walker)
        {
            var source = node.Parameters[0];
            if (node.Parameters[1] is StringLiteral format
                && Rules.SilentBuiltinConditions.FormatPrintsMinutesForTheMonth(format.Value)
                && ReferencedName(source) is { } name
                && OperandType(ResolveOperand(source, walker.CurrentScopeChain(), walker)) is { IsDateTimeFamily: true } sourceType)
            {
                AddFunctionArgumentFinding(
                    name, WriteLossKind.FormatMinutesAsMonth, new SqlType(SqlTypeCategory.NVarChar, IsMax: true), sourceType, node);
            }
        }

        private void CheckPatternRange(
            ScalarExpression matched, ScalarExpression patternExpression, TSqlFragment node, ModuleWalker walker, Rules.LikeComparison escape = default)
        {
            if (patternExpression is not StringLiteral pattern || ReferencedName(matched) is not { } name)
            {
                return;
            }

            var operand = ResolveOperand(matched, walker.CurrentScopeChain(), walker);
            var explicitCollation = new[] { matched, patternExpression }
                .OfType<PrimaryExpression>()
                .Select(side => side.Collation?.Value)
                .FirstOrDefault(value => value is not null);
            if (OperandType(operand) is { } type
                && (explicitCollation is null ? type.Collation ?? catalog.DefaultCollation : new Collation(explicitCollation)) is { } collation
                && Rules.SilentBuiltinConditions.LikeRangeMatchesOtherCharacters(
                    pattern.Value, type, collation, escape with { NationalOperand = escape.NationalOperand || pattern.IsNational }))
            {
                var column = operand as PredicateOperand.Column;
                WriteLossFindings.Add(new WriteLossFinding(
                    column?.TableQualifiedName, column?.ColumnName ?? name, WriteLossKind.LikeRangeMatchesBeyondAscii, type, type,
                    sourcePath, node.StartLine, node.StartColumn, Site: WriteLossTarget.FunctionArgument));
            }
        }

        private void CheckLikePatternRange(LikePredicate node, ModuleWalker walker)
        {
            if (node.EscapeExpression is null)
            {
                CheckPatternRange(node.FirstExpression, node.SecondExpression, node, walker);
            }
            else if (KnownEscape(node.EscapeExpression) is { } escape)
            {
                CheckPatternRange(node.FirstExpression, node.SecondExpression, node, walker, escape);
            }
        }

        private Rules.LikeComparison? KnownEscape(ScalarExpression expression) => expression switch
        {
            StringLiteral { Value: [var character] } literal => new Rules.LikeComparison(character, literal.IsNational),
            VariableReference variable when _variableSources.ConstantLiteral(variable.Name) is { Value: [var character] } literal =>
                new Rules.LikeComparison(character, literal.IsNational || _variables.GetValueOrDefault(variable.Name) is { IsUnicodeString: true }),
            _ => null,
        };

        private void AddFunctionArgumentFinding(string name, WriteLossKind kind, SqlType target, SqlType source, TSqlFragment node) =>
            WriteLossFindings.Add(new WriteLossFinding(
                null, name, kind, target, source, sourcePath, node.StartLine, node.StartColumn, Site: WriteLossTarget.FunctionArgument));

        private const int QuoteNameInputCap = 128;

        private void CheckNarrowOnlyArgument(ScalarExpression argument, ModuleWalker walker)
        {
            if (ReferencedName(argument) is { } name
                && OperandType(ResolveOperand(argument, walker.CurrentScopeChain(), walker)) is { IsUnicodeString: true } type)
            {
                AddFunctionArgumentFinding(
                    name, WriteLossKind.UnicodeToNonUnicodeReplacement, new SqlType(SqlTypeCategory.VarChar), type, argument);
            }
        }

        private void CheckRegexpReplaceUnicodeLoss(ScalarExpression subject, ScalarExpression replacement, ModuleWalker walker)
        {
            var scopeChain = walker.CurrentScopeChain();
            if (OperandType(ResolveOperand(subject, scopeChain, walker)) is not { IsNonUnicodeString: true } subjectType
                || (subjectType.Collation ?? catalog.DefaultCollation) is { IsUtf8: true }
                || OperandType(ResolveOperand(replacement, scopeChain, walker)) is not { } repType
                || !(repType.IsUnicodeString || (repType.IsNonUnicodeString && repType.Collation is { IsUtf8: true })))
            {
                return;
            }

            if (replacement is StringLiteral lit && lit.Value.All(char.IsAscii))
            {
                return;
            }

            if (ReferencedName(replacement) is { } repName)
            {
                AddFunctionArgumentFinding(repName, WriteLossKind.UnicodeToNonUnicodeReplacement, subjectType, repType, replacement);
            }
            else if (ReferencedName(subject) is { } subjName)
            {
                AddFunctionArgumentFinding(subjName, WriteLossKind.UnicodeToNonUnicodeReplacement, subjectType, repType, replacement);
            }
        }

        private void CheckQuoteName(ScalarExpression argument, ModuleWalker walker)
        {
            if (ReferencedName(argument) is not { } argumentName
                || OperandType(ResolveOperand(argument, walker.CurrentScopeChain(), walker)) is not { IsStringFamily: true } argumentType
                || !(argumentType.IsMax || argumentType.Length > QuoteNameInputCap))
            {
                return;
            }

            AddWhereALongerValueCanArrive(
                new WriteLossFinding(
                    null, argumentName, WriteLossKind.QuoteNameNull, new SqlType(SqlTypeCategory.NVarChar, QuoteNameInputCap), argumentType,
                    sourcePath, argument.StartLine, argument.StartColumn, Site: WriteLossTarget.FunctionArgument),
                argument, QuoteNameInputCap);
        }

        private static string? ReferencedName(ScalarExpression expression) => expression switch
        {
            VariableReference variable => variable.Name,
            ColumnReferenceExpression { MultiPartIdentifier.Identifiers: { Count: > 0 } identifiers } => identifiers[^1].Value,
            _ => null,
        };

        private void CheckConversionWithoutLength(
            ScalarExpression node, string conversion, DataTypeReference dataType, ScalarExpression source, ModuleWalker walker)
        {
            if (dataType is not SqlDataTypeReference
                {
                    SqlDataTypeOption: SqlDataTypeOption.Char or SqlDataTypeOption.VarChar or SqlDataTypeOption.NChar or SqlDataTypeOption.NVarChar
                        or SqlDataTypeOption.Binary or SqlDataTypeOption.VarBinary,
                    Parameters.Count: 0,
                } target
                || ReferencedName(source) is null && source is not FunctionCall
                || OperandType(ResolveOperand(source, walker.CurrentScopeChain(), walker)) is not { } sourceType)
            {
                return;
            }

            var isBinaryTarget = target.SqlDataTypeOption is SqlDataTypeOption.Binary or SqlDataTypeOption.VarBinary;
            var isUnicodeTarget = target.SqlDataTypeOption is SqlDataTypeOption.NChar or SqlDataTypeOption.NVarChar;
            if (!CutsAtTheUnspecifiedLength(sourceType, isBinaryTarget, isUnicodeTarget))
            {
                return;
            }

            var category = Parsing.SqlDataTypeMapper.Map(target.SqlDataTypeOption) ?? SqlTypeCategory.VarChar;
            var finding = new WriteLossFinding(
                null, conversion, WriteLossKind.LengthTruncation, new SqlType(category, UnspecifiedConversionLength), sourceType,
                sourcePath, node.StartLine, node.StartColumn, Site: WriteLossTarget.ExplicitConversion);
            if (isBinaryTarget || sourceType.IsStringFamily)
            {
                AddWhereALongerValueCanArrive(finding, source, UnspecifiedConversionLength);
                return;
            }

            WriteLossFindings.Add(finding);
        }

        private const int DateOnlyTextLength = 11;

        private static int? StyledDateTimeLength(SqlTypeCategory category, int style) => style switch
        {
            9 or 109 or 130 => 26,
            131 => 25,
            13 or 113 => 24,
            21 or 25 or 121 => 23,
            126 or 127 => category == SqlTypeCategory.SmallDateTime ? 19 : 23,
            22 => 20,
            0 or 100 or 20 or 120 => 19,
            14 or 114 => 12,
            _ => null,
        };

        private void CheckStyledTextConversion(
            ScalarExpression node, string conversion, DataTypeReference dataType, ScalarExpression source, ScalarExpression style, ModuleWalker walker)
        {
            if (ReferencedName(source) is not { } name
                || style is not IntegerLiteral styleLit
                || !int.TryParse(styleLit.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var styleCode))
            {
                return;
            }

            var target = Parsing.SqlTypeReferenceResolver.Resolve(dataType, columnCollation: null, catalog.TypeAliases, unsizedStringOrBinaryDefaultLength: UnspecifiedConversionLength);
            var operand = ResolveOperand(source, walker.CurrentScopeChain(), walker);
            if (target is not { IsStringFamily: true, IsMax: false, Length: { } targetLength }
                || OperandType(operand) is not { } sourceType)
            {
                return;
            }

            int? requiredLength = null;
            if (sourceType.IsBinaryFamily)
            {
                if (styleCode is 1 or 2)
                {
                    if (sourceType.IsMax)
                    {
                        requiredLength = int.MaxValue;
                    }
                    else if (sourceType.Length is { } binaryLen)
                    {
                        requiredLength = styleCode == 1 ? binaryLen * 2 + 2 : binaryLen * 2;
                    }
                }
            }
            else if (sourceType.Category is SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime)
            {
                requiredLength = StyledDateTimeLength(sourceType.Category, styleCode);
                if (targetLength <= DateOnlyTextLength && styleCode is not (14 or 114))
                {
                    requiredLength = null;
                }
            }

            if (requiredLength > targetLength)
            {
                WriteLossFindings.Add(new WriteLossFinding(
                    null, name, WriteLossKind.LengthTruncation, target, sourceType, sourcePath, node.StartLine, node.StartColumn,
                    Confidence: FindingConfidence.High, Site: WriteLossTarget.ExplicitConversion));
            }
        }

        private void CheckUnstyledTextConversion(
            ScalarExpression node, string conversion, DataTypeReference dataType, ScalarExpression source, ModuleWalker walker)
        {
            if (ReferencedName(source) is not { } name)
            {
                return;
            }

            var target = Parsing.SqlTypeReferenceResolver.Resolve(dataType, columnCollation: null, catalog.TypeAliases, unsizedStringOrBinaryDefaultLength: UnspecifiedConversionLength);
            var operand = ResolveOperand(source, walker.CurrentScopeChain(), walker);
            if (target is not { IsStringFamily: true } || OperandType(operand) is not { } sourceType)
            {
                return;
            }

            if (Rules.WriteLossClassifier.IntegerOverflowsToAsterisk(target, sourceType))
            {
                WriteLossFindings.Add(new WriteLossFinding(
                    null, conversion, WriteLossKind.LengthTruncation, target, sourceType, sourcePath, node.StartLine, node.StartColumn,
                    Confidence: FindingConfidence.Low, Site: WriteLossTarget.ExplicitConversion));
            }
            else if (Rules.WriteLossClassifier.DefaultTextFormDropsDigits(sourceType)
                && !(sourceType.Category == SqlTypeCategory.DateTime && target is { IsMax: false, Length: <= DateOnlyTextLength }))
            {
                var column = operand as PredicateOperand.Column;
                WriteLossFindings.Add(new WriteLossFinding(
                    column?.TableQualifiedName, column?.ColumnName ?? name, WriteLossKind.TextConversionPrecisionLoss, target, sourceType,
                    sourcePath, node.StartLine, node.StartColumn, Confidence: FindingConfidence.Low, Site: WriteLossTarget.ExplicitConversion));
            }
        }

        private void AddWhereALongerValueCanArrive(WriteLossFinding finding, ScalarExpression source, int limit)
        {
            if (source is VariableReference variable)
            {
                _lengthCandidates.Add((finding, variable.Name, limit, _valueLengths));
                return;
            }

            WriteLossFindings.Add(finding);
        }

        private const int UnspecifiedConversionLength = 30;

        private const int FixedTextLengthOfDateTimeOffset = 27;

        private const int DefaultTemporalScale = 7;

        private static bool CutsAtTheUnspecifiedLength(SqlType source, bool isBinaryTarget, bool isUnicodeTarget)
        {
            if (isBinaryTarget)
            {
                return source.IsBinaryFamily && (source.IsMax || source.Length > UnspecifiedConversionLength);
            }

            if (source.IsBinaryFamily)
            {
                return source.IsMax || source.Length > UnspecifiedConversionLength * (isUnicodeTarget ? 2 : 1);
            }

            if (source.Category == SqlTypeCategory.DateTimeOffset)
            {
                return FixedTextLengthOfDateTimeOffset + (source.Scale ?? DefaultTemporalScale) > UnspecifiedConversionLength;
            }

            return source.IsStringFamily && (source.IsMax || source.IsLegacyLob || source.Length > UnspecifiedConversionLength);
        }

        public void OnEnterFetchCursorStatement(FetchCursorStatement node, ModuleWalker walker)
        {
            _currentWriteStatement = node;

            var name = node.Cursor?.Name?.Value;
            if (name is null || node.IntoVariables is not { Count: > 0 } intoVariables
                || !_cursorSelectSourcesByName.TryGetValue(name, out var sources))
            {
                return;
            }

            var count = Math.Min(intoVariables.Count, sources.Count);
            for (var i = 0; i < count; i++)
            {
                var variableName = intoVariables[i].Name;
                if (!_variables.TryGetValue(variableName, out var targetType) || targetType is not { } target)
                {
                    continue;
                }

                var (sourceType, source) = sources[i];
                _valueLengths.Record(variableName, [LengthTerm.OfType(sourceType)]);
                EmitAssignment(new AssignmentSite(WriteLossTarget.Variable, null, variableName, target, sourceType, source));
            }
        }

        private List<(SqlType? Type, TSqlFragment Source)>? CombineCursorBranchSources()
        {
            var branches = _pendingCursorBranchOrder.Select(branch => _collectedCursorBranches.GetValueOrDefault(branch)).ToList();
            if (branches.Count == 0 || branches.Any(b => b is null))
            {
                return null;
            }

            var width = branches.Min(b => b!.Count);
            var combinedSources = new List<(SqlType?, TSqlFragment)>(width);
            for (var position = 0; position < width; position++)
            {
                var column = branches.Select(b => b![position]).ToList();
                if (column.Count == 1)
                {
                    combinedSources.Add((column[0].Type, column[0].Source));
                    continue;
                }

                var typed = column.Where(source => source.Expression is not NullLiteral).ToList();
                var combined = typed.Count == 0 ? null : ExpressionTypeInferencer.MergeBranchTypes(typed.Select(source => source.Type));
                combinedSources.Add((combined, typed.Count == 0 ? column[0].Source : typed[0].Source));
            }

            return combinedSources;
        }

        public void OnEnterDeclareVariableStatement(DeclareVariableStatement node, ModuleWalker walker)
        {
            _currentWriteStatement = node;

            foreach (var declaration in node.Declarations)
            {
                var targetType = SqlTypeReferenceResolver.Resolve(declaration.DataType, columnCollation: null, catalog.TypeAliases);
                _variables[declaration.VariableName.Value] = targetType;
                _valueLengths.Declare(declaration.VariableName.Value, targetType);

                if (declaration.Value is { } sourceExpression && targetType is { } resolvedTargetType)
                {
                    EmitResolvedAssignment(WriteLossTarget.Variable, tableQualifiedName: null, declaration.VariableName.Value, resolvedTargetType, sourceExpression, walker);
                }
            }
        }

        public void OnEnterBooleanNotExpression(BooleanNotExpression node, ModuleWalker walker) => _negated = !_negated;

        public void OnLeaveBooleanNotExpression(BooleanNotExpression node, ModuleWalker walker) => _negated = !_negated;

        public void OnEnterOperandPosition(TSqlFragment node, ModuleWalker walker)
        {
            _positionStack.Push(_position);
            _position = _position == PredicatePosition.Seekable ? PredicatePosition.SuppressedOperand : PredicatePosition.NotSeekable;
        }

        public void OnLeaveOperandPosition(TSqlFragment node, ModuleWalker walker) => _position = _positionStack.Pop();

        private (bool, HashSet<string>) BeginStatementOptimizerHints(IList<OptimizerHint> hints)
        {
            var previous = (_statementHasOptionRecompile, _statementOptimizeForVariables);
            _statementHasOptionRecompile = hints.Any(h => h.HintKind == OptimizerHintKind.Recompile)
                && !hints.OfType<OptimizeForOptimizerHint>().Any(h => h.IsForUnknown || h.Pairs.Any(pair => pair.IsForUnknown));
            _statementOptimizeForVariables = new HashSet<string>(
                hints.OfType<OptimizeForOptimizerHint>()
                    .SelectMany(h => h.Pairs)
                    .Where(pair => pair.Value is not null && !pair.IsForUnknown && pair.Variable is not null)
                    .Select(pair => pair.Variable.Name),
                StringComparer.OrdinalIgnoreCase);
            return previous;
        }

        private void EndStatementOptimizerHints() =>
            (_statementHasOptionRecompile, _statementOptimizeForVariables) = _statementRecompileStack.Pop();

        private bool SkipIfNotSeekable(TSqlFragment node)
        {
            if (_position == PredicatePosition.Seekable)
            {
                return false;
            }

            if (_position == PredicatePosition.SuppressedOperand)
            {
                ledger.Record(AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, OperandPositionConstructKind, OperandPositionLedgerReason);
            }

            return true;
        }

        private void AnalyzeInsertWriteLoss(InsertSpecification spec, ModuleWalker walker)
        {
            var table = ResolveWriteTargetTable(spec.Target, walker);
            if (table is null)
            {
                ledger.Record(
                    AnalysisPass.Predicates, sourcePath, spec.Target.StartLine, spec.Target.StartColumn,
                    WriteTargetConstructKind, "INSERT target does not resolve to a known table - write-loss analysis skipped");
                return;
            }

            var targetColumns = ResolveInsertTargetColumns(spec.Columns, table);

            switch (spec.InsertSource)
            {
                case ValuesInsertSource values:
                    AnalyzeValuesInsertSource(values, targetColumns, table.QualifiedName, walker);
                    return;

                case SelectInsertSource { Select: { } selectSource }
                    when DmlWriteTargetResolver.FlattenInsertBranches(selectSource) is { } branches
                         && branches.All(b => b.SelectElements.All(e => e is SelectScalarExpression or SelectStarExpression)):
                    _pendingInsertBranches.Clear();
                    _pendingInsertBranches.UnionWith(branches);
                    _pendingInsertBranchOrder.Clear();
                    _pendingInsertBranchOrder.AddRange(branches);
                    _collectedInsertBranches.Clear();
                    _pendingInsertTargetColumns = targetColumns;
                    _pendingInsertTargetTable = table.QualifiedName;
                    return;

                case ExecuteInsertSource { Execute.ExecutableEntity: ExecutableProcedureReference { ProcedureReference.ProcedureReference.Name: { } calleeName } } execSource
                    when !table.QualifiedName.StartsWith('#')
                         && catalog.TryGetProcedureResultColumns(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(calleeName)), out var resultTypes)
                         && resultTypes.Count == targetColumns.Count:
                    AnalyzeInsertExecWriteLoss(execSource, targetColumns, resultTypes, table.QualifiedName);
                    return;

                default:
                    ledger.Record(
                        AnalysisPass.Predicates, sourcePath, spec.StartLine, spec.StartColumn,
                        WriteSourceConstructKind, $"INSERT source of kind '{spec.InsertSource.GetType().Name}' is not analyzed for write-loss - only a plain VALUES list or a single non-UNION SELECT with an explicit scalar select list is");
                    return;
            }
        }

        private CatalogTable? ResolveWriteTargetTable(TableReference target, ModuleWalker walker)
        {
            var table = DmlWriteTargetResolver.FindTable(target, walker.CurrentProcScope, catalog);

            if (table is null && target is NamedTableReference named && walker.CurrentProcScope is not null
                && callerScopeByCalleeScope is not null
                && callerScopeByCalleeScope.TryGetValue(walker.CurrentProcScope, out var callerScopes))
            {
                table = FromScopeResolver.TryResolveFromCallerScopes(catalog, catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(named.SchemaObject)), callerScopes);
            }

            return table;
        }

        private List<CatalogColumn?> ResolveInsertTargetColumns(IList<ColumnReferenceExpression> columns, CatalogTable table)
        {
            var resolved = DmlWriteTargetResolver.InsertColumns(columns, table, catalog.IdentifierComparer);
            foreach (var (columnRef, column) in columns.Zip(resolved))
            {
                if (column is null)
                {
                    ledger.Record(
                        AnalysisPass.Predicates, sourcePath, columnRef.StartLine, columnRef.StartColumn,
                        WriteTargetConstructKind, $"INSERT target column '{columnRef.MultiPartIdentifier.Identifiers[^1].Value}' does not resolve on table '{table.QualifiedName}' - write-loss analysis skipped for this column");
                }
            }

            return resolved;
        }

        private void AnalyzeValuesInsertSource(ValuesInsertSource values, List<CatalogColumn?> targetColumns, string targetTableQualifiedName, ModuleWalker walker)
        {
            var scopeChain = walker.CurrentScopeChain();
            foreach (var columnValues in values.RowValues.Select(row => row.ColumnValues))
            {
                var count = Math.Min(columnValues.Count, targetColumns.Count);
                for (var i = 0; i < count; i++)
                {

                    if (targetColumns[i]?.Type is not { } targetType || columnValues[i] is DefaultLiteral)
                    {
                        continue;
                    }

                    var sourceExpression = columnValues[i];
                    var sourceType = OperandType(ResolveOperand(sourceExpression, scopeChain, walker));
                    EmitAssignment(new AssignmentSite(WriteLossTarget.Column, targetTableQualifiedName, targetColumns[i]!.Name, targetType, sourceType, sourceExpression, scopeChain, walker));
                }
            }
        }

        private List<InsertSourceColumn>? CollectSelectListSources(IList<SelectElement> selectElements, ScopeChain scopeChain, ModuleWalker walker)
        {
            var columns = new List<InsertSourceColumn>();
            foreach (var element in selectElements)
            {
                switch (element)
                {
                    case SelectScalarExpression scalar:
                        columns.Add(new InsertSourceColumn(OperandType(ResolveOperand(scalar.Expression, scopeChain, walker)), scalar.Expression, scalar.Expression, scopeChain, walker));
                        break;

                    case SelectStarExpression star:
                        if (ExpandStarColumns(star, scopeChain) is not { } expanded)
                        {
                            return null;
                        }

                        columns.AddRange(expanded.Select(column => new InsertSourceColumn(
                            ColumnProvenanceAnalysis.TryGetScalarType(column.Provenance), star, null, scopeChain, walker)));
                        break;

                    default:
                        return null;
                }
            }

            return columns;
        }

        private void AnalyzeInsertBranches(IReadOnlyList<CatalogColumn?> targetColumns, string targetTableQualifiedName)
        {
            var branches = _pendingInsertBranchOrder
                .Select(branch => _collectedInsertBranches.GetValueOrDefault(branch))
                .ToList();
            if (branches.Count == 0 || branches.Any(b => b is null))
            {
                return;
            }

            var width = branches.Min(b => b!.Count);
            for (var position = 0; position < Math.Min(width, targetColumns.Count); position++)
            {
                if (targetColumns[position] is not { Type: { } targetType } targetColumn)
                {
                    continue;
                }

                var sources = branches.Select(b => b![position]).ToList();
                if (sources.Count == 1)
                {
                    EmitInsertAssignment(targetTableQualifiedName, targetColumn.Name, targetType, sources[0].Type, sources[0]);
                    continue;
                }

                var typed = sources.Where(source => source.Expression is not NullLiteral).ToList();
                if (typed.Count == 0)
                {
                    continue;
                }

                var combined = ExpressionTypeInferencer.MergeBranchTypes(typed.Select(source => source.Type));
                if (combined is null)
                {
                    continue;
                }

                if (EmitInsertAssignment(targetTableQualifiedName, targetColumn.Name, targetType, combined, typed[0]))
                {
                    continue;
                }

                foreach (var source in typed)
                {
                    EmitInsertAssignment(targetTableQualifiedName, targetColumn.Name, combined, source.Type, source);
                }
            }
        }

        private void AnalyzeInsertExecWriteLoss(
            ExecuteInsertSource source, List<CatalogColumn?> targetColumns, IReadOnlyList<SqlType?> resultTypes, string targetTableQualifiedName)
        {
            for (var position = 0; position < targetColumns.Count; position++)
            {
                if (targetColumns[position] is { Type: { } targetType } targetColumn)
                {
                    EmitAssignment(new AssignmentSite(
                        WriteLossTarget.Column, targetTableQualifiedName, targetColumn.Name, targetType, resultTypes[position], source));
                }
            }
        }

        private bool EmitInsertAssignment(string targetTableQualifiedName, string targetColumnName, SqlType targetType, SqlType? sourceType, InsertSourceColumn source) =>
            EmitAssignment(new AssignmentSite(
                WriteLossTarget.Column, targetTableQualifiedName, targetColumnName, targetType, sourceType, source.Source, source.Scope, source.Walker));

        private static IReadOnlyList<ResolvedColumn>? ExpandStarColumns(SelectStarExpression star, ScopeChain scopeChain)
        {
            if (scopeChain.Count == 0)
            {
                return null;
            }

            var (byAlias, ordered) = scopeChain[0];
            if (star.Qualifier is { Count: > 0 } qualifier)
            {
                return byAlias.TryGetValue(qualifier.Identifiers[^1].Value, out var entry) ? [.. entry.Relation.Columns] : null;
            }

            return [.. ordered.SelectMany(entry => entry.Relation.Columns)];
        }

        private void AssignToVariable(string variableName, ScalarExpression source, ModuleWalker walker, WriteLossTarget target = WriteLossTarget.Variable)
        {
            if (_variables.TryGetValue(variableName, out var variableType) && variableType is { } targetType)
            {
                if (source is ColumnReferenceExpression column)
                {
                    _assignedColumnTypes[column] = OperandType(ResolveOperand(column, walker.CurrentScopeChain(), walker));
                }

                EmitResolvedAssignment(target, tableQualifiedName: null, variableName, targetType, source, walker);
            }
        }

        private void EmitResolvedAssignment(
            WriteLossTarget target, string? tableQualifiedName, string name, SqlType targetType, ScalarExpression source, ModuleWalker walker)
        {
            var scopeChain = walker.CurrentScopeChain();
            if (target is WriteLossTarget.Variable or WriteLossTarget.ParameterDefault)
            {
                _valueLengths.Record(name, LengthTerms(source, scopeChain, walker));
            }

            var sourceType = OperandType(ResolveOperand(source, scopeChain, walker));
            EmitAssignment(new AssignmentSite(target, tableQualifiedName, name, targetType, sourceType, source, scopeChain, walker));
        }

        private static SqlType? WithDeclaredDefaultLength(SqlType? type) =>
            type is { Length: null, LengthKnown: true, IsMax: false, Category: SqlTypeCategory.Char or SqlTypeCategory.VarChar
                or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar or SqlTypeCategory.Binary or SqlTypeCategory.VarBinary }
                ? type with { Length = 1 }
                : type;

        private static SqlTypeCategory VariableLengthCategory(bool isBinary, bool isUnicode)
        {
            if (isBinary)
            {
                return SqlTypeCategory.VarBinary;
            }

            return isUnicode ? SqlTypeCategory.NVarChar : SqlTypeCategory.VarChar;
        }

        private bool EmitAssignment(AssignmentSite site)
        {
            Func<ScalarExpression, SqlType?>? operandType = site.Scope is null || site.Walker is null
                ? null
                : leaf => OperandType(ResolveOperand(leaf, site.Scope, site.Walker));
            var targetType = WithDeclaredDefaultLength(site.TargetType);
            if (targetType is not null && (targetType.IsStringFamily || targetType.IsBinaryFamily) && site.Source is ScalarExpression concatenation && operandType is not null
                && Rules.ConcatenationLength.Measure(concatenation, operandType) is { TruncatedLength: { } truncatedLength, IsUnicode: var isUnicode, IsBinary: var isBinary, DependsOnData: var dependsOnData }
                && (targetType.IsMax || targetType.Length >= (targetType.IsUnicodeString ? Rules.ConcatenationLength.UnicodeCap : Rules.ConcatenationLength.NonUnicodeCap)))
            {
                var truncatedCategory = VariableLengthCategory(isBinary, isUnicode);
                WriteLossFindings.Add(new WriteLossFinding(
                    site.TableQualifiedName, site.Name, WriteLossKind.ConcatenationTruncation, targetType,
                    new SqlType(truncatedCategory, truncatedLength),
                    sourcePath, site.Source.StartLine, site.Source.StartColumn,
                    Confidence: dependsOnData ? FindingConfidence.Low : FindingConfidence.High, Site: site.Target));
                return true;
            }

            var kinds = Rules.WriteLossClassifier.ClassifyAll(
                targetType, site.SourceType, site.Source as ScalarExpression,
                isVariableTarget: site.Target.IsSilentTarget() || IsAnsiWarningsOffForCurrentStatement, operandType, catalog.DefaultCollation, catalog.CompatibilityLevel);
            var reported = false;
            foreach (var kind in kinds)
            {
                if (!site.Target.IsOracleVerified(kind))
                {
                    continue;
                }

                if (Rules.WriteLossClassifier.RaisesUnderNumericRoundAbort(kind, site.TargetType, site.SourceType!)
                    && IsNumericRoundAbortOnAt(site.Source))
                {
                    continue;
                }

                WriteLossFindings.Add(new WriteLossFinding(
                    site.TableQualifiedName, site.Name, kind, site.TargetType, site.SourceType!,
                    sourcePath, site.Source.StartLine, site.Source.StartColumn, Site: site.Target));
                reported = true;
            }

            return reported;
        }

        public void OnBooleanComparisonExpression(BooleanComparisonExpression node, ModuleWalker walker)
        {
            RecordNumericUse(node, walker);

            if (walker.IsDeadPredicate(node))
            {
                ledger.Record(AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, ModuleWalker.NormalizationEliminatedConstructKind, ModuleWalker.NormalizationEliminatedLedgerReason);
                return;
            }

            var operatorText = ToOperatorText(node.ComparisonType);
            if (operatorText is null)
            {
                ledger.Record(AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, "comparison operator", $"unrecognized comparison operator '{node.ComparisonType}'");
                return;
            }

            TryAddFinding(node.FirstExpression, node.SecondExpression, _negated ? Negate(operatorText) : operatorText, node, walker);
        }

        public void OnBooleanTernaryExpression(BooleanTernaryExpression node, ModuleWalker walker)
        {
            if (node.TernaryExpressionType is not (BooleanTernaryExpressionType.Between or BooleanTernaryExpressionType.NotBetween))
            {
                return;
            }

            if (walker.IsDeadPredicate(node))
            {
                ledger.Record(AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, ModuleWalker.NormalizationEliminatedConstructKind, ModuleWalker.NormalizationEliminatedLedgerReason);
                return;
            }

            var isNotBetween = (node.TernaryExpressionType == BooleanTernaryExpressionType.NotBetween) ^ _negated;
            TryAddFinding(node.FirstExpression, node.SecondExpression, isNotBetween ? "<" : ">=", node, walker);
            TryAddFinding(node.FirstExpression, node.ThirdExpression, isNotBetween ? ">" : "<=", node, walker);
        }

        public void OnDistinctPredicate(DistinctPredicate node, ModuleWalker walker)
        {
            if (!node.IsNot || _negated)
            {
                return;
            }

            if (walker.IsDeadPredicate(node))
            {
                ledger.Record(AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, ModuleWalker.NormalizationEliminatedConstructKind, ModuleWalker.NormalizationEliminatedLedgerReason);
                return;
            }

            TryAddFinding(node.FirstExpression, node.SecondExpression, "=", node, walker);
        }

        public void OnLikePredicate(LikePredicate node, ModuleWalker walker)
        {
            CheckLikePatternRange(node, walker);

            if (walker.IsDeadPredicate(node))
            {
                ledger.Record(AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, ModuleWalker.NormalizationEliminatedConstructKind, ModuleWalker.NormalizationEliminatedLedgerReason);
                return;
            }

            if (node.NotDefined || _negated)
            {
                if (walker.CurrentScopeChain().Count > 0)
                {
                    _recordEncryptedOnly = true;
                    try
                    {
                        TryAddFinding(node.FirstExpression, node.SecondExpression, "LIKE", node, walker);
                    }
                    finally
                    {
                        _recordEncryptedOnly = false;
                    }
                }

                if (walker.CurrentScopeChain().Count > 0 && _position == PredicatePosition.Seekable)
                {
                    ledger.Record(AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, NonSeekableOperatorConstructKind, "NOT LIKE is not sargable regardless of type match - not attributed to a type-conversion verdict");
                }
                else if (_position == PredicatePosition.SuppressedOperand)
                {
                    ledger.Record(AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, OperandPositionConstructKind, OperandPositionLedgerReason);
                }

                return;
            }

            TryAddFinding(node.FirstExpression, node.SecondExpression, "LIKE", node, walker);
        }

        public void OnInPredicate(InPredicate node, ModuleWalker walker)
        {
            if (walker.IsDeadPredicate(node))
            {
                ledger.Record(AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, ModuleWalker.NormalizationEliminatedConstructKind, ModuleWalker.NormalizationEliminatedLedgerReason);
                return;
            }

            var scopeChain = walker.CurrentScopeChain();
            if (scopeChain.Count == 0)
            {
                RecordOutsideFromScope(node, [node.Expression, .. node.Values]);
                return;
            }

            if (SkipIfNotSeekable(node))
            {
                return;
            }

            var isNotIn = node.NotDefined ^ _negated;
            if (isNotIn && node.Subquery is not null)
            {
                AnalyzeNotInSubquery(node, scopeChain, walker);
                return;
            }

            _currentPredicateFragment = node;
            if (ResolvePredicateOperand(node.Expression, scopeChain, walker) is not PredicateOperand.Column column)
            {

                return;
            }

            var otherType = node.Subquery is not null
                ? ResolveInSubqueryType(node.Subquery, walker)
                : CombineListElementTypes(node.Values, scopeChain, walker);

            if (otherType is null)
            {
                ledger.Record(AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, "IN predicate", "list contains a non-literal/unresolvable element, or the subquery's output column type could not be resolved");
                return;
            }

            if (!isNotIn && node.Values is [VariableReference only]
                && ResolvePredicateOperand(only, scopeChain, walker) is { } single)
            {
                TryAddFilteredIndexParameterMismatchFinding(column, single, "IN", node, walker);
            }

            var inOperator = isNotIn ? "NOT IN" : "IN";
            var verdict = VerdictClassifier.Classify(column.Type, otherType, operatorText: inOperator, compatibilityLevel: catalog.CompatibilityLevel);
            RecordEncryptedInList(column, node, isNotIn, otherType, walker);
            Findings.Add(new TypedPredicateFinding(verdict, column, new PredicateOperand.Value(otherType), inOperator, sourcePath, node.StartLine, node.StartColumn));
        }

        private void RecordEncryptedInList(PredicateOperand.Column column, InPredicate node, bool isNotIn, SqlType otherType, ModuleWalker walker)
        {
            var encryption = catalog.Find(column.TableQualifiedName, walker.CurrentProcScope)?.FindColumn(column.ColumnName, catalog.IdentifierComparer)?.EncryptionType ?? SilentScan.Core.Catalog.ColumnEncryptionType.None;
            if (encryption == SilentScan.Core.Catalog.ColumnEncryptionType.None)
            {
                return;
            }

            var allLiterals = node.Subquery is null && node.Values.All(value => value is Literal);
            var allVariables = node.Subquery is null && node.Values.All(value => value is VariableReference);
            EncryptedOperands? operands = allLiterals || allVariables ? EncryptedColumnVerdict.Describe(encryption, column.Type, otherType, isNotIn ? "<>" : "=") : null;
            EncryptedSites.Add(new EncryptedSite(Findings.Count, node, operands, allLiterals, false));
        }

        public void OnSubqueryComparisonPredicate(SubqueryComparisonPredicate node, ModuleWalker walker)
        {
            if (walker.IsDeadPredicate(node))
            {
                ledger.Record(AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, ModuleWalker.NormalizationEliminatedConstructKind, ModuleWalker.NormalizationEliminatedLedgerReason);
                return;
            }

            var scopeChain = walker.CurrentScopeChain();
            if (scopeChain.Count == 0)
            {
                RecordOutsideFromScope(node, node.Expression);
                return;
            }

            if (SkipIfNotSeekable(node))
            {
                return;
            }

            var isAnyEquals = node.SubqueryComparisonPredicateType == SubqueryComparisonPredicateType.Any && node.ComparisonType == BooleanComparisonType.Equals;
            var isAllNotEquals = node.SubqueryComparisonPredicateType == SubqueryComparisonPredicateType.All
                && node.ComparisonType is BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation;

            if (_negated || (!isAnyEquals && !isAllNotEquals))
            {
                ledger.Record(AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, "subquery comparison predicate", $"'{node.ComparisonType} {node.SubqueryComparisonPredicateType}' is not modeled - only '= ANY/SOME' and '<> ALL' are (the IN/NOT IN equivalents)");
                return;
            }

            if (isAllNotEquals)
            {

                ledger.Record(AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, NonSeekableOperatorConstructKind, "<> ALL is not sargable regardless of type match - not attributed to a type-conversion verdict");
                return;
            }

            _currentPredicateFragment = node;
            if (ResolvePredicateOperand(node.Expression, scopeChain, walker) is not PredicateOperand.Column column)
            {
                return;
            }

            var otherType = ResolveInSubqueryType(node.Subquery, walker);
            if (otherType is null)
            {
                ledger.Record(AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, "subquery comparison predicate", "the subquery's output column type could not be resolved");
                return;
            }

            var verdict = VerdictClassifier.Classify(column.Type, otherType, operatorText: "IN", compatibilityLevel: catalog.CompatibilityLevel);
            Findings.Add(new TypedPredicateFinding(verdict, column, new PredicateOperand.Value(otherType), "IN", sourcePath, node.StartLine, node.StartColumn));
        }

        private static string? ToOperatorText(BooleanComparisonType comparisonType) =>
            Normalization.CmpOpHelper.ToOperatorText(comparisonType);

        private static string Negate(string operatorText) => operatorText switch
        {
            "=" => "<>",
            "<>" => "=",
            ">" => "<=",
            "<" => ">=",
            ">=" => "<",
            "<=" => ">",
            "!<" => "<",
            "!>" => ">",
            _ => operatorText,
        };

        private void RecordParameters(IList<ProcedureParameter> parameters)
        {
            foreach (var parameter in parameters)
            {
                _variables[parameter.VariableName.Value] = SqlTypeReferenceResolver.Resolve(parameter.DataType, columnCollation: null, catalog.TypeAliases);
                _formalParameterNames.Add(parameter.VariableName.Value);
            }
        }

        private static ScalarExpression UnwrapParentheses(ScalarExpression expression) =>
            SilentScan.Core.Common.AstUnwrap.Scalar(expression);

        private void RecordOutsideFromScope(TSqlFragment node, params ScalarExpression[] operands)
        {
            if (!operands.Any(BaseColumnResolver.ContainsColumnReferenceOutsideSubqueries))
            {
                return;
            }

            ledger.Record(
                AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, "comparison outside FROM scope",
                "a column reference appears where no FROM scope is in effect - its type cannot be resolved");
        }

        private void TryAddFinding(ScalarExpression first, ScalarExpression second, string operatorText, TSqlFragment node, ModuleWalker walker)
        {
            var scopeChain = walker.CurrentScopeChain();
            if (scopeChain.Count == 0)
            {

                RecordOutsideFromScope(node, first, second);
                return;
            }

            if (SkipIfNotSeekable(node))
            {
                return;
            }

            _currentPredicateFragment = node;
            var left = ResolvePredicateOperand(first, scopeChain, walker);
            var right = ResolvePredicateOperand(second, scopeChain, walker);

            if (left is PredicateOperand.Column leftColumn && right is PredicateOperand.Column rightColumn)
            {

                if (Rules.VerdictClassifier.HasGenuineCollationMismatch(leftColumn.Type, rightColumn.Type))
                {
                    return;
                }

                if (operatorText == "<>")
                {
                    ledger.Record(AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, NonSeekableOperatorConstructKind, "<> between two columns plans as a scan with a residual filter even when the types match, so a type clash loses no seek - not attributed to a type-conversion verdict");
                    return;
                }

                AddFinding(leftColumn, rightColumn, operatorText, node, walker);
                AddFinding(rightColumn, leftColumn, operatorText, node, walker);
                return;
            }

            PredicateOperand.Column? column;
            PredicateOperand? other;
            if (left is PredicateOperand.Column singleLeftColumn)
            {
                (column, other) = (singleLeftColumn, right);
            }
            else if (right is PredicateOperand.Column singleRightColumn)
            {
                (column, other) = (singleRightColumn, left);
            }
            else
            {
                (column, other) = (null, null);
            }

            if (column is null || other is null)
            {
                RecordNoColumnOperand(first, second, node, scopeChain);
                return;
            }

            AddFinding(column, other, operatorText, node, walker);
        }

        private void RecordNoColumnOperand(ScalarExpression first, ScalarExpression second, TSqlFragment node, ScopeChain scopeChain)
        {
            var columnSides = new[] { first, second }.OfType<ColumnReferenceExpression>().ToList();
            if (columnSides.Count > 0)
            {
                var unresolved = columnSides
                    .Where(c => ScalarExpressionResolver.ResolveColumnReference(c, scopeChain, sourcePath, ledger: null, catalog) is ColumnProvenance.Unknown)
                    .Select(c => string.Join('.', c.MultiPartIdentifier.Identifiers.Select(i => i.Value)))
                    .ToList();
                if (unresolved.Count > 0)
                {
                    ledger.Record(
                        AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, UnresolvedColumnComparisonConstructKind,
                        $"column reference ({string.Join(", ", unresolved)}) failed to resolve to a real column (most commonly an unresolved FROM-scope alias) - not the benign no-column-operand shape");
                }

                return;
            }

            if (node is BooleanComparisonExpression comparison
                && LiteralComparisonFolder.TryFoldComparison(first, second, comparison.ComparisonType) is { } truth)
            {
                ledger.Record(
                    AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, FoldableLiteralComparisonConstructKind,
                    $"both sides are literals (optionally with one level of arithmetic) provably {(truth ? "always true" : "always false")} - not an arbitrary unresolvable comparison");
                return;
            }

            var operandsWithColumns = new[] { first, second }.Where(BaseColumnResolver.ContainsColumnReference).ToList();
            if (operandsWithColumns.All(NonSargablePredicateScanner.CoversComparisonSide))
            {
                return;
            }

            ledger.Record(
                AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, NoColumnOperandConstructKind,
                "neither side of this comparison resolved to a real column - most commonly both sides are expressions (e.g. a column wrapped in COALESCE/CASE/NULLIF/IIF compared to a literal)");
        }

        private static bool IsComparisonWithNullLiteral(TSqlFragment node) =>
            node is BooleanComparisonExpression { FirstExpression: NullLiteral } or BooleanComparisonExpression { SecondExpression: NullLiteral };

        private void AddFinding(PredicateOperand.Column column, PredicateOperand other, string operatorText, TSqlFragment node, ModuleWalker walker)
        {
            var otherIsLiteral = other is PredicateOperand.Value { IsLiteral: true };
            var otherType = other is PredicateOperand.Value value ? value.Type : ((PredicateOperand.Column)other).Type;
            var (verdict, unknownReason) = VerdictClassifier.ClassifyWithReason(column.Type, otherType, otherIsLiteral, operatorText, otherIsColumn: other is PredicateOperand.Column, compatibilityLevel: catalog.CompatibilityLevel);
            var encryption = catalog.Find(column.TableQualifiedName, walker.CurrentProcScope)?.FindColumn(column.ColumnName, catalog.IdentifierComparer)?.EncryptionType ?? SilentScan.Core.Catalog.ColumnEncryptionType.None;
            if (_recordEncryptedOnly && encryption == SilentScan.Core.Catalog.ColumnEncryptionType.None)
            {
                return;
            }

            if (encryption != SilentScan.Core.Catalog.ColumnEncryptionType.None && !IsComparisonWithNullLiteral(node))
            {
                var isLiteral = other is PredicateOperand.Value { IsLiteral: true };
                var isVariable = other is PredicateOperand.Value { VariableName: not null } or PredicateOperand.Value { IsFormalParameter: true };
                EncryptedOperands? operands = isLiteral || isVariable ? EncryptedColumnVerdict.Describe(encryption, column.Type, otherType, operatorText) : null;
                EncryptedSites.Add(new EncryptedSite(Findings.Count, node, operands, isLiteral, _recordEncryptedOnly));
            }

            Findings.Add(new TypedPredicateFinding(
                verdict, column, other, operatorText, sourcePath, node.StartLine, node.StartColumn,
                UnknownReason: unknownReason,
                PredicateFragmentText: _currentPredicateFragment is { } fragment ? Common.FragmentTextRenderer.Render(fragment) : null,
                Fingerprint: TypedPredicateFindingIdentity.ComputeFingerprint(column, other, operatorText)));

            if (_recordEncryptedOnly)
            {
                return;
            }

            RecordColumnPinnedByValue(column, other, operatorText, node);
            if (verdict == Verdict.SeekPreserved
                && operatorText == "="
                && other is PredicateOperand.Value
                && node is BooleanExpression equality
                && _whereEqualityScopes.TryPeek(out var enclosing)
                && enclosing.TopLevelConjuncts.Contains(equality))
            {
                enclosing.SeekingEqualities.Add((column.TableQualifiedName, column.ColumnName));
            }

            TryAddUnderLengthParameterFinding(column, other, otherIsLiteral, operatorText, node);
            TryAddAnsiPaddingMismatchFinding(column, other, operatorText, node, walker);
            TryAddLocalVariablePredicateFinding(column, other, operatorText, node);
            TryAddFilteredIndexParameterMismatchFinding(column, other, operatorText, node, walker);
        }

        private void RecordColumnPinnedByValue(PredicateOperand.Column column, PredicateOperand other, string operatorText, TSqlFragment node)
        {
            if (operatorText == "="
                && other is PredicateOperand.Value
                && node is BooleanExpression comparison
                && _whereEqualityScopes.TryPeek(out var scope)
                && scope.TopLevelConjuncts.Contains(comparison))
            {
                scope.PinnedByValue.Add((column.TableQualifiedName, column.ColumnName));
            }
        }

        private void TryAddLocalVariablePredicateFinding(PredicateOperand.Column column, PredicateOperand other, string operatorText, TSqlFragment node)
        {
            if (_statementHasOptionRecompile
                || column.TableQualifiedName.StartsWith('@')
                || other is not PredicateOperand.Value { VariableName: { } variableName, IsFormalParameter: false }
                || _statementOptimizeForVariables.Contains(variableName)
                || IsUniqueSingleColumnEquality(column, operatorText))
            {
                return;
            }

            var finding = new LocalVariablePredicateFinding(
                column.TableQualifiedName, column.ColumnName, column.Indexed, column.Depth,
                variableName, operatorText, sourcePath, node.StartLine, node.StartColumn);
            LocalVariablePredicateFindings.Add(finding);

            if (operatorText == "="
                && node is BooleanExpression comparison
                && _whereEqualityScopes.TryPeek(out var scope)
                && scope.TopLevelConjuncts.Contains(comparison))
            {
                scope.Equalities.Add((finding, column.TableQualifiedName, column.ColumnName));
            }
        }

        private bool IsUniqueSingleColumnEquality(PredicateOperand.Column column, string operatorText) =>
            operatorText == "="
            && catalog.Find(column.TableQualifiedName) is { } table
            && table.Indexes.Any(index =>
                index.IsUnique
                && SeekPrefixWalker.SeeksEveryKey(index, key => catalog.IdentifierComparer.Equals(key, column.ColumnName)));

        private static ColumnReferenceExpression? TriggerColumnReference(TSqlFragment node) => node switch
        {
            BooleanComparisonExpression comparison =>
                FilteredIndexLiterals.Unwrap(comparison.FirstExpression) as ColumnReferenceExpression
                    ?? FilteredIndexLiterals.Unwrap(comparison.SecondExpression) as ColumnReferenceExpression,
            InPredicate inList => FilteredIndexLiterals.Unwrap(inList.Expression) as ColumnReferenceExpression,
            LikePredicate like => FilteredIndexLiterals.Unwrap(like.FirstExpression) as ColumnReferenceExpression,
            BooleanTernaryExpression ternary => FilteredIndexLiterals.Unwrap(ternary.FirstExpression) as ColumnReferenceExpression,
            _ => null,
        };

        private void TryAddFilteredIndexParameterMismatchFinding(
            PredicateOperand.Column column, PredicateOperand other, string operatorText, TSqlFragment node, ModuleWalker walker)
        {
            if (_statementHasOptionRecompile
                || column.Depth > 0
                || column.ImmediateRelationQualifiedName is not null
                || other is not PredicateOperand.Value { VariableName: { } variableName, IsFormalParameter: var isFormalParameter }
                || TriggerColumnReference(node) is not { } reference
                || catalog.Find(column.TableQualifiedName, walker.CurrentProcScope) is not { } table
                || table.FindColumn(column.ColumnName, catalog.IdentifierComparer) is not { } filterColumn)
            {
                return;
            }

            var scopeChain = walker.CurrentScopeChain();
            if (!ScalarExpressionResolver.IsDirectTableColumn(reference, scopeChain, column.TableQualifiedName, catalog))
            {
                return;
            }

            var qualifiers = reference.MultiPartIdentifier.Identifiers;
            var instanceQualifier = qualifiers.Count > 1 ? qualifiers[^2].Value : null;
            var conjuncts = settings.PredicateBlocks.ConjunctsAround(node);
            foreach (var index in FilteredIndexesOf(table).Where(i => i.Filter.Columns.ContainsKey(filterColumn.Name)))
            {
                var resolver = new QueryFilterColumnResolver(
                    table, index.Filter, instanceQualifier,
                    c => ScalarExpressionResolver.ResolveColumnReference(c, scopeChain, sourcePath, ledger: null, catalog), catalog.IdentifierComparer);
                if (new FilteredIndexImplication(index.Filter, resolver, catalog.IdentifierComparer).IsBlockedByParameter(conjuncts, node, filterColumn.Name))
                {
                    FilteredIndexParameterMismatchFindings.Add(new FilteredIndexParameterMismatchFinding(
                        column.TableQualifiedName, column.ColumnName, index.Name, index.FilterDefinition,
                        variableName, isFormalParameter, operatorText, sourcePath, node.StartLine, node.StartColumn));
                }
            }
        }

        private void TryAddUnderLengthParameterFinding(
            PredicateOperand.Column column, PredicateOperand other, bool otherIsLiteral, string operatorText, TSqlFragment node)
        {
            if (otherIsLiteral || other is not PredicateOperand.Value { Type: { } otherType, IsDerivedType: false } value
                || Rules.ParameterLengthClassifier.ClassifyUnderLength(column.Type, otherType) is not { } result)
            {
                return;
            }

            var changesRangeOrPatternShape = Rules.ParameterLengthClassifier.ChangesRangeOrPatternShape(operatorText);

            var finding = new UnderLengthParameterFinding(
                column.TableQualifiedName, column.ColumnName, result.ColumnLength, result.OtherLength, result.IsImplicitDefault,
                operatorText, changesRangeOrPatternShape, sourcePath, node.StartLine, node.StartColumn,
                VariableName: value.VariableName);
            var sources = value.IsFormalParameter ? null : _variableSources;
            _underLengthCandidates.Add((finding, sources, otherType));
        }

        private bool EverySourceFits(UnderLengthParameterFinding finding, VariableSourceCollector? sources, SqlType declaredType)
        {
            if (sources is null
                || finding.VariableName is not { } name
                || !sources.TryGetSources(name, out var longestLiteral, out var columns))
            {
                return false;
            }

            var declaredLength = declaredType.Length ?? 1;
            return longestLiteral <= declaredLength
                && columns.All(c => _assignedColumnTypes.GetValueOrDefault(c) is { IsMax: false, Length: { } length } type
                    && type.Category == declaredType.Category
                    && length <= declaredLength);
        }

        private void TryAddAnsiPaddingMismatchFinding(PredicateOperand.Column column, PredicateOperand other, string operatorText, TSqlFragment node, ModuleWalker walker)
        {
            if (operatorText != "LIKE"
                || column.Type is not { Category: SqlTypeCategory.VarChar or SqlTypeCategory.Char }
                || other is not PredicateOperand.Value { IsLiteral: true, LiteralText: { } literalText }
                || !LiteralEndsWithSignificantWhitespace(literalText))
            {
                return;
            }

            var catalogColumn = catalog.Find(column.TableQualifiedName, walker.CurrentProcScope)?.FindColumn(column.ColumnName, catalog.IdentifierComparer);
            if (catalogColumn is not { IsAnsiPadded: false }
                || column.Type.Category == SqlTypeCategory.Char && !catalogColumn.IsNullable)
            {
                return;
            }

            AnsiPaddingMismatchFindings.Add(new AnsiPaddingMismatchFinding(
                column.TableQualifiedName, column.ColumnName, literalText, sourcePath, node.StartLine, node.StartColumn));
        }

        private static bool LiteralEndsWithSignificantWhitespace(string literalText)
        {
            var firstQuote = literalText.IndexOf('\'');
            var lastQuote = literalText.LastIndexOf('\'');
            if (firstQuote < 0 || lastQuote <= firstQuote)
            {
                return false;
            }

            var content = literalText[(firstQuote + 1)..lastQuote];
            if (content.Length == 0 || content[^1] != ' ')
            {
                return false;
            }

            var trimmedLeadingPercent = content.TrimStart('%');
            return trimmedLeadingPercent != " ";
        }

        private PredicateOperand ResolvePredicateOperand(ScalarExpression expression, ScopeChain scopeChain, ModuleWalker walker)
        {
            expression = UnwrapParentheses(expression);

            var previous = _directPredicateOperand;
            _directPredicateOperand = expression as ColumnReferenceExpression;
            try
            {
                return WithExplicitCollation(expression, ResolveOperand(expression, scopeChain, walker));
            }
            finally
            {
                _directPredicateOperand = previous;
            }
        }

        private static PredicateOperand WithExplicitCollation(ScalarExpression expression, PredicateOperand operand) =>
            expression is PrimaryExpression { Collation.Value: { } collationName } && operand is PredicateOperand.Value { Type: { IsStringFamily: true } type } value
                ? value with { Type = type with { Collation = new Collation(collationName, CollationSource.ExplicitCollateClause) } }
                : operand;

        private PredicateOperand ResolveOperand(ScalarExpression expression, ScopeChain scopeChain, ModuleWalker walker)
        {
            switch (expression)
            {
                case ColumnReferenceExpression columnRef:
                    return ResolveColumnOperand(columnRef, scopeChain, walker);

                case VariableReference variableRef:
                    return new PredicateOperand.Value(
                        _variables.GetValueOrDefault(variableRef.Name), VariableName: variableRef.Name,
                        IsFormalParameter: _formalParameterNames.Contains(variableRef.Name));

                case Literal literal:
                    return new PredicateOperand.Value(TypeInference.LiteralTypeResolver.Resolve(literal), IsLiteral: true, Rules.LiteralTextRenderer.Render(literal));

                case GlobalVariableExpression globalVariable:
                    return ResolveGlobalVariableOperand(globalVariable) with { IsDerivedType = true };

                case ParameterlessCall parameterless
                    when TypeInference.BuiltinFunctionTypeResolver.ResolveParameterlessCall(parameterless.ParameterlessCallType) is { } parameterlessType:
                    return new PredicateOperand.Value(parameterlessType, IsDerivedType: true);

                case FunctionCall functionCall:
                    return ResolveFunctionCallOperand(functionCall, scopeChain, walker) with { IsDerivedType = true };

                case CastCall castCall:
                    return ResolveCastOrConvertOperand(castCall.DataType, castCall.Parameter, scopeChain, walker);

                case ConvertCall convertCall:
                    return ResolveCastOrConvertOperand(convertCall.DataType, convertCall.Parameter, scopeChain, walker);

                case TryCastCall tryCast:
                    return ResolveCastOrConvertOperand(tryCast.DataType, tryCast.Parameter, scopeChain, walker);

                case TryConvertCall tryConvert:
                    return ResolveCastOrConvertOperand(tryConvert.DataType, tryConvert.Parameter, scopeChain, walker);

                case ScalarSubquery scalarSubquery:
                    return new PredicateOperand.Value(ResolveInSubqueryType(scalarSubquery, walker), IsDerivedType: true);

                case ParenthesisExpression or UnaryExpression or BinaryExpression or LeftFunctionCall or RightFunctionCall
                    or CoalesceExpression or NullIfExpression or IIfCall
                    or SearchedCaseExpression or SimpleCaseExpression
                    or AtTimeZoneCall or ParseCall or TryParseCall
                    or OdbcFunctionCall or PartitionFunctionCall or IdentityFunctionCall:
                    return new PredicateOperand.Value(
                        ExpressionTypeInferencer.Resolve(expression, e => OperandType(ResolveOperand(e, scopeChain, walker)), catalog.TypeAliases),
                        IsDerivedType: true);

                default:

                    ledger.Record(
                        AnalysisPass.Predicates, sourcePath, expression.StartLine, expression.StartColumn,
                        PredicateOperandConstructKind, $"operand of kind '{expression.GetType().Name}' has no type resolution - resolved Unknown");
                    return new PredicateOperand.Value(Type: null);
            }
        }

        private static SqlType? OperandType(PredicateOperand operand) => operand switch
        {
            PredicateOperand.Value v => v.Type,
            PredicateOperand.Column c => c.Type,
            _ => null,
        };

        private PredicateOperand.Value ResolveGlobalVariableOperand(GlobalVariableExpression globalVariable)
        {
            var type = TypeInference.BuiltinFunctionTypeResolver.ResolveGlobalVariable(globalVariable.Name);
            if (type is null)
            {
                ledger.Record(
                    AnalysisPass.Predicates, sourcePath, globalVariable.StartLine, globalVariable.StartColumn,
                    PredicateOperandConstructKind, $"global variable '{globalVariable.Name}' has no type resolution - resolved Unknown");
            }

            return new PredicateOperand.Value(type);
        }

        private PredicateOperand.Value ResolveFunctionCallOperand(FunctionCall functionCall, ScopeChain scopeChain, ModuleWalker walker)
        {
            var name = functionCall.FunctionName.Value;

            if (ScalarExpressionResolver.TryResolveMethodCall(
                    functionCall, scopeChain, sourcePath,
                    new ScalarExpressionResolver.ScalarTypeContext(Ledger: null, catalog.TypeAliases, catalog, _variables)) is { } methodCall)
            {
                if (methodCall.ResultType is null)
                {
                    ledger.Record(
                        AnalysisPass.Predicates, sourcePath, functionCall.StartLine, functionCall.StartColumn,
                        PredicateOperandConstructKind,
                        $"method '{name}' on a value of type '{methodCall.TargetType?.ToString() ?? "unresolved"}' has no return-type model - resolved Unknown");
                }

                return new PredicateOperand.Value(methodCall.ResultType);
            }

            if (SupplementaryCharacters.NcharResult(name, functionCall.Parameters, catalog.DefaultCollation) is { } ncharType)
            {
                return new PredicateOperand.Value(ncharType);
            }

            if (functionCall.CallTarget is null
                && ExpressionTypeInferencer.Resolve(functionCall, e => OperandType(ResolveOperand(e, scopeChain, walker)), catalog.TypeAliases) is { } builtinType)
            {
                return new PredicateOperand.Value(builtinType);
            }

            var qualifiedName = SchemaObjectNameHelper.QualifyFunctionCall(functionCall);
            if (catalog.TryGetScalarFunctionReturnType(qualifiedName, out var udfType))
            {
                if (udfType is null)
                {
                    ledger.Record(
                        AnalysisPass.Predicates, sourcePath, functionCall.StartLine, functionCall.StartColumn,
                        PredicateOperandConstructKind, $"function '{qualifiedName}' RETURNS type could not be resolved - resolved Unknown");
                }

                return new PredicateOperand.Value(udfType);
            }

            ledger.Record(
                AnalysisPass.Predicates, sourcePath, functionCall.StartLine, functionCall.StartColumn,
                PredicateOperandConstructKind, $"function '{name}' has no return-type resolution - resolved Unknown");

            return new PredicateOperand.Value(Type: null);
        }

        private PredicateOperand.Value ResolveCastOrConvertOperand(
            DataTypeReference dataType, ScalarExpression parameter, ScopeChain scopeChain, ModuleWalker walker)
        {

            var type = Parsing.SqlTypeReferenceResolver.Resolve(dataType, columnCollation: null, catalog.TypeAliases, unsizedStringOrBinaryDefaultLength: 30);
            if (type is null)
            {
                ledger.Record(
                    AnalysisPass.Predicates, sourcePath, parameter.StartLine, parameter.StartColumn,
                    PredicateOperandConstructKind, "CAST/CONVERT target type could not be resolved - resolved Unknown");
                return new PredicateOperand.Value(Type: null);
            }

            if (type.IsStringFamily)
            {
                var innerType = OperandType(ResolveOperand(parameter, scopeChain, walker));

                if (innerType is { IsStringFamily: true, Collation: { } innerCollation })
                {
                    type = type with { Collation = innerCollation };
                }
            }

            return new PredicateOperand.Value(type);
        }

        private SqlType? CombineListElementTypes(IList<ScalarExpression> values, ScopeChain scopeChain, ModuleWalker walker) =>
            ExpressionTypeInferencer.MergeBranchTypes(values.Select(v => OperandType(ResolveOperand(v, scopeChain, walker))));

        private void AnalyzeNotInSubquery(InPredicate node, ScopeChain scopeChain, ModuleWalker walker)
        {
            _currentPredicateFragment = node;
            var outerType = OperandType(ResolvePredicateOperand(node.Expression, scopeChain, walker));
            var columns = QueryExpressionResolver.Resolve(
                node.Subquery.QueryExpression, catalog, resolvedViews, sourcePath, ledger, new QueryResolutionScope(walker.CurrentCteRelations(), walker.CurrentProcScope));

            if (outerType is null || columns.Count != 1 || columns[0].Provenance is not ColumnProvenance.BaseColumn baseColumn)
            {
                ledger.Record(
                    AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, NonSeekableOperatorConstructKind,
                    "NOT IN (subquery) is judged on the subquery's own base column, and either that column or the outer operand type could not be resolved");
                return;
            }

            var tableEntry = catalog.Find(baseColumn.TableQualifiedName, walker.CurrentProcScope);
            var matchedIndex = tableEntry?.FindIndexedColumn(baseColumn.ColumnName, catalog.IdentifierComparer);
            var innerColumn = new PredicateOperand.Column(
                baseColumn.TableQualifiedName, baseColumn.ColumnName, baseColumn.Type, tableEntry is null ? null : matchedIndex is not null,
                baseColumn.Depth, baseColumn, IndexName: matchedIndex?.Name);

            var verdict = VerdictClassifier.Classify(innerColumn.Type, outerType, operatorText: "NOT IN", compatibilityLevel: catalog.CompatibilityLevel);
            Findings.Add(new TypedPredicateFinding(verdict, innerColumn, new PredicateOperand.Value(outerType), "NOT IN", sourcePath, node.StartLine, node.StartColumn));
        }

        private SqlType? ResolveInSubqueryType(ScalarSubquery subquery, ModuleWalker walker)
        {
            var innerCtes = walker.CurrentCteRelations();
            var columns = QueryExpressionResolver.Resolve(subquery.QueryExpression, catalog, resolvedViews, sourcePath, ledger, new QueryResolutionScope(innerCtes, walker.CurrentProcScope));
            if (columns.Count != 1)
            {

                return null;
            }

            return ColumnProvenanceAnalysis.TryGetScalarType(columns[0].Provenance);
        }

        private PredicateOperand ResolveColumnOperand(ColumnReferenceExpression columnRef, ScopeChain scopeChain, ModuleWalker walker)
        {

            var provenance = ScalarExpressionResolver.ResolveColumnReference(columnRef, scopeChain, sourcePath, ledger, catalog);
            var columnName = columnRef.MultiPartIdentifier.Identifiers[^1].Value;

            if (provenance is ColumnProvenance.BaseColumn baseColumn)
            {

                var tableEntry = catalog.Find(baseColumn.TableQualifiedName, walker.CurrentProcScope);
                var matchedIndex = tableEntry?.FindIndexedColumn(baseColumn.ColumnName, catalog.IdentifierComparer);

                bool? indexed = tableEntry is null ? null : matchedIndex is not null;
                var immediateRelation = ScalarExpressionResolver.TryResolveImmediateRelation(columnRef, scopeChain, catalog);
                return new PredicateOperand.Column(
                    baseColumn.TableQualifiedName, baseColumn.ColumnName, baseColumn.Type, indexed, baseColumn.Depth, baseColumn,
                    immediateRelation?.RelationQualifiedName, immediateRelation?.ExposedColumnName, matchedIndex?.Name);
            }

            if (provenance is ColumnProvenance.Declared declared)
            {

                return new PredicateOperand.Column(declared.TableQualifiedName ?? "?", columnName, declared.Type, Indexed: false, declared.Depth, declared);
            }

            if (ColumnProvenanceAnalysis.IsExpressionDerivedBeyondConstants(provenance))
            {
                if (ReferenceEquals(columnRef, _directPredicateOperand))
                {
                    RecordExpressionDerivedFinding(columnName, columnRef, provenance, scopeChain, walker);
                }

                if (ColumnProvenanceAnalysis.TryGetScalarType(provenance) is { } derivedType)
                {
                    return new PredicateOperand.Value(derivedType, IsDerivedType: true);
                }
            }
            else if (provenance is ColumnProvenance.Union union)
            {

                var agreedType = ColumnProvenanceAnalysis.TryGetScalarType(union);
                if (agreedType is not null)
                {
                    return new PredicateOperand.Column("?", columnName, agreedType, Indexed: false, Depth: 0, union);
                }

                ledger.Record(
                    AnalysisPass.Predicates, sourcePath, columnRef.StartLine, columnRef.StartColumn,
                    PredicateOperandConstructKind, $"column '{columnName}' resolves through a UNION view whose branches disagree on type - not eligible for a single verdict, never guessed");
            }

            return new PredicateOperand.Value(Type: null);
        }

        private static (ColumnProvenance.BaseColumn Column, List<ConvertSeekability.ConvertLayer> Layers)? FlattenCastLayers(ColumnProvenance provenance)
        {
            var layers = new List<ConvertSeekability.ConvertLayer>();
            while (provenance is ColumnProvenance.Cast cast)
            {
                layers.Add(new ConvertSeekability.ConvertLayer(cast.ExplicitType, cast.HasStyle, cast.ExplicitCollation, NonLiteralStyle: false));
                provenance = cast.Inner;
            }

            if (provenance is not ColumnProvenance.BaseColumn column)
            {
                return null;
            }

            layers.Reverse();
            return (column, layers);
        }

        private bool ConvertLayersKeepSeek(ColumnProvenance provenance, ModuleWalker walker)
        {
            if (FlattenCastLayers(provenance) is not { } flattened)
            {
                return false;
            }

            var (source, layers) = flattened;
            if (source.Type is not { } sourceType)
            {
                return layers.Count == 1 && HasIndexedCastComputedColumn(source, layers[0]);
            }

            var columnIsNotNull = catalog.Find(source.TableQualifiedName, walker.CurrentProcScope)?.FindColumn(source.ColumnName, catalog.IdentifierComparer) is not { IsNullable: true };
            var remaining = ConvertSeekability.RemoveRedundantLayers(sourceType, columnIsNotNull, layers, catalog.CompatibilityLevel);
            return (remaining.Count == 1 && HasIndexedCastComputedColumn(source, remaining[0]))
                || ConvertSeekability.RemainingLayersKeepSeek(sourceType, columnIsNotNull, remaining, compatibilityLevel: catalog.CompatibilityLevel);
        }

        private bool HasIndexedCastComputedColumn(ColumnProvenance.BaseColumn source, ConvertSeekability.ConvertLayer layer) =>
            ComputedColumnMatcher.HasIndexedMatchingCastComputedColumn(catalog, source.TableQualifiedName, source.ColumnName, layer.Target);

        private void RecordExpressionDerivedFinding(
            string columnName, ColumnReferenceExpression columnRef, ColumnProvenance provenance, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (ConvertLayersKeepSeek(provenance, walker))
            {
                return;
            }

            var underlyingBaseColumns = ColumnProvenanceAnalysis.FindUnderlyingBaseColumns(provenance)
                .Select(bc => new UnderlyingBaseColumn(bc.TableQualifiedName, bc.ColumnName, catalog.Find(bc.TableQualifiedName, walker.CurrentProcScope)?.IsIndexedColumn(bc.ColumnName, catalog.IdentifierComparer) ?? false))
                .ToList();

            if (underlyingBaseColumns.Count == 0)
            {

                ledger.Record(
                    AnalysisPass.Predicates, sourcePath, columnRef.StartLine, columnRef.StartColumn,
                    "expression-derived predicate", $"'{columnName}' is expression-derived but no underlying base column could be traced (e.g. ROW_NUMBER(), a derived-table alias over another expression, an XML shred) - nothing actionable to report");
                return;
            }

            var transformationChain = ColumnProvenanceAnalysis.DescribeTransformationChain(provenance);

            var immediateRelation = ScalarExpressionResolver.TryResolveImmediateRelation(columnRef, scopeChain, catalog);
            var identifiers = columnRef.MultiPartIdentifier.Identifiers;
            var alias = identifiers.Count >= 2 ? identifiers[^2].Value : null;

            ExpressionDerivedFindings.Add(new ExpressionDerivedFinding(
                columnName, sourcePath, columnRef.StartLine, columnRef.StartColumn, transformationChain, underlyingBaseColumns,
                PredicateFragmentText: _currentPredicateFragment is { } fragment ? Common.FragmentTextRenderer.Render(fragment) : null,
                ImmediateRelationQualifiedName: immediateRelation?.RelationQualifiedName,
                ImmediateRelationAlias: immediateRelation is not null ? alias : null,
                Confidence: underlyingBaseColumns.Any(c => c.Indexed) ? FindingConfidence.High : FindingConfidence.Medium));
        }
    }


}
