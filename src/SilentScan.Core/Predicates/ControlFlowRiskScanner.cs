using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates.Normalization;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static partial class ControlFlowRiskScanner
{
    public static IReadOnlyList<ControlFlowRiskFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
    return Harvest(rule);
    }
    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<ControlFlowRiskFinding> Harvest(Rule rule) =>
            [
            .. rule.Findings
                .OrderBy(f => f.Kind)
                .ThenBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];


    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    internal sealed partial class Rule(string sourcePath, DatabaseCatalog catalog) : IModuleRule
    {
        private const int MaxCoveredDomainSpan = 1024;

        private readonly Lazy<Dictionary<(string Table, string Column), List<(string ConstraintName, NumericValueRangeSet Domain)>>> _checkDomains =
            new(() => CheckConstraintPredicateContradictionScanner.Rule.BuildDomains(catalog));

        public List<ControlFlowRiskFinding> Findings { get; } = [];

        private readonly Stack<QuerySpecification> _querySpecifications = new();

        private readonly Dictionary<QuerySpecification, List<CatalogColumn?>> _insertSelectTargets = [];

        private SqlType? _scalarReturnType;
        private bool _inProcedureBody;

        private MergeSpecification? _currentMerge;

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            InspectRepeatedDistinctScans(node, walker);
            InspectRepeatedScalarSubquery(node, walker);
            InspectAggregatesKeptOutOfTheColumnstoreScan(node, walker);
            InspectRepeatedNextValue(node.SelectElements.OfType<SelectScalarExpression>().Select(element => element.Expression), walker);
            InspectRandOverRows(node, walker);
            foreach (var element in node.SelectElements.OfType<SelectScalarExpression>())
            {
                InspectSubqueryColumn(element.Expression as ScalarSubquery, walker);
            }


            InspectForXmlWithoutType(node, walker);
            InspectMaskWithoutColumnTracking(node, walker);
            _querySpecifications.Push(node);
            InspectOrderByAlias(node, scopeChain, walker);
            if (_insertSelectTargets.Remove(node, out var targetColumns))
            {
                InspectIntegerDivisionWrites(targetColumns, [.. node.SelectElements.Select(element => (element as SelectScalarExpression)?.Expression)], walker);
            }
        }

        public void OnBooleanComparisonExpression(BooleanComparisonExpression node, ModuleWalker walker)
        {
            InspectHashFamilyMismatch(node, walker);
            InspectIsNumericFilter(node, walker);
            InspectEmptyStringOperand(node.FirstExpression, node.SecondExpression, walker);
            InspectEmptyStringOperand(node.SecondExpression, node.FirstExpression, walker);
            InspectQuotientAgainstFraction(node.FirstExpression, [node.SecondExpression], walker);
            InspectQuotientAgainstFraction(node.SecondExpression, [node.FirstExpression], walker);

            if (SelfComparedColumnDetector.Detect(node, walker.CurrentScopeChain(), catalog.IdentifierComparer) is not { } hit)
            {
                return;
            }

            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.SubqueryColumnComparedWithItself,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                $"'{hit.ColumnName}' here binds to the subquery's own source, so this comparison compares that column with itself instead of with the enclosing query's '{hit.ColumnName}'.",
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(hit.BareOperand, hit.BareOperand),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(hit.BareOperand),
                ReplacementFragmentText: $"{SqlIdentifier.Bracket(hit.EnclosingQualifier)}.{SqlIdentifier.Bracket(hit.ColumnName)}"));
        }

        private void InspectOrderByAlias(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            foreach (var hit in OrderByAliasDetector.Detect(node, scopeChain, column => ColumnTypeOf(column, walker), catalog.IdentifierComparer))
            {
                var expression = hit.OrderByExpression;
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.OrderByNameBindsToConvertedAlias,
                    CurrentModule(walker), sourcePath, expression.StartLine, expression.StartColumn,
                    OrderByAliasMessage(hit),
                    FindingConfidence.High,
                    RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(expression, expression),
                    FragmentOffsetInModule: walker.OffsetInCurrentModule(expression),
                    ReplacementFragmentText: $"{SqlIdentifier.Bracket(hit.SourceQualifier)}.{SqlIdentifier.Bracket(hit.ColumnName)}"));
            }
        }

        private static string OrderByAliasMessage(OrderByAliasDetector.Hit hit) => hit.Order switch
        {
            AliasOrder.TextOfNumber => $"ORDER BY '{hit.ColumnName}' sorts by the select alias of the same name, which is the {hit.SourceType} column converted to text, not by the column, so the rows come out in text order and not in numeric order.",
            AliasOrder.Decreasing => $"ORDER BY '{hit.ColumnName}' sorts by the select alias of the same name, which reverses the order of the {hit.SourceType} column, not by the column, so the rows come out in the opposite order.",
            AliasOrder.Constant => $"ORDER BY '{hit.ColumnName}' sorts by the select alias of the same name, which is the {hit.SourceType} column multiplied by zero, not by the column, so every row ties and the order is arbitrary.",
            _ => $"ORDER BY '{hit.ColumnName}' sorts by the select alias of the same name, which is the column converted to text, not by the {hit.SourceType} column, so the rows come out in text order.",
        };

        private void InspectRandOverRows(QuerySpecification node, ModuleWalker walker)
        {
            if (node.FromClause is not { TableReferences: var sources } || !sources.Any(source => source is NamedTableReference or QualifiedJoin))
            {
                return;
            }

            var judged = new List<TSqlFragment>();
            if (node.OrderByClause is { } order)
            {
                judged.AddRange(order.OrderByElements);
            }

            if (node.WhereClause is null && node.GroupByClause is null && node.TopRowFilter is null)
            {
                judged.AddRange(node.SelectElements.OfType<SelectScalarExpression>());
            }

            ReportRandOncePerQuery(judged, walker);
        }

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            InspectRepeatedNextValue(node.UpdateSpecification.SetClauses.OfType<AssignmentSetClause>().Select(clause => clause.NewValue), walker);
            var specification = node.UpdateSpecification;
            CollectIgnoredDmlTargetNoLockHints(specification.Target, specification.FromClause);
            if (specification.WhereClause is null && specification.TopRowFilter is null && specification.Target is NamedTableReference)
            {
                ReportRandOncePerQuery(specification.SetClauses.OfType<AssignmentSetClause>(), walker);
            }
        }

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            CollectIgnoredDmlTargetNoLockHints(node.DeleteSpecification.Target, node.DeleteSpecification.FromClause);

        private readonly HashSet<TableHint> _ignoredDmlTargetNoLockHints = [];

        private void CollectIgnoredDmlTargetNoLockHints(TableReference? target, FromClause? fromClause)
        {
            if (target is not NamedTableReference targetNamed || fromClause is null)
            {
                return;
            }

            foreach (var fromTable in EnumerateJoinedTables(fromClause.TableReferences))
            {
                if (IsTargetTableReference(targetNamed, fromTable))
                {
                    foreach (var hint in fromTable.TableHints)
                    {
                        if (hint.HintKind is TableHintKind.NoLock or TableHintKind.ReadUncommitted)
                        {
                            _ignoredDmlTargetNoLockHints.Add(hint);
                        }
                    }
                }
            }
        }

        private static IEnumerable<NamedTableReference> EnumerateJoinedTables(IEnumerable<TableReference> references)
        {
            foreach (var reference in references)
            {
                switch (reference)
                {
                    case NamedTableReference named:
                        yield return named;
                        break;
                    case JoinTableReference join:
                        foreach (var left in EnumerateJoinedTables([join.FirstTableReference]))
                        {
                            yield return left;
                        }

                        foreach (var right in EnumerateJoinedTables([join.SecondTableReference]))
                        {
                            yield return right;
                        }

                        break;
                }
            }
        }

        private bool IsTargetTableReference(NamedTableReference target, NamedTableReference candidate)
        {
            var comparer = catalog.IdentifierComparer;
            if (target.SchemaObject.Identifiers.Count == 1
                && candidate.Alias is { Value: var alias }
                && comparer.Equals(target.SchemaObject.BaseIdentifier.Value, alias))
            {
                return true;
            }

            return candidate.Alias is null
                && (comparer.Equals(SchemaObjectNameHelper.Qualify(target.SchemaObject), SchemaObjectNameHelper.Qualify(candidate.SchemaObject))
                    || (target.SchemaObject.Identifiers.Count == 1
                        && comparer.Equals(target.SchemaObject.BaseIdentifier.Value, candidate.SchemaObject.BaseIdentifier.Value)));
        }

        private void ReportRandOncePerQuery(IEnumerable<TSqlFragment> positions, ModuleWalker walker)
        {
            var finder = new ConstantRandFinder();
            foreach (var position in positions)
            {
                position.Accept(finder);
            }

            foreach (var call in finder.Calls)
            {
                var text = GlobalReadAfterResetDetector.TextOf(call, call);
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.RandSameForEveryRow,
                    CurrentModule(walker), sourcePath, call.StartLine, call.StartColumn,
                    $"'{text}' is computed once for the whole query, so every row receives the same value.",
                    FindingConfidence.High,
                    RewritableFragmentText: text,
                    FragmentOffsetInModule: walker.OffsetInCurrentModule(call),
                    ReplacementFragmentText: "RAND(CHECKSUM(NEWID()))"));
            }
        }

        private sealed class ConstantRandFinder : TSqlFragmentVisitor
        {
            public List<FunctionCall> Calls { get; } = [];

            public override void ExplicitVisit(ScalarSubquery node)
            {
                _ = node;
            }

            public override void Visit(FunctionCall node)
            {
                if (node.CallTarget is null
                    && node.FunctionName.Value.Equals("RAND", StringComparison.OrdinalIgnoreCase)
                    && node.Parameters.All(parameter => parameter is Literal or VariableReference))
                {
                    Calls.Add(node);
                }
            }
        }

        public void OnLeaveQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker) =>
            _querySpecifications.Pop();

        private static string CurrentModule(ModuleWalker walker) => walker.CurrentProcScope ?? "(batch)";

        private const string CryptGenRandomName = "CRYPT_GEN_RANDOM";
        private const string HashBytesName = "HASHBYTES";

        private static readonly HashSet<string> NonDeterministicFunctionNames =
            new(StringComparer.OrdinalIgnoreCase) { "NEWID", "RAND", CryptGenRandomName };

        private NamedTableReference? _currentTable;

        public void OnEnterNamedTableReference(NamedTableReference node, ModuleWalker walker) =>
            _currentTable = node;

        private bool HintIsOnSessionLocalTemporaryTable(TableHint node) =>
            _currentTable is { } table
            && table.TableHints.Contains(node)
            && table.SchemaObject.BaseIdentifier.Value is ['#', not '#', ..];

        public void OnEnterTableHint(TableHint node, ModuleWalker walker)
        {
            if (node.HintKind is TableHintKind.NoLock or TableHintKind.ReadUncommitted
                && !HintIsOnSessionLocalTemporaryTable(node)
                && !_ignoredDmlTargetNoLockHints.Contains(node))
            {
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.DirtyReadIsolationHint,
                    CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                    "NOLOCK/READUNCOMMITTED allows dirty reads of uncommitted, possibly-rolled-back data, and can miss or double-count rows during a concurrent page split.",
                    FindingConfidence.Low));
            }
            else if (node.HintKind == TableHintKind.ReadCommittedLock && catalog.IsReadCommittedSnapshotOn == true
                && !HintIsOnSessionLocalTemporaryTable(node)
                && !_modulesUnderALockingIsolationLevel.Contains(CurrentModule(walker))
                && !HintIsOnAnotherDatabase())
            {
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.ReadCommittedLockRevertsRowVersioning,
                    CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                    "This database has READ_COMMITTED_SNAPSHOT ON, so READ COMMITTED reads are normally row-versioned and non-blocking - the READCOMMITTEDLOCK hint reverts just this one table reference back to blocking/locking reads, silently changing its concurrency behavior relative to the rest of the batch.",
                    FindingConfidence.High));
            }
        }

        private readonly HashSet<string> _modulesUnderALockingIsolationLevel = new(StringComparer.OrdinalIgnoreCase);

        private bool HintIsOnAnotherDatabase()
        {
            if (_currentTable is not { SchemaObject: var name })
            {
                return false;
            }

            if (name.ServerIdentifier is not null
                || name.DatabaseIdentifier is { } database && !catalog.IdentifierComparer.Equals(database.Value, catalog.CurrentDatabaseName))
            {
                return true;
            }

            var resolved = catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(name));
            return catalog.StripSelfReferencingDatabasePrefix(resolved).Count(character => character == '.') > 1;
        }

        public void OnEnterSetTransactionIsolationLevelStatement(SetTransactionIsolationLevelStatement node, ModuleWalker walker)
        {
            if (node.Level is IsolationLevel.RepeatableRead or IsolationLevel.Serializable)
            {
                _modulesUnderALockingIsolationLevel.Add(CurrentModule(walker));
            }
            else
            {
                _modulesUnderALockingIsolationLevel.Remove(CurrentModule(walker));
            }

            if (node.Level == IsolationLevel.ReadUncommitted)
            {
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.DirtyReadIsolationHint,
                    CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                    "SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED allows dirty reads for the rest of the session.",
                    FindingConfidence.Low));
            }
        }

        private readonly HashSet<GlobalVariableExpression> _identityReadsThatCannotDiverge = [];

        public void OnEnterTSqlBatch(TSqlBatch node, ModuleWalker walker)
        {
            _batch = node;
            node.Accept(new IdentityReadCollector(catalog, _identityReadsThatCannotDiverge));
        }

        private TSqlBatch? _batch;

        public void OnEnterLeftFunctionCall(LeftFunctionCall node, ModuleWalker walker)
        {
            if (node.Parameters.Count == 2)
            {
                InspectIntegerArguments("LEFT", [node.Parameters[1]], walker);
            }

            InspectTrailingSpaceSeparator(node, walker);
            InspectUnicodeSurrogateSplit(node, node.Parameters, walker);
        }

        private void InspectUnistrOutOfRangeCodePoint(FunctionCall node, ModuleWalker walker)
        {
            if (node.Parameters.Count is < 1 or > 2 || node.Parameters[0] is not StringLiteral literal)
            {
                return;
            }

            var escapeChar = '\\';
            if (node.Parameters.Count == 2)
            {
                if (node.Parameters[1] is not StringLiteral { Value.Length: 1 } escapeLiteral)
                {
                    return;
                }

                escapeChar = escapeLiteral.Value[0];
            }

            var outOfRange = UnistrEscapeParser.ParseEscapes(literal.Value, escapeChar)
                .Where(e => e.CodePoint > 0x10FFFF)
                .Cast<UnistrEscapeParser.UnicodeEscape?>()
                .FirstOrDefault();
            if (outOfRange is not { } escape)
            {
                return;
            }

            var prefix = literal.IsNational ? "N" : string.Empty;
            var escapeArg = node.Parameters.Count == 2 ? $", {GlobalReadAfterResetDetector.TextOf(node.Parameters[1], node.Parameters[1])}" : string.Empty;
            var replacement = $"UNISTR({prefix}'{escapeChar}+10FFFF'{escapeArg})";
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.UnistrOutOfRangeCodePoint,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                $"UNISTR escape '{escape.Text}' exceeds U+10FFFF and wraps UTF-16 surrogate arithmetic into corrupted characters.",
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(node, node),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                ReplacementFragmentText: replacement));
        }

        private void InspectTrailingSpaceSeparator(ScalarExpression node, ModuleWalker walker)
        {
            if (_batch is null || TrailingSpaceSeparatorDetector.Detect(node, _batch) is not { } hit)
            {
                return;
            }

            var variable = hit.Variable.Name;
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.TrailingSpaceSeparatorCutByLen,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                $"LEN does not count the trailing space of the separator appended to '{variable}', so this removes characters of the data as well as the separator.",
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(hit.Length, hit.Length),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(hit.Length),
                ReplacementFragmentText: $"(LEN({variable} + 'x') - 1)"));
        }

        public void OnEnterGlobalVariableExpression(GlobalVariableExpression node, ModuleWalker walker)
        {
            if (string.Equals(node.Name, "@@IDENTITY", StringComparison.OrdinalIgnoreCase)
                && !_identityReadsThatCannotDiverge.Contains(node))
            {
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.LegacyIdentityIntrinsic,
                    CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                    "@@IDENTITY returns the last identity value inserted in this SESSION across ANY table/scope, including one inserted by a trigger fired as a side effect - prefer SCOPE_IDENTITY() unless that broader semantics is specifically wanted.",
                    FindingConfidence.Medium));
            }
        }

        public void OnEnterGlobalFunctionTableReference(GlobalFunctionTableReference node, ModuleWalker walker)
        {
            InspectSeriesWithVariableBounds(node, walker);
            InspectDescendingTinyintSeries(node, walker);

            if (!node.Name.Value.Equals("GENERATE_SERIES", StringComparison.OrdinalIgnoreCase)
                || node.Parameters.Count != 3
                || LiteralComparisonFolder.TryFoldToNumeric(node.Parameters[0]) is not { } start
                || LiteralComparisonFolder.TryFoldToNumeric(node.Parameters[1]) is not { } stop
                || LiteralComparisonFolder.TryFoldToNumeric(node.Parameters[2]) is not { } step
                || !(start < stop && step < 0 || start > stop && step > 0))
            {
                return;
            }

            EmitRewritable(
                ControlFlowRiskFindingKind.GenerateSeriesAlwaysEmpty, node,
                "GENERATE_SERIES returns no rows when the step points away from the stop value.",
                walker, node,
                $"GENERATE_SERIES({GlobalReadAfterResetDetector.TextOf(node.Parameters[0], node.Parameters[0])}, {GlobalReadAfterResetDetector.TextOf(node.Parameters[1], node.Parameters[1])})");
        }

        private void InspectDescendingTinyintSeries(GlobalFunctionTableReference node, ModuleWalker walker)
        {
            if (!node.Name.Value.Equals("GENERATE_SERIES", StringComparison.OrdinalIgnoreCase)
                || node.Parameters.Count != 2
                || TinyintConstant(node.Parameters[0], walker) is not { } start
                || TinyintConstant(node.Parameters[1], walker) is not { } stop
                || start <= stop)
            {
                return;
            }

            EmitRewritable(
                ControlFlowRiskFindingKind.GenerateSeriesAlwaysEmpty, node,
                "GENERATE_SERIES over descending tinyint bounds without a step returns no rows.",
                walker, node,
                $"GENERATE_SERIES(CAST({GlobalReadAfterResetDetector.TextOf(node.Parameters[0], node.Parameters[0])} AS INT), CAST({GlobalReadAfterResetDetector.TextOf(node.Parameters[1], node.Parameters[1])} AS INT))");
        }

        private decimal? TinyintConstant(ScalarExpression expression, ModuleWalker walker) =>
            UnwrapParens(expression) is CastCall cast && TypeOf(cast, walker) is { Category: SqlTypeCategory.TinyInt }
                ? LiteralComparisonFolder.TryFoldToNumeric(cast.Parameter)
                : null;

        private void InspectSeriesWithVariableBounds(GlobalFunctionTableReference node, ModuleWalker walker)
        {
            if (!node.Name.Value.Equals("GENERATE_SERIES", StringComparison.OrdinalIgnoreCase)
                || node.Parameters.Count < 2
                || node.Parameters[1] is not VariableReference stop
                || _batch is null)
            {
                return;
            }

            var finder = new DeclaredVariableFinder(stop.Name);
            _batch.Accept(finder);
            if (!finder.Declared)
            {
                return;
            }

            if (catalog.CompatibilityLevel is null or >= FirstCompatibilityLevelThatSniffsSeriesBounds)
            {
                var recompiled = new RecompiledStatementFinder(node.StartOffset);
                _batch.Accept(recompiled);
                if (recompiled.Found)
                {
                    return;
                }
            }

            EmitRewritable(
                ControlFlowRiskFindingKind.GenerateSeriesEstimatesFiftyRows, node,
                $"GENERATE_SERIES bounded by the local variable {stop.Name} is estimated at 50 rows however many it returns.",
                walker, stop, "1000000");
        }

        private const int FirstCompatibilityLevelThatSniffsSeriesBounds = 170;

        private sealed class RecompiledStatementFinder(int offset) : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void Visit(StatementWithCtesAndXmlNamespaces node) =>
                Found |= node.StartOffset <= offset && offset < node.StartOffset + node.FragmentLength
                    && node.OptimizerHints.Any(hint => hint.HintKind == OptimizerHintKind.Recompile);

            public override void Visit(ProcedureStatementBody node) =>
                Found |= node.Options.Any(option => option.OptionKind == ProcedureOptionKind.Recompile);
        }

        private sealed class DeclaredVariableFinder(string name) : TSqlFragmentVisitor
        {
            public bool Declared { get; private set; }

            public override void Visit(DeclareVariableElement node) =>
                Declared |= node is not ProcedureParameter && node.VariableName.Value.Equals(name, StringComparison.OrdinalIgnoreCase);
        }

        public void OnEnterSetTextSizeStatement(SetTextSizeStatement node, ModuleWalker walker)
        {
            if (LiteralComparisonFolder.TryFoldToNumeric(node.TextSize) is not { } value
                || decimal.Truncate(value) != value
                || (value != 0m && value >= -1m))
            {
                return;
            }

            EmitRewritable(
                ControlFlowRiskFindingKind.SetTextSizeSilentCap, node,
                "SET TEXTSIZE with 0 or a value below -1 restores the 4096-byte default, so longer values are returned cut off with no error.",
                walker, node, "SET TEXTSIZE -1");
        }

        public void OnEnterUnpivotedTableReference(UnpivotedTableReference node, ModuleWalker walker) =>
            InspectUnpivotedNulls(node, walker);

        private void InspectUnpivotedNulls(UnpivotedTableReference node, ModuleWalker walker)
        {
            if (node.TableReference is not NamedTableReference named
                || catalog.Find(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(named.SchemaObject))) is not { } table
                || !node.InColumns.Any(column =>
                    table.FindColumn(column.MultiPartIdentifier.Identifiers[^1].Value, catalog.IdentifierComparer) is { IsNullable: true }))
            {
                return;
            }

            var names = node.InColumns.Select(column => column.MultiPartIdentifier.Identifiers[^1]).ToList();
            var rows = string.Join(", ", names.Select(name =>
                $"(N'{name.Value.Replace("'", "''", StringComparison.Ordinal)}', {GlobalReadAfterResetDetector.TextOf(name, name)})"));
            var replacement = $"{GlobalReadAfterResetDetector.TextOf(named, named)} CROSS APPLY (VALUES {rows}) AS "
                + $"{GlobalReadAfterResetDetector.TextOf(node.Alias, node.Alias)}"
                + $"({GlobalReadAfterResetDetector.TextOf(node.PivotColumn, node.PivotColumn)}, {GlobalReadAfterResetDetector.TextOf(node.ValueColumn, node.ValueColumn)})";
            EmitRewritable(
                ControlFlowRiskFindingKind.UnpivotDropsNullRows, node,
                "UNPIVOT leaves out every row whose value is NULL, and one of the unpivoted columns is nullable.",
                walker, node, replacement);
        }

        public void OnEnterInsertStatementScope(InsertStatement node, ModuleWalker walker)
        {
            if (node.InsertSpecification.InsertSource is ValuesInsertSource values)
            {
                foreach (var row in values.RowValues)
                {
                    InspectRepeatedNextValue(row.ColumnValues, walker);
                }
            }

            InspectInsertSource(node.InsertSpecification, walker);
            InspectInsertTop(node, walker);
        }

        public void OnEnterMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            _currentMerge = node.MergeSpecification;

        public void OnLeaveMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            _currentMerge = null;

        public void OnEnterInsertMergeAction(InsertMergeAction node, ModuleWalker walker)
        {
            if (_currentMerge is { Target: { } target } && node.Source is { } values
                && DmlWriteTargetResolver.FindTable(target, walker.CurrentProcScope, catalog) is { } table)
            {
                InspectValuesRows(values, DmlWriteTargetResolver.InsertColumns(node.Columns, table, catalog.IdentifierComparer), walker);
            }
        }

        public void OnEnterSelectSetVariable(SelectSetVariable node, ModuleWalker walker) =>
            InspectIntegerDivisionIntoVariable(node.Variable.Name, node.AssignmentKind, node.Expression, walker);

        public void OnEnterReturnStatement(ReturnStatement node, ModuleWalker walker)
        {
            if (_scalarReturnType is { } returnType && node.Expression is { } returned)
            {
                InspectIntegerDivision(FractionalTargetType.Holds(returnType), returned, walker);
                return;
            }

            if (_inProcedureBody && node.Expression is { } procReturned)
            {
                InspectProcedureReturn(node, procReturned, walker);
            }
        }

        private void InspectProcedureReturn(ReturnStatement node, ScalarExpression returned, ModuleWalker walker)
        {
            var expr = UnwrapReturnExpression(returned);
            if (IsExplicitNullReturn(expr))
            {
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.ProcedureReturnCoerced,
                    CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                    "Stored procedure RETURN NULL emits only a severity-10 warning and silently coerces NULL to 0.",
                    FindingConfidence.High,
                    RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(node, node),
                    FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                    ReplacementFragmentText: "RETURN -1"));
                return;
            }

            if (IsFractionalProcedureReturn(expr, walker, out var replacement))
            {
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.ProcedureReturnCoerced,
                    CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                    "Stored procedure RETURN status is always INT, so returning a fractional numeric silently truncates the fractional part.",
                    FindingConfidence.High,
                    RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(node, node),
                    FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                    ReplacementFragmentText: replacement));
            }
        }

        private static ScalarExpression UnwrapReturnExpression(ScalarExpression expr)
        {
            while (true)
            {
                if (expr is ParenthesisExpression parens)
                {
                    expr = parens.Expression;
                    continue;
                }

                if (expr is ScalarSubquery { QueryExpression: QuerySpecification { SelectElements: [SelectScalarExpression { Expression: var inner }] } })
                {
                    expr = inner;
                    continue;
                }

                return expr;
            }
        }

        private static bool IsExplicitNullReturn(ScalarExpression expr) =>
            expr is NullLiteral
            || (expr is CastCall { Parameter: var castArg } && UnwrapReturnExpression(castArg) is NullLiteral)
            || (expr is ConvertCall { Parameter: var convertArg } && UnwrapReturnExpression(convertArg) is NullLiteral);

        private bool IsFractionalProcedureReturn(ScalarExpression expr, ModuleWalker walker, out string replacement)
        {
            replacement = "RETURN 2";
            var unwrapped = expr is UnaryExpression { UnaryExpressionType: UnaryExpressionType.Positive or UnaryExpressionType.Negative, Expression: var inner }
                ? UnwrapReturnExpression(inner)
                : expr;

            if (unwrapped is NumericLiteral num)
            {
                if (!HasNonZeroFraction(num.Value))
                {
                    return false;
                }

                if (decimal.TryParse(num.Value, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var dec))
                {
                    var truncated = (int)Math.Truncate(expr is UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative } ? -dec : dec);
                    replacement = truncated == 0 ? "RETURN 1" : "RETURN 0";
                }
                return true;
            }

            if (unwrapped is RealLiteral real)
            {
                return double.TryParse(real.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var approximate)
                    && Math.Abs(approximate - Math.Truncate(approximate)) > 0.0;
            }

            if (unwrapped is MoneyLiteral money)
            {
                return HasNonZeroFraction(money.Value);
            }

            var type = expr switch
            {
                ColumnReferenceExpression column => ColumnTypeOf(column, walker),
                Literal literal => LiteralTypeResolver.Resolve(literal),
                VariableReference variable => TypeOf(variable, walker),
                _ => null,
            };

            if (type is null)
            {
                return false;
            }

            return FractionalTargetType.Holds(type);
        }

        private static bool HasNonZeroFraction(string text)
        {
            var dot = text.IndexOf('.');
            if (dot < 0)
            {
                return false;
            }

            for (var i = dot + 1; i < text.Length; i++)
            {
                if (text[i] is >= '1' and <= '9')
                {
                    return true;
                }
            }

            return false;
        }

        private void InspectInsertSource(InsertSpecification specification, ModuleWalker walker)
        {
            if (DmlWriteTargetResolver.FindTable(specification.Target, walker.CurrentProcScope, catalog) is not { } table)
            {
                return;
            }

            var targetColumns = DmlWriteTargetResolver.InsertColumns(specification.Columns, table, catalog.IdentifierComparer);
            if (specification.InsertSource is ValuesInsertSource values)
            {
                InspectValuesRows(values, targetColumns, walker);
            }
            else if (specification.InsertSource is SelectInsertSource { Select: { } select }
                && DmlWriteTargetResolver.FlattenInsertBranches(select) is { } branches)
            {
                foreach (var branch in branches.Where(branch => branch.SelectElements.All(element => element is SelectScalarExpression)))
                {
                    _insertSelectTargets[branch] = targetColumns;
                }
            }
        }

        private void InspectValuesRows(ValuesInsertSource values, List<CatalogColumn?> targetColumns, ModuleWalker walker)
        {
            foreach (var row in values.RowValues)
            {
                InspectIntegerDivisionWrites(targetColumns, [.. row.ColumnValues], walker);
            }
        }

        private void InspectIntegerDivisionWrites(List<CatalogColumn?> targetColumns, IReadOnlyList<ScalarExpression?> values, ModuleWalker walker)
        {
            for (var i = 0; i < Math.Min(targetColumns.Count, values.Count); i++)
            {
                if (targetColumns[i]?.Type is { } type && values[i] is { } value)
                {
                    InspectIntegerDivision(FractionalTargetType.Holds(type), value, walker);
                }
            }
        }

        private void InspectInsertTop(InsertStatement node, ModuleWalker walker)
        {
            if (node.InsertSpecification is not { TopRowFilter: { Percent: false } top, InsertSource: SelectInsertSource { Select: QuerySpecification { OrderByClause: not null, TopRowFilter: null } } })
            {
                return;
            }

            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.InsertTopIgnoresOrderBy,
                CurrentModule(walker), sourcePath, top.StartLine, top.StartColumn,
                "TOP on the INSERT does not use the SELECT's ORDER BY to choose the rows: any n rows of the source are inserted.",
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(node, node),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                ReplacementFragmentText: TopMovedIntoSelect(node, top, (QuerySpecification)((SelectInsertSource)node.InsertSpecification.InsertSource).Select)));
        }

        private static string TopMovedIntoSelect(InsertStatement insert, TopRowFilter top, QuerySpecification select)
        {
            var tokens = insert.ScriptTokenStream;
            var before = GlobalReadAfterResetDetector.TokenRun(tokens, insert.FirstTokenIndex, top.FirstTokenIndex - 1);
            var between = GlobalReadAfterResetDetector.TokenRun(tokens, top.LastTokenIndex + 1, select.FirstTokenIndex);
            var rest = GlobalReadAfterResetDetector.TokenRun(tokens, select.FirstTokenIndex + 1, insert.LastTokenIndex);
            return $"{before.TrimEnd()}{between} {GlobalReadAfterResetDetector.TextOf(top, top)}{rest}";
        }

        public void OnEnterFunctionCall(FunctionCall node, ModuleWalker walker)
        {
            InspectPairedBuiltinCall(node, walker);
            switch (node.FunctionName.Value.ToUpperInvariant())
            {
                case "SUBSTRING":
                    InspectTrailingSpaceSeparator(node, walker);
                    break;
                case "LAG" or "LEAD":
                    InspectLagLead(node, walker);
                    break;
                case "RADIANS" or "DEGREES":
                    InspectIntegerAngle(node, node.FunctionName.Value, node.Parameters, walker);
                    break;
                case "UPPER" or "LOWER" when node.CallTarget is null:
                    InspectCaseChangeExpansion(node, walker);
                    break;
                case "CHOOSE":
                    InspectChoose(node, walker);
                    break;
                case "SPACE" or "REPLICATE" or "STUFF" when node.CallTarget is null:
                    InspectNullForLiteral(node, node.FunctionName.Value, node.Parameters, walker);
                    break;
                case "ISNULL":
                    _nullReplaced.UnionWith(node.Parameters);
                    break;
                case "UNISTR" when node.CallTarget is null:
                    InspectUnistrOutOfRangeCodePoint(node, walker);
                    break;
                case "GREATEST" or "LEAST" when node.CallTarget is null:
                    InspectBranchMerge(node, [.. node.Parameters], walker);
                    break;
                case "FORMAT" when node.CallTarget is null:
                    InspectFormatString(node, walker);
                    InspectFormatPrecision(node, walker);
                    break;
                case "TODATETIMEOFFSET" when node.Parameters.Count == 2:
                    InspectOffsetRelabel(node, walker);
                    break;
                case "DATEDIFF" or "DATEDIFF_BIG" when node.CallTarget is null && node.Parameters.Count == 3:
                    InspectDateDiffUtcBoundaries(node, walker);
                    break;
                case "RAND" when node.CallTarget is null:
                    InspectRandSeed(node, node.Parameters, walker);
                    break;
                case HashBytesName:
                    InspectHashAlgorithm(node, walker);
                    break;
                case "DATEADD":
                    InspectDayNumberAdded(node, walker);
                    break;
                case "CEILING" or "ROUND":
                    InspectRoundedQuotient(node.FunctionName.Value, node.Parameters, walker);
                    break;
            }
        }

        public void OnEnterOdbcFunctionCall(OdbcFunctionCall node, ModuleWalker walker)
        {
            if (node.Name?.Value is not { } name)
            {
                return;
            }

            switch (name.ToUpperInvariant())
            {
                case "RADIANS" or "DEGREES":
                    InspectIntegerAngle(node, name, node.Parameters, walker);
                    break;
                case "SPACE":
                    InspectNullForLiteral(node, name, node.Parameters, walker);
                    break;
                case "REPEAT":
                    InspectNullForLiteral(node, "REPLICATE", node.Parameters, walker);
                    break;
                case "RAND":
                    InspectRandSeed(node, node.Parameters, walker);
                    break;
                case "CEILING" or "ROUND":
                    InspectRoundedQuotient(name, node.Parameters, walker);
                    break;
            }
        }


        public void OnEnterBinaryExpression(BinaryExpression node, ModuleWalker walker)
        {
            InspectColumnsUpdatedByteOrder(node, walker);
            InspectMoneyProduct(node, walker);
            InspectAverageBesideFraction(node.FirstExpression, node.SecondExpression, node.BinaryExpressionType, walker);
            InspectAverageBesideFraction(node.SecondExpression, node.FirstExpression, node.BinaryExpressionType, walker);

            if (node.BinaryExpressionType is not (BinaryExpressionType.Add or BinaryExpressionType.Subtract)
                || DecimalOperandType(node.FirstExpression, walker) is not { } first
                || DecimalOperandType(node.SecondExpression, walker) is not { } second
                || !(IsSum(node.FirstExpression) || IsSum(node.SecondExpression))
                || ExpressionTypeInferencer.MergeBranchTypes([first, second]) is not { } result
                || !DecimalArithmetic.CutsScale(first, second, result))
            {
                return;
            }

            var scale = Math.Max(first.Scale ?? 0, second.Scale ?? 0);
            var tokens = node.ScriptTokenStream;
            var between = GlobalReadAfterResetDetector.TokenRun(tokens, node.FirstExpression.LastTokenIndex + 1, node.SecondExpression.FirstTokenIndex - 1);
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.AggregateDecimalScaleCut,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                $"The sum of these decimal operands needs more than 38 digits, so SQL Server cuts its scale to {result.Scale} and rounds the extra decimals of the operand with the larger scale away.",
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(node, node),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                ReplacementFragmentText: $"CAST({GlobalReadAfterResetDetector.TextOf(node.FirstExpression, node.FirstExpression)} AS DECIMAL(24, {scale})){between}CAST({GlobalReadAfterResetDetector.TextOf(node.SecondExpression, node.SecondExpression)} AS DECIMAL(24, {scale}))"));
        }

        private static bool IsSum(ScalarExpression expression) =>
            Unwrap(expression) is FunctionCall { OverClause: null } call && call.FunctionName.Value.Equals("SUM", StringComparison.OrdinalIgnoreCase);

        private SqlType? DecimalOperandType(ScalarExpression expression, ModuleWalker walker)
        {
            var operand = Unwrap(expression);
            var type = operand switch
            {
                ColumnReferenceExpression column => ColumnTypeOf(column, walker),
                FunctionCall { OverClause: null, Parameters: [ColumnReferenceExpression argument], UniqueRowFilter: UniqueRowFilter.NotSpecified } call
                    when call.FunctionName.Value.Equals("SUM", StringComparison.OrdinalIgnoreCase) => ColumnTypeOf(argument, walker) is { Category: SqlTypeCategory.Decimal, Scale: { } scale }
                        ? new SqlType(SqlTypeCategory.Decimal, Precision: 38, Scale: scale)
                        : null,
                _ => null,
            };
            return type is { Category: SqlTypeCategory.Decimal, Precision: not null, Scale: not null } ? type : null;
        }

        public void OnEnterCastCall(CastCall node, ModuleWalker walker)
        {
            InspectFloor(node, node.DataType, node.Parameter, walker);
            InspectConversion(node.DataType, node.Parameter, walker);
            InspectBytesAsText(node, node.DataType, node.Parameter, walker);
            InspectUnsizedTextConversion(node, node.DataType, node.Parameter, walker);
            InspectUnsizedDecimalConversion(node, node.DataType, node.Parameter, walker);
        }

        public void OnEnterConvertCall(ConvertCall node, ModuleWalker walker)
        {
            InspectHexText(node, walker);
            InspectUnsizedTextConversion(node, node.DataType, node.Parameter, walker);
            InspectUnsizedDecimalConversion(node, node.DataType, node.Parameter, walker);

            if (node.Style is null)
            {
                InspectFloor(node, node.DataType, node.Parameter, walker);
                InspectBytesAsText(node, node.DataType, node.Parameter, walker);
            }

            InspectConversion(node.DataType, node.Parameter, walker);
        }

        private void InspectConversion(DataTypeReference target, ScalarExpression parameter, ModuleWalker walker)
        {
            InspectIntegerDivision(FractionalTargetType.Holds(target), parameter, walker);
            InspectColonFraction(target, parameter, walker);
        }

        private readonly Dictionary<string, SqlType?> _declaredVariableTypes = new(StringComparer.OrdinalIgnoreCase);

        public void OnEnterProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker)
        {
            _declaredVariableTypes.Clear();
            foreach (var parameter in node.Parameters)
            {
                _declaredVariableTypes[parameter.VariableName.Value] = SqlTypeReferenceResolver.Resolve(parameter.DataType, columnCollation: null, catalog.TypeAliases);
            }

            _inProcedureBody = node is ProcedureStatementBody;
            _scalarReturnType = node is FunctionStatementBody { ReturnType: ScalarFunctionReturnType scalarReturn }
                ? SqlTypeReferenceResolver.Resolve(scalarReturn.DataType, columnCollation: null, catalog.TypeAliases)
                : null;
            InspectNoExecOn(node, walker);
        }

        public void OnLeaveProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker)
        {
            _inProcedureBody = false;
            _scalarReturnType = null;
        }

        public void OnEnterDeclareVariableStatement(DeclareVariableStatement node, ModuleWalker walker)
        {
            foreach (var declaration in node.Declarations)
            {
                var type = SqlTypeReferenceResolver.Resolve(declaration.DataType, columnCollation: null, catalog.TypeAliases);
                _declaredVariableTypes[declaration.VariableName.Value] = type;
                if (declaration.Value is { } initializer && type is not null)
                {
                    InspectIntegerDivision(FractionalTargetType.Holds(type), initializer, walker);
                }
            }
        }

        public void OnEnterSetVariableStatement(SetVariableStatement node, ModuleWalker walker)
        {
            if (node.CursorDefinition is null)
            {
                InspectIntegerDivisionIntoVariable(node.Variable.Name, node.AssignmentKind, node.Expression, walker);
            }
        }

        private void InspectIntegerDivisionIntoVariable(string variableName, AssignmentKind assignment, ScalarExpression? value, ModuleWalker walker)
        {
            if (assignment == AssignmentKind.Equals && value is not null
                && _declaredVariableTypes.TryGetValue(variableName, out var type) && type is not null)
            {
                InspectIntegerDivision(FractionalTargetType.Holds(type), value, walker);
            }
        }

        public void OnEnterAssignmentSetClause(AssignmentSetClause node, ModuleWalker walker)
        {
            InspectCryptoNullOverwrite(node, walker);
            InspectSubqueryColumn(node.NewValue as ScalarSubquery, walker);

            if (node is { Column: { } column, AssignmentKind: AssignmentKind.Equals, NewValue: { } value })
            {
                var context = new ScalarExpressionResolver.ScalarTypeContext(Ledger: null, catalog.TypeAliases, catalog);
                if (ScalarExpressionResolver.ResolveScalarType(column, walker.CurrentScopeChain(), sourcePath, context) is { } type)
                {
                    InspectIntegerDivision(FractionalTargetType.Holds(type), value, walker);
                }
            }
        }

        private void InspectIntegerDivision(bool targetHoldsFraction, ScalarExpression parameter, ModuleWalker walker)
        {
            InspectIntegerAverage(targetHoldsFraction, parameter, walker);

            var context = new ScalarExpressionResolver.ScalarTypeContext(Ledger: null, catalog.TypeAliases, catalog, _declaredVariableTypes);
            if (IntegerDivisionDetector.Detect(parameter, targetHoldsFraction, operand => ScalarExpressionResolver.ResolveScalarType(operand, walker.CurrentScopeChain(), sourcePath, context)) is not { } division)
            {
                return;
            }

            ReportIntegerQuotient(ControlFlowRiskFindingKind.IntegerDivisionConvertedToFraction, division,
                "Both operands of this division are integers, so SQL Server divides them as integers and cuts the fraction before the result is converted to a type that holds one.",
                walker);
        }

        private void InspectRoundedQuotient(string functionName, IList<ScalarExpression> parameters, ModuleWalker walker)
        {
            var isRound = string.Equals(functionName, "ROUND", StringComparison.OrdinalIgnoreCase);
            if (parameters.Count != (isRound ? 2 : 1) || (isRound && parameters[1] is not IntegerLiteral))
            {
                return;
            }

            var context = new ScalarExpressionResolver.ScalarTypeContext(Ledger: null, catalog.TypeAliases, catalog, _declaredVariableTypes);
            if (IntegerDivisionDetector.Detect(parameters[0], targetHoldsFraction: true, operand => ScalarExpressionResolver.ResolveScalarType(operand, walker.CurrentScopeChain(), sourcePath, context)) is not { } division
                || IntegerDivisionDetector.RoundsUpBeforeDividing(division))
            {
                return;
            }

            ReportIntegerQuotient(ControlFlowRiskFindingKind.IntegerQuotientRounded, division,
                $"Both operands of this division are integers, so the fraction is already cut when {functionName.ToUpperInvariant()} sees the quotient and it has nothing left to round.",
                walker);
        }

        private void ReportIntegerQuotient(ControlFlowRiskFindingKind kind, BinaryExpression division, string detail, ModuleWalker walker)
        {
            var numerator = division.FirstExpression;
            var widened = $"CAST({GlobalReadAfterResetDetector.TextOf(numerator, numerator)} AS DECIMAL(38, 6))"
                + GlobalReadAfterResetDetector.TokenRun(division.ScriptTokenStream, numerator.LastTokenIndex + 1, division.LastTokenIndex);
            Findings.Add(new ControlFlowRiskFinding(
                kind,
                CurrentModule(walker), sourcePath, division.StartLine, division.StartColumn,
                detail,
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(division, division),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(division),
                ReplacementFragmentText: widened));
        }

        private void InspectIntegerAverage(bool targetHoldsFraction, ScalarExpression parameter, ModuleWalker walker)
        {
            var context = new ScalarExpressionResolver.ScalarTypeContext(Ledger: null, catalog.TypeAliases, catalog);
            if (IntegerAverageDetector.Detect(parameter, targetHoldsFraction, call => ScalarExpressionResolver.ResolveScalarType(call, walker.CurrentScopeChain(), sourcePath, context)) is not { } average)
            {
                return;
            }

            var argument = average.Parameters[0];
            var text = GlobalReadAfterResetDetector.TextOf(average, average);
            var tokens = average.ScriptTokenStream;
            var widened = GlobalReadAfterResetDetector.TokenRun(tokens, average.FirstTokenIndex, argument.FirstTokenIndex - 1)
                + $"CAST({GlobalReadAfterResetDetector.TextOf(argument, argument)} AS DECIMAL(38, 6))"
                + GlobalReadAfterResetDetector.TokenRun(tokens, argument.LastTokenIndex + 1, average.LastTokenIndex);
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.IntegerAverageConvertedToFraction,
                CurrentModule(walker), sourcePath, average.StartLine, average.StartColumn,
                "AVG of an integer type returns an integer, so the fractional part of the average is already cut before the conversion to a type that holds a fraction.",
                FindingConfidence.High,
                RewritableFragmentText: text,
                FragmentOffsetInModule: walker.OffsetInCurrentModule(average),
                ReplacementFragmentText: widened));
        }

        public void OnEnterExecuteStatement(ExecuteStatement node, ModuleWalker walker)
        {
            InspectProcOutputKeywordOmitted(node, walker);

            var text = node.ExecuteSpecification?.ExecutableEntity switch
            {
                ExecutableStringList { Strings: [StringLiteral only] } => only.Value,
                ExecutableProcedureReference
                {
                    ProcedureReference.ProcedureReference.Name.BaseIdentifier.Value: var name,
                    Parameters: [{ ParameterValue: StringLiteral literal }],
                } when string.Equals(name, "sp_executesql", StringComparison.OrdinalIgnoreCase) => literal.Value,
                _ => null,
            };

            if (text is null || !DynamicSetOnlyString.IsSetOnly(text))
            {
                return;
            }

            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.DynamicSetHasNoEffect,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                "The SET option is changed inside a dynamic batch and restored when that batch ends, so the caller's session is not changed.",
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(node, node),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                ReplacementFragmentText: text.Trim().TrimEnd(';') + ";"));
        }

        private void InspectFloor(ScalarExpression outer, DataTypeReference outerType, ScalarExpression inner, ModuleWalker walker)
        {
            if (outerType is not SqlDataTypeReference { SqlDataTypeOption: SqlDataTypeOption.DateTime or SqlDataTypeOption.SmallDateTime }
                || RoundedDayNumberSource(inner, walker) is not { } source)
            {
                return;
            }

            AddFloorFinding(outer, walker, $"CAST(DATEADD(DAY, DATEDIFF(DAY, 0, {source}), 0) AS {GlobalReadAfterResetDetector.TextOf(outerType, outerType)})");
        }

        private static readonly HashSet<string> HashAlgorithms = new(StringComparer.OrdinalIgnoreCase)
        {
            "MD2", "MD4", "MD5", "SHA", "SHA1", "SHA2_256", "SHA2_512",
        };

        private void InspectHashAlgorithm(FunctionCall node, ModuleWalker walker)
        {
            if (node.CallTarget is not null
                || node.Parameters is not [StringLiteral algorithm, _]
                || HashAlgorithms.Contains(algorithm.Value)
                || algorithm.Value.Trim().Length != algorithm.Value.Length)
            {
                return;
            }

            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.HashBytesUnknownAlgorithm,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                $"'{algorithm.Value}' is not a HASHBYTES algorithm name, so the call returns NULL with no error.",
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(algorithm, algorithm),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(algorithm),
                ReplacementFragmentText: "'SHA2_256'"));
        }

        private readonly HashSet<ScalarExpression> _nullReplaced = [];

        private void InspectNullForLiteral(TSqlFragment node, string functionName, IList<ScalarExpression> parameters, ModuleWalker walker)
        {
            var offending = (functionName.ToUpperInvariant(), parameters) switch
            {
                ("SPACE", [var count]) when IsNegativeLiteral(count) => (count, "0"),
                ("REPLICATE", [_, var count]) when IsNegativeLiteral(count) => (count, "1"),
                ("STUFF", [_, var start, _, _]) when start is IntegerLiteral { Value: "0" } || IsNegativeLiteral(start) => (start, "1"),
                ("STUFF", [_, _, var length, _]) when IsNegativeLiteral(length) => (length, "1"),
                ("STUFF", [var text, IntegerLiteral { Value: var startText } start, _, _])
                    when long.TryParse(startText, out var startValue)
                        && startValue > MaximumStuffInputLength(text, walker) => (start, "1"),
                _ => ((ScalarExpression?)null, ""),
            };

            if (offending.Item1 is not { } literal || _nullReplaced.Contains(node))
            {
                return;
            }

            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.StringBuiltinNullForLiteral,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                $"{functionName.ToUpperInvariant()} returns NULL for the argument {GlobalReadAfterResetDetector.TextOf(literal, literal)}.",
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(literal, literal),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(literal),
                ReplacementFragmentText: offending.Item2));
        }

        private long MaximumStuffInputLength(ScalarExpression text, ModuleWalker walker)
        {
            if (text is StringLiteral literal)
            {
                return literal.Value.Any(char.IsSurrogate) ? long.MaxValue : literal.Value.Length;
            }

            return TypeOf(text, walker) is
            {
                Category: SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar
                    or SqlTypeCategory.Binary or SqlTypeCategory.VarBinary,
                IsMax: false,
                LengthKnown: true,
                Length: { } declared and > 0,
            }
                ? declared
                : long.MaxValue;
        }

        private static bool IsNegativeLiteral(ScalarExpression expression) =>
            expression is UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative, Expression: IntegerLiteral { Value: not "0" } };

        private void InspectMoneyProduct(BinaryExpression node, ModuleWalker walker)
        {
            if (node.BinaryExpressionType != BinaryExpressionType.Multiply
                || node.FirstExpression is Literal && node.SecondExpression is Literal
                || !IsMoneyValue(node.FirstExpression, walker)
                || !IsMoneyValue(node.SecondExpression, walker))
            {
                return;
            }

            var first = GlobalReadAfterResetDetector.TextOf(node.FirstExpression, node.FirstExpression);
            var second = GlobalReadAfterResetDetector.TextOf(node.SecondExpression, node.SecondExpression);
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.MoneyMultiplicationRounded,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                $"The product of the money values {first} and {second} is rounded to four decimals.",
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(node, node),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                ReplacementFragmentText: $"CAST({first} AS DECIMAL(19, 4)) * CAST({second} AS DECIMAL(19, 4))"));
        }

        private bool IsMoneyValue(ScalarExpression expression, ModuleWalker walker) =>
            TypeOf(expression, walker) is { Category: SqlTypeCategory.Money or SqlTypeCategory.SmallMoney };

        private void InspectScopeIdentityReads(IList<TSqlStatement> statements, ModuleWalker walker)
        {
            string? unsetting = null;
            foreach (var statement in statements)
            {
                if (unsetting is not null)
                {
                    ReportScopeIdentityReads(statement, unsetting, walker);
                }

                unsetting = statement switch
                {
                    InsertStatement insert => TableThatLeavesScopeIdentity(insert, walker),
                    SelectStatement or SetVariableStatement or DeclareVariableStatement or UpdateStatement or DeleteStatement or PredicateSetStatement or PrintStatement => unsetting,
                    _ => null,
                };
            }
        }

        private string? TableThatLeavesScopeIdentity(InsertStatement insert, ModuleWalker walker)
        {
            if (DmlWriteTargetResolver.FindTable(insert.InsertSpecification.Target, walker.CurrentProcScope, catalog) is not { Kind: CatalogTableKind.Table } table
                || table.QualifiedName.Contains('#', StringComparison.Ordinal))
            {
                return null;
            }

            var redirected = catalog.TriggerEvents.Any(trigger => trigger.IsInsteadOf && !trigger.IsDisabled
                && trigger.EventTypeDescription.Equals("INSERT", StringComparison.OrdinalIgnoreCase)
                && catalog.IdentifierComparer.Equals(trigger.TableQualifiedName, table.QualifiedName));
            return redirected || !table.Columns.Any(column => column.IsIdentity) ? table.QualifiedName : null;
        }

        private void ReportScopeIdentityReads(TSqlStatement statement, string tableName, ModuleWalker walker)
        {
            var collector = new ScopeIdentityReadCollector();
            statement.Accept(collector);
            foreach (var read in collector.Reads)
            {
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.ScopeIdentityAfterInsertWithoutIdentity,
                    CurrentModule(walker), sourcePath, read.StartLine, read.StartColumn,
                    $"The preceding INSERT into {tableName} generates no identity value in this scope, so SCOPE_IDENTITY does not return its key.",
                    FindingConfidence.High,
                    RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(read, read),
                    FragmentOffsetInModule: walker.OffsetInCurrentModule(read),
                    ReplacementFragmentText: "CAST(1 AS NUMERIC(38, 0))"));
            }
        }

        private sealed class ScopeIdentityReadCollector : TSqlFragmentVisitor
        {
            public List<FunctionCall> Reads { get; } = [];

            public override void Visit(FunctionCall node)
            {
                if (node.FunctionName.Value.Equals("SCOPE_IDENTITY", StringComparison.OrdinalIgnoreCase))
                {
                    Reads.Add(node);
                }
            }
        }

        private static readonly HashSet<string> OpaqueByteFunctions = new(StringComparer.OrdinalIgnoreCase)
        {
            HashBytesName, CryptGenRandomName, "COMPRESS", "ENCRYPTBYKEY", "ENCRYPTBYPASSPHRASE", "ENCRYPTBYCERT", "ENCRYPTBYASYMKEY",
            "MIN_ACTIVE_ROWVERSION",
        };

        private void InspectBytesAsText(ScalarExpression node, DataTypeReference target, ScalarExpression source, ModuleWalker walker)
        {
            if (SqlTypeReferenceResolver.Resolve(target, columnCollation: null, catalog.TypeAliases) is not { IsStringFamily: true }
                || !IsOpaqueBytes(source, walker))
            {
                return;
            }

            var sourceText = GlobalReadAfterResetDetector.TextOf(source, source);
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.OpaqueBytesCastToText,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                $"{sourceText} is reinterpreted as characters, not written as hexadecimal.",
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(node, node),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                ReplacementFragmentText: $"CONVERT({GlobalReadAfterResetDetector.TextOf(target, target)}, CAST({sourceText} AS VARBINARY(8000)), 2)"));
        }

        private bool IsOpaqueBytes(ScalarExpression source, ModuleWalker walker) => source switch
        {
            ParenthesisExpression parenthesis => IsOpaqueBytes(parenthesis.Expression, walker),
            FunctionCall { CallTarget: null } call => OpaqueByteFunctions.Contains(call.FunctionName.Value),
            GlobalVariableExpression global => global.Name.Equals("@@DBTS", StringComparison.OrdinalIgnoreCase),
            ColumnReferenceExpression column => ColumnTypeOf(column, walker) is { Category: SqlTypeCategory.Timestamp },
            _ => false,
        };

        private void InspectHexText(ConvertCall node, ModuleWalker walker)
        {
            if (node.Style is not IntegerLiteral { Value: "1" or "2" } style
                || SqlTypeReferenceResolver.Resolve(node.DataType, columnCollation: null, catalog.TypeAliases, unsizedStringOrBinaryDefaultLength: 30) is not { IsStringFamily: true, IsMax: false, Length: { } length } target
                || ByteLength(node.Parameter, walker) is not { } bytes
                || length >= 2 * bytes + (style.Value == "1" ? 2 : 0))
            {
                return;
            }

            var unicode = target.IsUnicodeString ? "N" : string.Empty;
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.HexTextTruncated,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                $"The hex text of {bytes} bytes needs {2 * bytes + (style.Value == "1" ? 2 : 0)} characters but the target holds {length}.",
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(node, node),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                ReplacementFragmentText: $"CONVERT({unicode}VARCHAR(MAX), {GlobalReadAfterResetDetector.TextOf(node.Parameter, node.Parameter)}, {style.Value})"));
        }

        private int? ByteLength(ScalarExpression source, ModuleWalker walker)
        {
            if (source is FunctionCall { CallTarget: null, Parameters: [StringLiteral algorithm, _] } call
                && call.FunctionName.Value.Equals(HashBytesName, StringComparison.OrdinalIgnoreCase))
            {
                return algorithm.Value.ToUpperInvariant() switch
                {
                    "MD2" or "MD4" or "MD5" => 16,
                    "SHA" or "SHA1" => 20,
                    "SHA2_256" => 32,
                    "SHA2_512" => 64,
                    _ => null,
                };
            }

            if (source is FunctionCall { CallTarget: null, Parameters: [IntegerLiteral count, ..] } random
                && random.FunctionName.Value.Equals("CRYPT_GEN_RANDOM", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(count.Value, System.Globalization.CultureInfo.InvariantCulture, out var requested))
            {
                return requested;
            }

            return TypeOf(source, walker) is { Category: SqlTypeCategory.Binary, Length: { } length } ? length : null;
        }

        private void InspectFormatString(FunctionCall node, ModuleWalker walker)
        {
            if (node.Parameters is not [var value, StringLiteral format, ..]
                || TypeOf(value, walker) is not { } type
                || ValidFormatFor(type.Category, format.Value) is not { } valid)
            {
                return;
            }

            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.FormatReturnsNull,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                $"'{format.Value}' is not a valid format for a {type.Category} value, so FORMAT returns NULL.",
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(format, format),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(format),
                ReplacementFragmentText: $"'{valid}'"));
        }

        private void InspectFormatPrecision(FunctionCall node, ModuleWalker walker)
        {
            if (node.Parameters is not [var value, StringLiteral format, ..]
                || TypeOf(value, walker) is not { } type
                || !NumericCategories.Contains(type.Category)
                || !PrecisionTakenAsCustomRegex().IsMatch(format.Value))
            {
                return;
            }

            EmitRewritable(
                ControlFlowRiskFindingKind.FormatPrecisionTakenAsCustom, node,
                $"'{format.Value}' has a precision above 99, so FORMAT reads it as a custom pattern and prints its characters instead of the number.",
                walker, format, $"'{format.Value[0]}99'");
        }

        [System.Text.RegularExpressions.GeneratedRegex(@"^[CDEFGNPRXcdefgnprx]0*[1-9]\d{2,}\z")]
        private static partial System.Text.RegularExpressions.Regex PrecisionTakenAsCustomRegex();

        private static readonly HashSet<SqlTypeCategory> NumericCategories =
        [
            SqlTypeCategory.TinyInt, SqlTypeCategory.SmallInt, SqlTypeCategory.Int, SqlTypeCategory.BigInt,
            SqlTypeCategory.Decimal, SqlTypeCategory.Money, SqlTypeCategory.SmallMoney, SqlTypeCategory.Float, SqlTypeCategory.Real,
        ];

        private static string? ValidFormatFor(SqlTypeCategory category, string format) =>
            Rules.FormatStringValidity.ReturnsNull(category, format) ? Rules.FormatStringValidity.ValidReplacement(category) : null;

        private void InspectQuotientAgainstFraction(ScalarExpression operand, ScalarExpression[] others, ModuleWalker walker)
        {
            while (operand is ParenthesisExpression parenthesis)
            {
                operand = parenthesis.Expression;
            }

            if (operand is not BinaryExpression { BinaryExpressionType: BinaryExpressionType.Divide }
                || !others.Any(HasFraction)
                || IntegerDivisionDetector.Detect(operand, targetHoldsFraction: true, value => TypeOf(value, walker)) is not { } division)
            {
                return;
            }

            ReportIntegerQuotient(ControlFlowRiskFindingKind.IntegerQuotientComparedWithFraction, division,
                "Both operands of this division are integers, so the fraction is cut before the quotient is compared with a fractional value.",
                walker);
        }

        private static bool HasFraction(ScalarExpression expression) => expression switch
        {
            UnaryExpression unary => HasFraction(unary.Expression),
            NumericLiteral literal => decimal.TryParse(literal.Value, System.Globalization.CultureInfo.InvariantCulture, out var value) && value != decimal.Truncate(value),
            _ => false,
        };

        private void InspectAverageBesideFraction(ScalarExpression average, ScalarExpression other, BinaryExpressionType operation, ModuleWalker walker)
        {
            if (operation is BinaryExpressionType.Multiply or BinaryExpressionType.Add or BinaryExpressionType.Subtract or BinaryExpressionType.Divide
                && other is NumericLiteral or RealLiteral)
            {
                InspectIntegerAverage(targetHoldsFraction: true, average, walker);
            }
        }

        private void InspectHashFamilyMismatch(BooleanComparisonExpression node, ModuleWalker walker)
        {
            if (node.ComparisonType is not (BooleanComparisonType.Equals or BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation)
                || HashCall(node.FirstExpression) is not var (firstAlgorithm, firstInput)
                || HashCall(node.SecondExpression) is not var (secondAlgorithm, secondInput)
                || !firstAlgorithm.Equals(secondAlgorithm, StringComparison.OrdinalIgnoreCase)
                || TypeOf(firstInput, walker) is not { IsStringFamily: true } firstType
                || TypeOf(secondInput, walker) is not { IsStringFamily: true } secondType
                || firstType.IsUnicodeString == secondType.IsUnicodeString)
            {
                return;
            }

            var narrow = firstType.IsUnicodeString ? secondInput : firstInput;
            var text = GlobalReadAfterResetDetector.TextOf(narrow, narrow);
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.HashOfNarrowAndUnicodeTextCompared,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                "One side hashes a varchar value and the other an nvarchar value, so equal text never produces equal hashes.",
                FindingConfidence.High,
                RewritableFragmentText: text,
                FragmentOffsetInModule: walker.OffsetInCurrentModule(narrow),
                ReplacementFragmentText: $"CAST({text} AS NVARCHAR(4000))"));
        }

        private static (string Algorithm, ScalarExpression Input)? HashCall(ScalarExpression expression) =>
            expression is FunctionCall { Parameters: [StringLiteral algorithm, var input] } call
                && call.FunctionName.Value.Equals(HashBytesName, StringComparison.OrdinalIgnoreCase)
                    ? (algorithm.Value, input)
                    : null;

        private void InspectEmptyStringOperand(ScalarExpression literal, ScalarExpression other, ModuleWalker walker)
        {
            if (literal is not StringLiteral { Value: var blankText } || !blankText.All(character => character == ' ')
                || TypeOf(other, walker) is not
                {
                    Category: SqlTypeCategory.Bit or SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt
                        or SqlTypeCategory.Money or SqlTypeCategory.SmallMoney or SqlTypeCategory.Float or SqlTypeCategory.Real
                        or SqlTypeCategory.Date or SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime or SqlTypeCategory.DateTime2
                        or SqlTypeCategory.Time,
                })
            {
                return;
            }

            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.EmptyStringComparedAsZero,
                CurrentModule(walker), sourcePath, literal.StartLine, literal.StartColumn,
                "The empty string is converted to the other operand's type, so it compares as 0 or 1900-01-01 rather than as a blank value.",
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(literal, literal),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(literal),
                ReplacementFragmentText: "NULL"));
        }

        private void InspectOffsetRelabel(FunctionCall node, ModuleWalker walker)
        {
            if (TypeOf(node.Parameters[0], walker) is not { Category: SqlTypeCategory.DateTimeOffset })
            {
                return;
            }

            var value = GlobalReadAfterResetDetector.TextOf(node.Parameters[0], node.Parameters[0]);
            var offset = GlobalReadAfterResetDetector.TextOf(node.Parameters[1], node.Parameters[1]);
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.ToDateTimeOffsetRelabels,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                "The value already has an offset; TODATETIMEOFFSET keeps its clock digits and replaces the offset, which changes the instant.",
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(node, node),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                ReplacementFragmentText: $"SWITCHOFFSET({value}, {offset})"));
        }

        private void InspectDateDiffUtcBoundaries(FunctionCall node, ModuleWalker walker)
        {
            var first = node.Parameters[1];
            var second = node.Parameters[2];
            if (WriteLossClassifier.DatePartName(node.Parameters[0]) is not { } unit
                || !UtcBoundaryUnits.Contains(unit)
                || TypeOf(first, walker) is not { } firstType
                || TypeOf(second, walker) is not { } secondType
                || !IsDateTimeOffsetComparable(firstType.Category)
                || !IsDateTimeOffsetComparable(secondType.Category)
                || (firstType.Category != SqlTypeCategory.DateTimeOffset && secondType.Category != SqlTypeCategory.DateTimeOffset)
                || (KnownOffsetMinutes(first) ?? 0) == 0 && (KnownOffsetMinutes(second) ?? 0) == 0)
            {
                return;
            }

            var firstText = GlobalReadAfterResetDetector.TextOf(first, first);
            var secondText = GlobalReadAfterResetDetector.TextOf(second, second);
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.DateDiffCountsUtcBoundaries,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                "DATEDIFF counts boundaries between DATETIMEOFFSET values in UTC, while DATEPART and DATEADD work on the local parts, so an operand with a non-zero offset can give a count that disagrees with its own local dates.",
                FindingConfidence.Medium,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(node, node),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                ReplacementFragmentText: $"{node.FunctionName.Value}({GlobalReadAfterResetDetector.TextOf(node.Parameters[0], node.Parameters[0])}, CAST({firstText} AS DATETIME2(7)), CAST({secondText} AS DATETIME2(7)))"));
        }

        private static bool IsDateTimeOffsetComparable(SqlTypeCategory category) =>
            category is SqlTypeCategory.DateTimeOffset or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime or SqlTypeCategory.Date;

        private static int? KnownOffsetMinutes(ScalarExpression expression)
        {
            while (expression is ParenthesisExpression parenthesized)
            {
                expression = parenthesized.Expression;
            }

            return expression switch
            {
                FunctionCall { CallTarget: null, Parameters: [_, var offset] } call
                    when call.FunctionName.Value.Equals("TODATETIMEOFFSET", StringComparison.OrdinalIgnoreCase)
                        || call.FunctionName.Value.Equals("SWITCHOFFSET", StringComparison.OrdinalIgnoreCase) => OffsetArgumentMinutes(offset),
                CastCall { DataType: SqlDataTypeReference { SqlDataTypeOption: SqlDataTypeOption.DateTimeOffset }, Parameter: StringLiteral text } => TrailingOffsetMinutes(text.Value),
                ConvertCall { Style: null, DataType: SqlDataTypeReference { SqlDataTypeOption: SqlDataTypeOption.DateTimeOffset }, Parameter: StringLiteral text } => TrailingOffsetMinutes(text.Value),
                _ => null,
            };
        }

        private static int? OffsetArgumentMinutes(ScalarExpression expression) => expression switch
        {
            StringLiteral text => OffsetTextMinutes(text.Value),
            IntegerLiteral number => int.TryParse(number.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minutes) ? minutes : null,
            UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative, Expression: IntegerLiteral number } =>
                int.TryParse(number.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minutes) ? -minutes : null,
            _ => null,
        };

        private static int? TrailingOffsetMinutes(string text) =>
            TrailingOffset.Match(text) is { Success: true } match ? OffsetTextMinutes(match.Value) : null;

        private static int? OffsetTextMinutes(string text)
        {
            if (OffsetText.Match(text) is not { Success: true } match
                || !int.TryParse(match.Groups[2].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var hours)
                || !int.TryParse(match.Groups[3].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minutes))
            {
                return null;
            }

            var total = hours * 60 + minutes;
            return match.Groups[1].Value == "-" ? -total : total;
        }

        private static readonly HashSet<string> UtcBoundaryUnits = new(StringComparer.OrdinalIgnoreCase)
        {
            "YEAR", "YY", "YYYY", "QUARTER", "QQ", "Q", "MONTH", "MM", "M", "DAYOFYEAR", "DY", "Y", "DAY", "DD", "D", "WEEK", "WK", "WW", "WEEKDAY", "DW", "W",
        };

        [System.Text.RegularExpressions.GeneratedRegex(@"^\s*([+-])?(\d{1,2}):(\d{2})\s*$")]
        private static partial System.Text.RegularExpressions.Regex OffsetText { get; }

        [System.Text.RegularExpressions.GeneratedRegex(@"[+-]\d{1,2}:\d{2}\s*$")]
        private static partial System.Text.RegularExpressions.Regex TrailingOffset { get; }

        private void InspectIsNumericFilter(BooleanComparisonExpression node, ModuleWalker walker)
        {
            if (node.ComparisonType != BooleanComparisonType.Equals
                || (IsNumericCall(node.FirstExpression, node.SecondExpression) ?? IsNumericCall(node.SecondExpression, node.FirstExpression)) is not { } argument
                || TypeOf(argument, walker) is not { IsStringFamily: true }
                || argument is not ColumnReferenceExpression)
            {
                return;
            }

            var text = GlobalReadAfterResetDetector.TextOf(argument, argument);
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.IsNumericAcceptsNonNumbers,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                $"ISNUMERIC also accepts currency signs, separators and signs, so this keeps values of '{text}' that are not numbers.",
                FindingConfidence.Medium,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(node, node),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                ReplacementFragmentText: $"TRY_CONVERT(FLOAT, {text}) IS NOT NULL"));
        }

        private static ScalarExpression? IsNumericCall(ScalarExpression call, ScalarExpression other) =>
            other is IntegerLiteral { Value: "1" }
            && call is FunctionCall { CallTarget: null, Parameters: [var argument] } function
            && function.FunctionName.Value.Equals("ISNUMERIC", StringComparison.OrdinalIgnoreCase)
                ? argument
                : null;

        [System.Text.RegularExpressions.GeneratedRegex(@"(\d{1,2}:\d{2}:\d{2}):(\d{1,2})(?![\d:])")]
        private static partial System.Text.RegularExpressions.Regex ColonFraction { get; }

        private void InspectColonFraction(DataTypeReference target, ScalarExpression source, ModuleWalker walker)
        {
            if (source is not StringLiteral literal
                || !ColonFraction.IsMatch(literal.Value)
                || SqlTypeReferenceResolver.Resolve(target, columnCollation: null, catalog.TypeAliases) is not
                {
                    Category: SqlTypeCategory.Time or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset or SqlTypeCategory.DateTime,
                })
            {
                return;
            }

            var text = GlobalReadAfterResetDetector.TextOf(literal, literal);
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.ColonFractionReadAsMilliseconds,
                CurrentModule(walker), sourcePath, literal.StartLine, literal.StartColumn,
                "The digits after the third colon are read as milliseconds, not as a decimal fraction of a second.",
                FindingConfidence.High,
                RewritableFragmentText: text,
                FragmentOffsetInModule: walker.OffsetInCurrentModule(literal),
                ReplacementFragmentText: ColonFraction.Replace(text, "$1.$2")));
        }

        public void OnEnterBulkInsertStatement(BulkInsertStatement node, ModuleWalker walker)
        {
            var table = catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(node.To));
            if (HasInsertTrigger(table))
            {
                ReportBulkInsert(
                    node, walker, BulkInsertOptionKind.FireTriggers, "FIRE_TRIGGERS", ControlFlowRiskFindingKind.BulkInsertSkipsTriggers,
                    $"'{table}' has an insert trigger, which BULK INSERT without FIRE_TRIGGERS does not run.", FindingConfidence.Medium);
            }

            if (HasEnforcedConstraint(table))
            {
                ReportBulkInsert(
                    node, walker, BulkInsertOptionKind.CheckConstraints, "CHECK_CONSTRAINTS", ControlFlowRiskFindingKind.BulkInsertSkipsConstraints,
                    $"'{table}' has CHECK or FOREIGN KEY constraints, which BULK INSERT without CHECK_CONSTRAINTS does not check.", FindingConfidence.High);
            }
        }

        private bool HasInsertTrigger(string table) =>
            catalog.TriggerEvents.Any(trigger => !trigger.IsDisabled
                && trigger.EventTypeDescription.Equals("INSERT", StringComparison.OrdinalIgnoreCase)
                && catalog.IdentifierComparer.Equals(trigger.TableQualifiedName, table));

        private bool HasEnforcedConstraint(string table) =>
            catalog.CheckConstraints.Any(check => !check.IsDisabled && catalog.IdentifierComparer.Equals(check.TableQualifiedName, table))
            || catalog.ForeignKeys.Any(key => !key.IsDisabled && catalog.IdentifierComparer.Equals(key.ParentTableQualifiedName, table));

        private void ReportBulkInsert(
            BulkInsertStatement node, ModuleWalker walker, BulkInsertOptionKind option, string keyword,
            ControlFlowRiskFindingKind kind, string detail, FindingConfidence confidence)
        {
            if (node.Options.Any(present => present.OptionKind == option))
            {
                return;
            }

            var text = GlobalReadAfterResetDetector.TextOf(node, node).TrimEnd();
            var body = text.TrimEnd(';');
            var withOption = (node.Options.Count == 0
                ? $"{body} WITH ({keyword})"
                : $"{body[..body.LastIndexOf(')')]}, {keyword})") + text[body.Length..];
            Findings.Add(new ControlFlowRiskFinding(
                kind,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                detail,
                confidence,
                RewritableFragmentText: text,
                FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                ReplacementFragmentText: withOption));
        }

        private void InspectRandSeed(TSqlFragment node, IList<ScalarExpression> parameters, ModuleWalker walker)
        {
            if (parameters is not [var seed] || !FollowsRowOrder(seed, walker))
            {
                return;
            }

            var seedText = GlobalReadAfterResetDetector.TextOf(seed, seed);
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.RandSequentialSeed,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                $"RAND({seedText}) gives values that rise with the seed, not random values.",
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(node, node),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                ReplacementFragmentText: $"RAND(CHECKSUM(HASHBYTES('SHA2_256', CAST({seedText} AS VARBINARY(8)))))"));
        }

        private bool FollowsRowOrder(ScalarExpression seed, ModuleWalker walker) => seed switch
        {
            ParenthesisExpression parenthesis => FollowsRowOrder(parenthesis.Expression, walker),
            ColumnReferenceExpression column => ColumnTypeOf(column, walker) is { Category: SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt },
            FunctionCall { OverClause: not null } call => call.FunctionName.Value.Equals("ROW_NUMBER", StringComparison.OrdinalIgnoreCase),
            BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add or BinaryExpressionType.Subtract or BinaryExpressionType.Multiply } binary =>
                binary.FirstExpression is IntegerLiteral && FollowsRowOrder(binary.SecondExpression, walker)
                || binary.SecondExpression is IntegerLiteral && FollowsRowOrder(binary.FirstExpression, walker),
            _ => false,
        };

        private void InspectDayNumberAdded(FunctionCall node, ModuleWalker walker)
        {
            if (node.Parameters is [var part, var number, IntegerLiteral { Value: "0" }]
                && WriteLossClassifier.DatePartName(part)?.ToUpperInvariant() is "DAY" or "DD" or "D"
                && RoundedDayNumberSource(number, walker) is { } source)
            {
                AddFloorFinding(node, walker, $"DATEADD(DAY, DATEDIFF(DAY, 0, {source}), 0)");
            }
        }

        private string? RoundedDayNumberSource(ScalarExpression expression, ModuleWalker walker)
        {
            while (expression is ParenthesisExpression parenthesized)
            {
                expression = parenthesized.Expression;
            }

            var (type, source) = expression switch
            {
                CastCall cast => (cast.DataType, cast.Parameter),
                ConvertCall { Style: null } convert => (convert.DataType, convert.Parameter),
                _ => (null, null),
            };

            return (type is SqlDataTypeReference { SqlDataTypeOption: SqlDataTypeOption.Int or SqlDataTypeOption.BigInt } || IsWholeDecimalHoldingDayNumber(type))
                && source is not null
                && TypeOf(source, walker) is { Category: SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime }
                && !WriteLossClassifier.IsProvablyMidnight(source, operand => TypeOf(operand, walker))
                    ? GlobalReadAfterResetDetector.TextOf(source, source)
                    : null;
        }

        private const int SmallestPrecisionHoldingDayNumber = 5;

        private bool IsWholeDecimalHoldingDayNumber(DataTypeReference? type) =>
            type is SqlDataTypeReference { SqlDataTypeOption: SqlDataTypeOption.Decimal or SqlDataTypeOption.Numeric }
            && SqlTypeReferenceResolver.Resolve(type, columnCollation: null, catalog.TypeAliases) is { Category: SqlTypeCategory.Decimal, Scale: 0, Precision: >= SmallestPrecisionHoldingDayNumber };

        private SqlType? TypeOf(ScalarExpression expression, ModuleWalker walker) =>
            ScalarExpressionResolver.ResolveScalarType(
                expression, walker.CurrentScopeChain(), sourcePath,
                new ScalarExpressionResolver.ScalarTypeContext(Ledger: null, catalog.TypeAliases, catalog, _declaredVariableTypes));

        private void AddFloorFinding(ScalarExpression outer, ModuleWalker walker, string replacement) =>
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.DateTimeFloorByIntegerCast,
                CurrentModule(walker), sourcePath, outer.StartLine, outer.StartColumn,
                "Casting a DATETIME to INT rounds to the nearest day, so a time at or after 12:00 gives the next date and this floor-to-date idiom returns the wrong day for every afternoon value.",
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(outer, outer),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(outer),
                ReplacementFragmentText: replacement));

        private void InspectIntegerAngle(TSqlFragment node, string functionName, IList<ScalarExpression> parameters, ModuleWalker walker)
        {
            if (parameters is not [var argument]
                || argument is IntegerLiteral { Value: "0" }
                || TypeOf(argument, walker) is not { Category: SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt or SqlTypeCategory.Money or SqlTypeCategory.SmallMoney } argumentType)
            {
                return;
            }

            var call = GlobalReadAfterResetDetector.TextOf(node, node);
            var argumentText = GlobalReadAfterResetDetector.TextOf(argument, argument);
            var widened = GlobalReadAfterResetDetector.TokenRun(node.ScriptTokenStream, node.FirstTokenIndex, argument.FirstTokenIndex - 1)
                + $"CAST({argumentText} AS FLOAT)"
                + GlobalReadAfterResetDetector.TokenRun(node.ScriptTokenStream, argument.LastTokenIndex + 1, node.LastTokenIndex);
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.IntegerRadiansDegrees,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                argumentType.Category is SqlTypeCategory.Money or SqlTypeCategory.SmallMoney
                    ? $"{functionName.ToUpperInvariant()} of a money value returns money, so digits past four decimal places are dropped."
                    : $"{functionName.ToUpperInvariant()} of an integer returns an integer, so the fractional part of the result is dropped.",
                FindingConfidence.High,
                RewritableFragmentText: call,
                FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                ReplacementFragmentText: $"CAST({widened} AS FLOAT)",
                BaselineFragmentText: $"CAST({call} AS FLOAT)"));
        }

        private const int MaxNonMaxStringBytes = 8000;

        private void InspectCaseChangeExpansion(FunctionCall node, ModuleWalker walker)
        {
            if (node.Parameters is not [var argument]
                || TypeOf(argument, walker) is not { IsNonUnicodeString: true, IsMax: false, Length: { } length, Collation: { IsUtf8: true } collation })
            {
                return;
            }

            var isTurkic = collation.Name.StartsWith("Turkish", StringComparison.OrdinalIgnoreCase)
                || collation.Name.StartsWith("Azeri", StringComparison.OrdinalIgnoreCase);
            var largestResult = isTurkic ? length * 2 : length * 3 / 2;
            if (largestResult <= MaxNonMaxStringBytes)
            {
                return;
            }

            var functionName = node.FunctionName.Value.ToUpperInvariant();
            var call = GlobalReadAfterResetDetector.TextOf(node, node);
            var argumentText = GlobalReadAfterResetDetector.TextOf(argument, argument);
            var widened = GlobalReadAfterResetDetector.TokenRun(node.ScriptTokenStream, node.FirstTokenIndex, argument.FirstTokenIndex - 1)
                + $"CAST({argumentText} AS VARCHAR(MAX))"
                + GlobalReadAfterResetDetector.TokenRun(node.ScriptTokenStream, argument.LastTokenIndex + 1, node.LastTokenIndex);
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.CaseChangeUtf8ExpansionEmpties,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                $"{functionName} of a non-MAX UTF-8 string returns an empty string, with no error, when changing case makes the text longer than 8000 bytes; this value can hold text that does so.",
                FindingConfidence.Medium,
                RewritableFragmentText: call,
                FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                ReplacementFragmentText: $"CAST({widened} AS VARCHAR(MAX))",
                BaselineFragmentText: $"CAST({call} AS VARCHAR(MAX))"));
        }

        private const int UnsizedConversionLength = 30;

        private void InspectUnsizedTextConversion(
            TSqlFragment node, DataTypeReference dataType, ScalarExpression source, ModuleWalker walker)
        {
            if (dataType is not SqlDataTypeReference
                {
                    Parameters.Count: 0,
                    SqlDataTypeOption: SqlDataTypeOption.Char or SqlDataTypeOption.VarChar or SqlDataTypeOption.NChar or SqlDataTypeOption.NVarChar
                        or SqlDataTypeOption.Binary or SqlDataTypeOption.VarBinary,
                } target
                || TypeOf(source, walker) is not { } sourceType
                || !OutgrowsUnsizedTarget(sourceType, target.SqlDataTypeOption))
            {
                return;
            }

            var call = GlobalReadAfterResetDetector.TextOf(node, node);
            var widened = GlobalReadAfterResetDetector.TokenRun(node.ScriptTokenStream, node.FirstTokenIndex, target.LastTokenIndex)
                + "(MAX)"
                + GlobalReadAfterResetDetector.TokenRun(node.ScriptTokenStream, target.LastTokenIndex + 1, node.LastTokenIndex);
            var full = target.SqlDataTypeOption switch
            {
                SqlDataTypeOption.NChar or SqlDataTypeOption.NVarChar => "NVARCHAR(MAX)",
                SqlDataTypeOption.Binary or SqlDataTypeOption.VarBinary => "VARBINARY(MAX)",
                _ => "VARCHAR(MAX)",
            };
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.UnsizedCastCutsText,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                $"Converting to {target.SqlDataTypeOption.ToString().ToUpperInvariant()} with no length keeps only {UnsizedConversionLength} characters or bytes, with no error; the value being converted can be longer.",
                FindingConfidence.Medium,
                RewritableFragmentText: call,
                FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                ReplacementFragmentText: $"CAST({widened} AS {full})",
                BaselineFragmentText: $"CAST({call} AS {full})"));
        }

        private static bool OutgrowsUnsizedTarget(SqlType source, SqlDataTypeOption target)
        {
            var isBinarySource = source.Category is SqlTypeCategory.Binary or SqlTypeCategory.VarBinary;
            var bytesPerCharacter = target is SqlDataTypeOption.NChar or SqlDataTypeOption.NVarChar ? 2 : 1;
            var accepted = target is SqlDataTypeOption.Binary or SqlDataTypeOption.VarBinary
                ? isBinarySource
                : isBinarySource || source.IsStringFamily;
            return accepted
                && (source.IsMax || source.Length > UnsizedConversionLength * (isBinarySource && target is not (SqlDataTypeOption.Binary or SqlDataTypeOption.VarBinary) ? bytesPerCharacter : 1));
        }

        private void InspectUnsizedDecimalConversion(
            TSqlFragment node, DataTypeReference dataType, ScalarExpression source, ModuleWalker walker)
        {
            if (dataType is not SqlDataTypeReference
                {
                    Parameters.Count: 0,
                    SqlDataTypeOption: SqlDataTypeOption.Decimal or SqlDataTypeOption.Numeric,
                } target
                || TypeOf(source, walker) is not { } sourceType
                || !(sourceType.Category is SqlTypeCategory.Money or SqlTypeCategory.SmallMoney or SqlTypeCategory.Float or SqlTypeCategory.Real
                    || sourceType is { Category: SqlTypeCategory.Decimal, Scale: > 0 }))
            {
                return;
            }

            var call = GlobalReadAfterResetDetector.TextOf(node, node);
            var widened = GlobalReadAfterResetDetector.TokenRun(node.ScriptTokenStream, node.FirstTokenIndex, target.LastTokenIndex)
                + "(38, 10)"
                + GlobalReadAfterResetDetector.TokenRun(node.ScriptTokenStream, target.LastTokenIndex + 1, node.LastTokenIndex);
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.UnsizedDecimalDropsFraction,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                "Converting to DECIMAL with no precision and scale means DECIMAL(18,0), so the fraction is rounded away with no error.",
                FindingConfidence.High,
                RewritableFragmentText: call,
                FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                ReplacementFragmentText: $"CAST({widened} AS DECIMAL(38, 10))",
                BaselineFragmentText: $"CAST({call} AS DECIMAL(38, 10))"));
        }

        private void InspectChoose(FunctionCall node, ModuleWalker walker)
        {
            if (node.Parameters.Count < 3 || !ContainsRandomSource(node.Parameters[0]))
            {
                return;
            }

            var index = node.Parameters[0];
            var replaced = GlobalReadAfterResetDetector.TokenRun(node.ScriptTokenStream, node.FirstTokenIndex, index.FirstTokenIndex - 1)
                + "1"
                + GlobalReadAfterResetDetector.TokenRun(node.ScriptTokenStream, index.LastTokenIndex + 1, node.LastTokenIndex);
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.ChooseNondeterministicIndex,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                "CHOOSE copies its index expression into every choice, so a random index is drawn again for each comparison and the result is NULL for a share of the rows.",
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(node, node),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                ReplacementFragmentText: replaced));
        }

        private static bool ContainsRandomSource(ScalarExpression expression)
        {
            var finder = new RandomSourceFinder();
            expression.Accept(finder);
            return finder.Found;
        }

        private sealed class RandomSourceFinder : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void Visit(FunctionCall node)
            {
                Found |= node.FunctionName.Value.Equals("NEWID", StringComparison.OrdinalIgnoreCase)
                    || node.FunctionName.Value.Equals(CryptGenRandomName, StringComparison.OrdinalIgnoreCase);
            }
        }

        private SqlType? ColumnTypeOf(ColumnReferenceExpression column, ModuleWalker walker) =>
            ScalarExpressionResolver.ResolveColumnReference(column, walker.CurrentScopeChain(), sourcePath, ledger: null, catalog) is { } provenance
                ? ColumnProvenanceAnalysis.TryGetScalarType(provenance)
                : null;

        private void InspectLagLead(FunctionCall node, ModuleWalker walker)
        {
            if (node.OverClause is null
                || node.Parameters is not [ColumnReferenceExpression column, _, var fallback]
                || ColumnTypeOf(column, walker) is not { } valueType
                || LagLeadCast(valueType, fallback) is not { } cast)
            {
                return;
            }

            var call = GlobalReadAfterResetDetector.TextOf(node, node);
            var tokens = node.ScriptTokenStream;
            var widened = GlobalReadAfterResetDetector.TokenRun(tokens, node.FirstTokenIndex, column.FirstTokenIndex - 1)
                + $"CAST({GlobalReadAfterResetDetector.TextOf(column, column)} AS {cast})"
                + GlobalReadAfterResetDetector.TokenRun(tokens, column.LastTokenIndex + 1, node.LastTokenIndex);
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.LagLeadDefaultConverted,
                CurrentModule(walker), sourcePath, fallback.StartLine, fallback.StartColumn,
                $"The default argument of {node.FunctionName.Value.ToUpperInvariant()} is converted to the type of its first argument, so the default does not keep its full value.",
                FindingConfidence.High,
                RewritableFragmentText: call,
                FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                ReplacementFragmentText: $"CAST({widened} AS {cast})",
                BaselineFragmentText: $"CAST({call} AS {cast})"));
        }

        private static string? LagLeadCast(SqlType valueType, ScalarExpression fallback)
        {
            switch (fallback)
            {
                case NumericLiteral literal when valueType.Category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt
                    or SqlTypeCategory.Decimal:
                    var valueScale = valueType.Category == SqlTypeCategory.Decimal ? valueType.Scale ?? 0 : 0;
                    var fraction = literal.Value.Contains('.', StringComparison.Ordinal) ? literal.Value[(literal.Value.IndexOf('.', StringComparison.Ordinal) + 1)..] : string.Empty;
                    return fraction.Length > valueScale && fraction[valueScale..].Any(digit => digit != '0') && (valueType.Precision ?? 18) <= 26
                        ? "DECIMAL(38, 12)"
                        : null;
                case StringLiteral text when valueType is { Category: SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar, IsMax: false, Length: { } length }:
                    var widerType = valueType.IsUnicodeString || text.IsNational ? "NVARCHAR(100)" : "VARCHAR(100)";
                    return text.Value.TrimEnd().Length > length ? widerType : null;
                default:
                    return null;
            }
        }

        public void OnEnterStringLiteral(StringLiteral node, ModuleWalker walker)
        {
            var written = GlobalReadAfterResetDetector.TextOf(node, node);
            var found = ContinuedLineRegex().Match(written);
            if (!found.Success)
            {
                return;
            }

            var national = node.IsNational ? "N" : string.Empty;
            EmitRewritable(
                ControlFlowRiskFindingKind.BackslashNewlineRemoved, node,
                "A backslash before a line break inside a string literal removes both from the value.",
                walker, node,
                ContinuedLineRegex().Replace(written, $"\\' + CHAR(13) + CHAR(10) + {national}'"));
        }

        [System.Text.RegularExpressions.GeneratedRegex(@"\\\r?\n")]
        private static partial System.Text.RegularExpressions.Regex ContinuedLineRegex();

        public void OnEnterSelectScalarExpression(SelectScalarExpression node, ModuleWalker walker)
        {
            if (node.Expression is not PrimaryExpression { Collation: { } collation } value
                || value is not (ColumnReferenceExpression or VariableReference)
                || TypeOf(value, walker) is not { IsNonUnicodeString: true } type
                || (type.Collation ?? catalog.DefaultCollation)?.Name is not { } sourceName
                || TypeInference.CollationCodePageCatalog.TryGetCodePage(sourceName) is not { } sourcePage
                || TypeInference.CollationCodePageCatalog.TryGetCodePage(collation.Value) is not { } targetPage
                || sourcePage == targetPage
                || targetPage == Utf8CodePage)
            {
                return;
            }

            var written = GlobalReadAfterResetDetector.TextOf(value, value);
            var bare = written[..written.LastIndexOf("COLLATE", StringComparison.OrdinalIgnoreCase)].TrimEnd();
            EmitRewritable(
                ControlFlowRiskFindingKind.CollateChangesCodePage, value,
                $"COLLATE {collation.Value} moves this value to another code page, so characters it lacks are replaced.",
                walker, value, bare);
        }

        private const int Utf8CodePage = 65001;

        public void OnLikePredicate(LikePredicate node, ModuleWalker walker)
        {
            InspectLiteralRelabelledAsUtf8(node.FirstExpression, node.SecondExpression, walker);
            InspectLikeOnNumericText(node, walker);
            if (node.SecondExpression is not StringLiteral { Value: [>= '0' and <= '9', ..] } pattern
                || node.FirstExpression is not ColumnReferenceExpression column
                || ScalarExpressionResolver.ResolveColumnReference(column, walker.CurrentScopeChain(), sourcePath, ledger: null, catalog) is not { } provenance
                || ColumnProvenanceAnalysis.TryGetScalarType(provenance) is not { Category: SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime })
            {
                return;
            }

            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.LikeOnDateTimeDigitPattern,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                "This DATETIME/SMALLDATETIME column is converted to text that starts with a month name ('Jan  5 2024 10:30AM'), so a LIKE pattern that starts with a digit can never match.",
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(pattern, pattern),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(pattern),
                ReplacementFragmentText: "'%'"));
        }

        private void InspectLikeOnNumericText(LikePredicate node, ModuleWalker walker)
        {
            if (node.EscapeExpression is not null
                || node.SecondExpression is not StringLiteral pattern
                || pattern.Value.Contains('[', StringComparison.Ordinal)
                || node.FirstExpression is not ColumnReferenceExpression column
                || ColumnTypeOf(column, walker) is not { } type
                || !CanNeverMatchNumericText(type.Category, pattern.Value))
            {
                return;
            }

            EmitRewritable(
                ControlFlowRiskFindingKind.LikeNeverMatchesNumericText, node,
                type.Category is SqlTypeCategory.Money or SqlTypeCategory.SmallMoney
                    ? "A money value is compared as text with two decimal places, so this LIKE pattern can never match."
                    : "A float or real value is compared as text with at most six significant digits, so this LIKE pattern can never match.",
                walker, pattern, "'%'");
        }

        private static bool CanNeverMatchNumericText(SqlTypeCategory category, string pattern) => category switch
        {
            SqlTypeCategory.Money or SqlTypeCategory.SmallMoney => MoneyTextNeverHasRegex().IsMatch(pattern),
            SqlTypeCategory.Float or SqlTypeCategory.Real => FloatTextNeverHasRegex().IsMatch(pattern),
            _ => false,
        };

        [System.Text.RegularExpressions.GeneratedRegex(@"\.\d{3}|\d{3}\z")]
        private static partial System.Text.RegularExpressions.Regex MoneyTextNeverHasRegex();

        [System.Text.RegularExpressions.GeneratedRegex(@"\d{7}")]
        private static partial System.Text.RegularExpressions.Regex FloatTextNeverHasRegex();

        private void InspectDateNameComparedWithText(
            ScalarExpression candidate, IEnumerable<ScalarExpression> others, ModuleWalker walker)
        {
            if (UnwrapParens(candidate) is not FunctionCall { Parameters.Count: 2, CallTarget: null } call
                || !call.FunctionName.Value.Equals("DATENAME", StringComparison.OrdinalIgnoreCase)
                || WriteLossClassifier.DatePartName(call.Parameters[0]) is not { } part
                || !NamePartsInWords.Contains(part)
                || !others.Any(other => UnwrapParens(other) is StringLiteral))
            {
                return;
            }

            EmitRewritable(
                ControlFlowRiskFindingKind.DateNameLanguageDependent, call,
                "DATENAME returns month and weekday names in the session language, so comparing one with a literal gives a different answer under another SET LANGUAGE.",
                walker, call, GlobalReadAfterResetDetector.TextOf(call, call));
        }

        private static readonly HashSet<string> NamePartsInWords = new(StringComparer.OrdinalIgnoreCase) { "month", "mm", "m", "weekday", "dw" };

        public void OnEnterBooleanComparisonExpressionScope(BooleanComparisonExpression node, ModuleWalker walker)
        {
            InspectDateNameComparedWithText(node.FirstExpression, [node.SecondExpression], walker);
            InspectDateNameComparedWithText(node.SecondExpression, [node.FirstExpression], walker);
            InspectLiteralRelabelledAsUtf8(node.FirstExpression, node.SecondExpression, walker);
            InspectLiteralRelabelledAsUtf8(node.SecondExpression, node.FirstExpression, walker);
        }

        public void OnEnterPredicateSetStatement(PredicateSetStatement node, ModuleWalker walker)
        {
            if (!node.IsOn || (node.Options & SetOptions.ForcePlan) == 0)
            {
                return;
            }

            EmitRewritable(
                ControlFlowRiskFindingKind.SetForcePlanFreezesJoinOrder, node,
                "SET FORCEPLAN ON makes every later join of the module run in the order it is written, whatever the data looks like.",
                walker, node, "SET FORCEPLAN OFF");
        }

        public void OnInPredicate(InPredicate node, ModuleWalker walker)
        {
            InspectDateNameComparedWithText(node.Expression, node.Values, walker);
            foreach (var value in node.Values)
            {
                InspectLiteralRelabelledAsUtf8(node.Expression, value, walker);
            }

            InspectSubqueryColumn(node.Subquery, walker);
            if (node.Subquery is null && node.Values.Count >= 2)
            {
                InspectCopiedOperand(node, node.Expression, walker);
            }
        }

        public void OnBooleanTernaryExpression(BooleanTernaryExpression node, ModuleWalker walker)
        {
            if (node.TernaryExpressionType is BooleanTernaryExpressionType.Between or BooleanTernaryExpressionType.NotBetween)
            {
                InspectCopiedOperand(node, node.FirstExpression, walker);
                InspectLiteralRelabelledAsUtf8(node.FirstExpression, node.SecondExpression, walker);
                InspectLiteralRelabelledAsUtf8(node.FirstExpression, node.ThirdExpression, walker);
                InspectQuotientAgainstFraction(node.FirstExpression, [node.SecondExpression, node.ThirdExpression], walker);
            }
        }

        private const int FirstCompatibilityLevelThatSharesDistinctScans = 150;

        private void InspectRepeatedDistinctScans(QuerySpecification node, ModuleWalker walker)
        {
            if (catalog.CompatibilityLevel is not < FirstCompatibilityLevelThatSharesDistinctScans
                || node.WhereClause is not null
                || node.FromClause?.TableReferences is not [NamedTableReference source]
                || catalog.Find(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(source.SchemaObject))) is not { Kind: CatalogTableKind.Table } table
                || table.Indexes.Any(index => index.IsColumnstore && !index.IsDisabled))
            {
                return;
            }

            var distinct = node.SelectElements.OfType<SelectScalarExpression>()
                .Select(element => element.Expression)
                .OfType<FunctionCall>()
                .Where(call => call.UniqueRowFilter == UniqueRowFilter.Distinct && call.OverClause is null && call.Parameters.Count == 1
                    && ReScanningAggregates.Contains(call.FunctionName.Value)
                    && call.Parameters[0] is ColumnReferenceExpression column && !IsUniqueKey(table, column))
                .ToList();
            if (distinct.Count < 2)
            {
                return;
            }

            var first = GlobalReadAfterResetDetector.TextOf(distinct[0].Parameters[0], distinct[0].Parameters[0]);
            var other = distinct.Skip(1).FirstOrDefault(call =>
                !catalog.IdentifierComparer.Equals(ColumnName(call), ColumnName(distinct[0])));
            if (other is null)
            {
                return;
            }

            EmitRewritable(
                ControlFlowRiskFindingKind.DistinctAggregatesReadInputTwice, other,
                $"Aggregating DISTINCT over two different columns reads {table.QualifiedName} once for each below compatibility level {FirstCompatibilityLevelThatSharesDistinctScans}.",
                walker, other,
                $"{other.FunctionName.Value}(DISTINCT {first})");

            static string ColumnName(FunctionCall call) =>
                ((ColumnReferenceExpression)call.Parameters[0]).MultiPartIdentifier.Identifiers[^1].Value;
        }

        private static readonly HashSet<string> ReScanningAggregates = new(StringComparer.OrdinalIgnoreCase) { "COUNT", "COUNT_BIG", "SUM", "AVG" };

        private bool IsUniqueKey(CatalogTable table, ColumnReferenceExpression column) =>
            table.Indexes.Any(index => index.IsUnique && !index.IsDisabled && !index.IsFiltered && index.KeyColumns.Count == 1
                && catalog.IdentifierComparer.Equals(index.KeyColumns[0], column.MultiPartIdentifier.Identifiers[^1].Value));

        private const int LargestPushedDecimalPrecision = 18;

        private void InspectAggregatesKeptOutOfTheColumnstoreScan(QuerySpecification node, ModuleWalker walker)
        {
            if (node.FromClause?.TableReferences is not [NamedTableReference source]
                || catalog.Find(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(source.SchemaObject))) is not { Kind: CatalogTableKind.Table } table
                || table.Indexes.Where(index => !index.IsDisabled).ToList() is not [{ IsColumnstore: true, IsClustered: true }]
                || node.WhereClause is not null
                || node.GroupByClause?.GroupingSpecifications.Any(grouping => grouping is not ExpressionGroupingSpecification { Expression: ColumnReferenceExpression }) == true)
            {
                return;
            }

            foreach (var call in node.SelectElements.OfType<SelectScalarExpression>().Select(element => element.Expression).OfType<FunctionCall>())
            {
                if (call.OverClause is null && call.Parameters is [ColumnReferenceExpression column]
                    && PushableAggregates.Contains(call.FunctionName.Value)
                    && table.FindColumn(column.MultiPartIdentifier.Identifiers[^1].Value, catalog.IdentifierComparer)?.Type is { } type
                    && KeepsAggregateAboveTheScan(type))
                {
                    EmitRewritable(
                        ControlFlowRiskFindingKind.AggregateNotPushedIntoColumnstoreScan, call,
                        $"{call.FunctionName.Value} over a {type.Category} column is computed above the columnstore scan, and so is every other aggregate of the query. This matters once the table holds compressed rowgroups.",
                        walker, call, "COUNT_BIG(*)");
                    return;
                }
            }
        }

        private static readonly HashSet<string> PushableAggregates = new(StringComparer.OrdinalIgnoreCase) { "SUM", "AVG", "MIN", "MAX" };

        private static bool KeepsAggregateAboveTheScan(SqlType type) =>
            type.IsStringFamily
            || type.Category is SqlTypeCategory.Float or SqlTypeCategory.Real or SqlTypeCategory.DateTimeOffset or SqlTypeCategory.UniqueIdentifier
                or SqlTypeCategory.Binary or SqlTypeCategory.VarBinary
            || type is { Category: SqlTypeCategory.Decimal, Precision: > LargestPushedDecimalPrecision };

        private void InspectRepeatedScalarSubquery(QuerySpecification node, ModuleWalker walker)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var subquery in node.SelectElements.OfType<SelectScalarExpression>().Select(element => element.Expression).OfType<ScalarSubquery>())
            {
                if (subquery.QueryExpression is not QuerySpecification
                    {
                        FromClause.TableReferences: [NamedTableReference],
                        SelectElements: [SelectScalarExpression { Expression: FunctionCall { OverClause: null } aggregate }],
                        GroupByClause: null,
                    }
                    || !AggregateFunctions.Names.Contains(aggregate.FunctionName.Value)
                    || HasRunDependentValue(subquery))
                {
                    continue;
                }

                var text = GlobalReadAfterResetDetector.TextOf(subquery, subquery);
                if (seen.Add(string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))))
                {
                    continue;
                }

                EmitRewritable(
                    ControlFlowRiskFindingKind.RepeatedScalarSubquery, subquery,
                    "This subquery is written twice in one SELECT list and the table is read again for each copy.",
                    walker, subquery, "(SELECT NULL)");
            }
        }

        private static bool HasRunDependentValue(TSqlFragment fragment)
        {
            var finder = new RunDependentValueFinder();
            fragment.Accept(finder);
            return finder.Found;
        }

        private sealed class RunDependentValueFinder : TSqlFragmentVisitor
        {
            private static readonly HashSet<string> RunDependent = new(StringComparer.OrdinalIgnoreCase) { "NEWID", "RAND", "NEWSEQUENTIALID", "CRYPT_GEN_RANDOM" };

            public bool Found { get; private set; }

            public override void Visit(FunctionCall node) => Found |= RunDependent.Contains(node.FunctionName.Value);
        }

        private void InspectRepeatedNextValue(IEnumerable<ScalarExpression?> row, ModuleWalker walker)
        {
            var collector = new NextValueCollector();
            foreach (var value in row)
            {
                value?.Accept(collector);
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var reference in collector.Found)
            {
                if (seen.Add(SchemaObjectNameHelper.Qualify(reference.SequenceName)))
                {
                    continue;
                }

                EmitRewritable(
                    ControlFlowRiskFindingKind.RepeatedNextValueInOneRow, reference,
                    $"Every NEXT VALUE FOR {SchemaObjectNameHelper.Qualify(reference.SequenceName)} in one row returns the same number.",
                    walker, reference, "0");
            }
        }

        private sealed class NextValueCollector : TSqlFragmentVisitor
        {
            public List<NextValueForExpression> Found { get; } = [];

            public override void Visit(NextValueForExpression node) => Found.Add(node);

            public override void ExplicitVisit(ScalarSubquery node)
            {
            }
        }

        private void InspectCopiedOperand(BooleanExpression node, ScalarExpression operand, ModuleWalker walker)
        {
            var finder = new RandomRowOperandFinder();
            operand.Accept(finder);
            if (!finder.Found)
            {
                return;
            }

            var operandText = GlobalReadAfterResetDetector.TextOf(operand, operand);
            var rest = GlobalReadAfterResetDetector.TokenRun(node.ScriptTokenStream, operand.LastTokenIndex + 1, node.LastTokenIndex);
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.NonDeterministicOperandCopied,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                "The row-dependent random operand is copied into every comparison of this predicate, so each copy draws its own value and the predicate no longer tests one value.",
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(node, node),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                ReplacementFragmentText: $"EXISTS (SELECT 1 FROM (VALUES ({operandText})) AS q(r) WHERE q.r{rest})"));
        }

        private void InspectCopiedNullIfOperand(NullIfExpression node, ModuleWalker walker)
        {
            var finder = new RandomRowOperandFinder();
            node.FirstExpression.Accept(finder);
            if (!finder.Found)
            {
                return;
            }

            var operandText = GlobalReadAfterResetDetector.TextOf(node.FirstExpression, node.FirstExpression);
            var other = GlobalReadAfterResetDetector.TextOf(node.SecondExpression, node.SecondExpression);
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.NonDeterministicOperandCopied,
                CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn,
                "NULLIF writes its first argument twice, so the random value tested against the second argument is not the value returned.",
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(node, node),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                ReplacementFragmentText: $"(SELECT NULLIF(q.r, {other}) FROM (VALUES ({operandText})) AS q(r))"));
        }

        private sealed class RandomRowOperandFinder : TSqlFragmentVisitor
        {
            private bool random;

            private bool column;

            public bool Found => random && column;

            public override void Visit(FunctionCall node)
            {
                random |= node.FunctionName.Value.Equals("NEWID", StringComparison.OrdinalIgnoreCase)
                    || node.FunctionName.Value.Equals(CryptGenRandomName, StringComparison.OrdinalIgnoreCase);
            }

            public override void Visit(ColumnReferenceExpression node) => column = true;
        }

        public void OnSubqueryComparisonPredicate(SubqueryComparisonPredicate node, ModuleWalker walker) => InspectSubqueryColumn(node.Subquery, walker);

        private void InspectSubqueryColumn(ScalarSubquery? subquery, ModuleWalker walker)
        {
            if (subquery?.QueryExpression is not QuerySpecification { FromClause: not null, SelectElements: [SelectScalarExpression { Expression: ColumnReferenceExpression { ColumnType: ColumnType.Regular, MultiPartIdentifier.Identifiers: [_] } column }] } spec)
            {
                return;
            }

            var innerScope = FromScopeResolver.Resolve(spec.FromClause, walker.CurrentResolutionContext());
            var chain = new List<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> { innerScope };
            chain.AddRange(walker.CurrentScopeChain());

            if (Detects(column, chain))
            {
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.SubqueryColumnBindsToOuterQuery,
                    CurrentModule(walker), sourcePath, column.StartLine, column.StartColumn,
                    $"'{column.MultiPartIdentifier.Identifiers[0].Value}' in this subquery's select list is not a column of any of its FROM sources, so it silently binds to the enclosing query instead of raising error 207.",
                    FindingConfidence.High,
                    RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(spec, spec),
                    FragmentOffsetInModule: walker.OffsetInCurrentModule(spec),
                    ReplacementFragmentText: "SELECT NULL WHERE 1 = 0"));
            }
        }

        private bool Detects(ColumnReferenceExpression column, List<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> chain)
        {
            var name = column.MultiPartIdentifier.Identifiers[0].Value;
            var inner = chain[0].Ordered;
            return inner.Count > 0
                && inner.All(entry => entry.Relation.Columns.Count > 0 && entry.Relation.FindColumn(name, catalog.IdentifierComparer) is null)
                && ScalarExpressionResolver.ResolveColumnReference(column, chain, sourcePath, ledger: null, catalog) is ColumnProvenance.BaseColumn;
        }

        private void InspectCursorLoops(StatementList node, ModuleWalker walker)
        {
            foreach (var hit in CursorLoopFetchStatusDetector.Detect(node.Statements, catalog.IdentifierComparer))
            {
                var fetch = GlobalReadAfterResetDetector.TextOf(hit.Fetch, hit.Fetch);
                var replacement = hit.Moved is { } moved
                    ? GlobalReadAfterResetDetector.TextOf(moved, hit.Last) + "\n" + fetch
                    : fetch + ";\n" + GlobalReadAfterResetDetector.TextOf(hit.First, hit.Last);
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.CursorLoopReadsAnotherFetchStatus,
                    CurrentModule(walker), sourcePath, hit.Offender.StartLine, hit.Offender.StartColumn,
                    hit.Message,
                    FindingConfidence.High,
                    RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(hit.First, hit.Last),
                    FragmentOffsetInModule: walker.OffsetInCurrentModule(hit.First),
                    ReplacementFragmentText: replacement));
            }
        }

        private void InspectRowCountLimits(StatementList node, ModuleWalker walker)
        {
            foreach (var hit in RowCountLimitDetector.Detect(node.Statements, catalog))
            {
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.SetRowCountWithoutOrderBy,
                    CurrentModule(walker), sourcePath, hit.Select.StartLine, hit.Select.StartColumn,
                    "SET ROWCOUNT limits this SELECT and it has no ORDER BY, so which rows it returns is not defined.",
                    FindingConfidence.High,
                    RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(hit.Limit, hit.Limit),
                    FragmentOffsetInModule: walker.OffsetInCurrentModule(hit.Limit),
                    ReplacementFragmentText: string.Empty));
            }
        }

        public void OnEnterStatementList(StatementList node, ModuleWalker walker)
        {
            InspectRaiserrorLowSeverityBeforeErrorCheck(node.Statements, walker);
            InspectScopeIdentityReads(node.Statements, walker);
            InspectCursorLoops(node, walker);
            InspectRowCountLimits(node, walker);

            foreach (var hit in GlobalReadAfterResetDetector.Detect(node.Statements))
            {
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.GlobalReadAfterResettingStatement,
                    CurrentModule(walker), sourcePath, hit.Read.StartLine, hit.Read.StartColumn,
                    $"{hit.GlobalName} is read after a statement that has already reset it, so it no longer describes the INSERT/UPDATE/DELETE/MERGE before that statement.",
                    FindingConfidence.High,
                    RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(hit.FirstReset, hit.LastReset),
                    FragmentOffsetInModule: walker.OffsetInCurrentModule(hit.FirstReset),
                    ReplacementFragmentText: hit.Replacement is { } replacement ? GlobalReadAfterResetDetector.TextOf(replacement, replacement) : string.Empty));
            }
        }

        public void OnEnterOperandPosition(TSqlFragment node, ModuleWalker walker)
        {
            switch (node)
            {
                case SearchedCaseExpression searched:
                    InspectBranchMerge(searched, [.. searched.WhenClauses.Select(clause => clause.ThenExpression), .. searched.ElseExpression is { } e ? [e] : Array.Empty<ScalarExpression>()], walker);
                    return;
                case CoalesceExpression coalesce:
                    _nullReplaced.UnionWith(coalesce.Expressions);
                    InspectBranchMerge(coalesce, [.. coalesce.Expressions], walker);
                    return;
                case NullIfExpression nullIf:
                    InspectCopiedNullIfOperand(nullIf, walker);
                    return;
                case IIfCall iif:
                    InspectBranchMerge(iif, [iif.ThenExpression, iif.ElseExpression], walker);
                    return;
                case SimpleCaseExpression simpleCase:
                    InspectSimpleCase(simpleCase, walker);
                    return;
            }
        }

        private void InspectSimpleCase(SimpleCaseExpression simpleCase, ModuleWalker walker)
        {
            InspectBranchMerge(simpleCase, [.. simpleCase.WhenClauses.Select(clause => clause.ThenExpression), .. simpleCase.ElseExpression is { } other ? [other] : Array.Empty<ScalarExpression>()], walker);

            if (simpleCase.ElseExpression is null && !WhenValuesCoverInputDomain(simpleCase, walker))
            {
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.CaseExpressionMissingElse,
                    CurrentModule(walker), sourcePath, simpleCase.StartLine, simpleCase.StartColumn,
                    "This simple CASE has no ELSE - an input value matching none of the WHEN values " +
                    "silently evaluates to NULL, no error raised.",
                    FindingConfidence.High));
            }

            if (simpleCase.WhenClauses.Count > 1 && ContainsNonDeterministicCall(simpleCase.InputExpression) is { } functionName)
            {
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.NonDeterministicCaseInput,
                    CurrentModule(walker), sourcePath, simpleCase.StartLine, simpleCase.StartColumn,
                    $"{functionName}() as a CASE input is re-evaluated separately for each WHEN " +
                    "comparison, not once - each branch is tested against a different value, so this " +
                    "can fall through to ELSE (or NULL, with no ELSE) even when the WHEN values cover every result.",
                    FindingConfidence.High));
            }
        }


        private List<(ScalarExpression Expression, SqlType Type)>? TypedBranches(IReadOnlyList<ScalarExpression> branches, ModuleWalker walker)
        {
            var typed = new List<(ScalarExpression Expression, SqlType Type)>();
            foreach (var branch in branches.Where(branch => branch is not NullLiteral))
            {
                var type = branch switch
                {
                    ColumnReferenceExpression column => ColumnTypeOf(column, walker),
                    Literal literal => LiteralTypeResolver.Resolve(literal),
                    VariableReference variable => TypeOf(variable, walker),
                    _ => null,
                };
                if (type is null)
                {
                    return null;
                }

                typed.Add((branch, type));
            }

            return typed;
        }

        private void InspectBranchMerge(ScalarExpression node, IReadOnlyList<ScalarExpression> branches, ModuleWalker walker)
        {
            if (TypedBranches(branches, walker) is not { } typed)
            {
                return;
            }

            if (typed.Count < 2 || ExpressionTypeInferencer.MergeBranchTypes(typed.Select(t => (t.Expression, (SqlType?)t.Type))) is not { } merged)
            {
                return;
            }

            foreach (var (expression, type) in typed.Where(t => t.Expression is ColumnReferenceExpression or VariableReference))
            {
                var kind = WriteLossClassifier.Classify(merged, type, expression, isVariableTarget: true, compatibilityLevel: catalog.CompatibilityLevel);
                var numeric = kind is WriteLossKind.NumericScaleNarrowing or WriteLossKind.ExactToApproximatePrecisionLoss;
                var cutByUnicodeCap = kind is WriteLossKind.LengthTruncation && merged.IsUnicodeString && !type.IsUnicodeString && type.IsStringFamily;
                if (!numeric && !cutByUnicodeCap)
                {
                    continue;
                }

                var text = GlobalReadAfterResetDetector.TextOf(node, node);
                var branchText = GlobalReadAfterResetDetector.TextOf(expression, expression);
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.BranchTypeMergeLoss,
                    CurrentModule(walker), sourcePath, expression.StartLine, expression.StartColumn,
                    $"This branch is converted to the merged result type {merged} of the whole expression, which cannot hold every value of the branch's declared type.",
                    FindingConfidence.High,
                    RewritableFragmentText: text,
                    FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                    ReplacementFragmentText: numeric ? $"CAST({branchText} AS DECIMAL(38, 6))" : branchText,
                    BaselineFragmentText: numeric ? $"CAST({text} AS DECIMAL(38, 6))" : null));
                return;
            }
        }

        private bool WhenValuesCoverInputDomain(SimpleCaseExpression simpleCase, ModuleWalker walker)
        {
            var whenValues = new HashSet<decimal>();
            foreach (var clause in simpleCase.WhenClauses)
            {
                if (clause.WhenExpression is not IntegerLiteral literal || !decimal.TryParse(literal.Value, System.Globalization.CultureInfo.InvariantCulture, out var value))
                {
                    return false;
                }

                whenValues.Add(value);
            }

            var input = Unwrap(simpleCase.InputExpression);
            if (TryGetFunctionDomain(input) is { } functionDomain)
            {
                return CoversRange(whenValues, functionDomain.Min, functionDomain.Max);
            }

            if (IsBitExpression(input, walker))
            {
                return CoversRange(whenValues, 0, 1);
            }

            if (input is ColumnReferenceExpression restrictedColumn
                && _querySpecifications.Count > 0
                && RestrictedValues(_querySpecifications.Peek().WhereClause?.SearchCondition, restrictedColumn) is { } restricted
                && restricted.All(whenValues.Contains))
            {
                return true;
            }

            if (input is not ColumnReferenceExpression columnRef
                || walker.ResolveCatalogColumn(columnRef, walker.CurrentScopeChain()) is not { } resolved)
            {
                return false;
            }

            if (resolved.Column.Type?.Category == SqlTypeCategory.Bit)
            {
                return CoversRange(whenValues, 0, 1);
            }

            return resolved.Column.Type?.Category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt
                && _checkDomains.Value.TryGetValue((resolved.TableQualifiedName, resolved.Column.Name), out var domains)
                && domains.Any(d => d.Domain.EveryIntegerIsIn(whenValues, MaxCoveredDomainSpan));
        }

        private static ScalarExpression Unwrap(ScalarExpression expression) =>
            expression is ParenthesisExpression parenthesis ? Unwrap(parenthesis.Expression) : expression;

        private static string ReferenceKey(ColumnReferenceExpression column) =>
            string.Join('.', column.MultiPartIdentifier.Identifiers.Select(i => i.Value)).ToUpperInvariant();

        private static bool IsBitExpression(ScalarExpression expression, ModuleWalker walker)
        {
            switch (Unwrap(expression))
            {
                case ColumnReferenceExpression column:
                    return walker.ResolveCatalogColumn(column, walker.CurrentScopeChain()) is { } resolved
                        && resolved.Column.Type?.Category == SqlTypeCategory.Bit;
                case BinaryExpression
                {
                    BinaryExpressionType: BinaryExpressionType.BitwiseOr or BinaryExpressionType.BitwiseAnd or BinaryExpressionType.BitwiseXor,
                } binary:
                    return IsBitExpression(binary.FirstExpression, walker) && IsBitExpression(binary.SecondExpression, walker);
                default:
                    return false;
            }
        }

        private static HashSet<decimal>? RestrictedValues(BooleanExpression? condition, ColumnReferenceExpression column)
        {
            var key = ReferenceKey(column);
            HashSet<decimal>? result = null;
            foreach (var conjunct in Conjuncts(condition))
            {
                var values = conjunct switch
                {
                    BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals } eq
                        when SameColumn(eq.FirstExpression, key) && IntegerValue(eq.SecondExpression) is { } v => [v],
                    BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals } eq
                        when SameColumn(eq.SecondExpression, key) && IntegerValue(eq.FirstExpression) is { } v => [v],
                    InPredicate { NotDefined: false, Subquery: null } inPredicate when SameColumn(inPredicate.Expression, key)
                        && inPredicate.Values.Select(x => IntegerValue(x)).ToList() is { } list && list.All(x => x is not null) => list.Select(x => x!.Value).ToList(),
                    BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between } between
                        when SameColumn(between.FirstExpression, key) && IntegerValue(between.SecondExpression) is { } low
                            && IntegerValue(between.ThirdExpression) is { } high && high >= low && high - low < MaxCoveredDomainSpan
                        => Enumerable.Range(0, (int)(high - low) + 1).Select(o => low + o).ToList(),
                    _ => null,
                };

                if (values is not null)
                {
                    result = result is null ? [.. values] : [.. result.Intersect(values)];
                }
            }

            return result;
        }

        private static IEnumerable<BooleanExpression> Conjuncts(BooleanExpression? expression)
        {
            switch (expression)
            {
                case null:
                    yield break;
                case BooleanParenthesisExpression paren:
                    foreach (var inner in Conjuncts(paren.Expression))
                    {
                        yield return inner;
                    }

                    break;
                case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } and:
                    foreach (var inner in Conjuncts(and.FirstExpression).Concat(Conjuncts(and.SecondExpression)))
                    {
                        yield return inner;
                    }

                    break;
                default:
                    yield return expression;
                    break;
            }
        }

        private static bool SameColumn(ScalarExpression expression, string key) =>
            Unwrap(expression) is ColumnReferenceExpression column && ReferenceKey(column) == key;

        private static decimal? IntegerValue(ScalarExpression expression) =>
            Unwrap(expression) is IntegerLiteral literal
                && decimal.TryParse(literal.Value, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : null;

        private static bool CoversRange(HashSet<decimal> values, int min, int max) =>
            Enumerable.Range(min, max - min + 1).All(v => values.Contains(v));

        private static (int Min, int Max)? TryGetFunctionDomain(ScalarExpression input)
        {
            if (input is not FunctionCall { FunctionName.Value: { } name } call)
            {
                return null;
            }

            if (name.Equals("MONTH", StringComparison.OrdinalIgnoreCase) && call.Parameters.Count == 1)
            {
                return (1, 12);
            }

            if (!name.Equals("DATEPART", StringComparison.OrdinalIgnoreCase)
                || call.Parameters is not [IdentifierLiteral part, _])
            {
                return null;
            }

            return part.Value.ToUpperInvariant() switch
            {
                "WEEKDAY" or "DW" or "W" => (1, 7),
                "MONTH" or "MM" or "M" => (1, 12),
                "QUARTER" or "QQ" or "Q" => (1, 4),
                "HOUR" or "HH" => (0, 23),
                _ => null,
            };
        }

        private static string? ContainsNonDeterministicCall(ScalarExpression expression)
        {
            var finder = new NonDeterministicCallFinder();
            expression.Accept(finder);
            return finder.FoundFunctionName;
        }

        private sealed class NonDeterministicCallFinder : TSqlFragmentVisitor
        {
            public string? FoundFunctionName { get; private set; }

            public override void ExplicitVisit(FunctionCall node)
            {
                if (FoundFunctionName is null
                    && node.FunctionName?.Value is { } name
                    && NonDeterministicFunctionNames.Contains(name)
                    && !(name.Equals("RAND", StringComparison.OrdinalIgnoreCase) && node.Parameters.Count > 0))
                {
                    FoundFunctionName = name.ToUpperInvariant();
                }

                base.ExplicitVisit(node);
            }
        }
    }
}
