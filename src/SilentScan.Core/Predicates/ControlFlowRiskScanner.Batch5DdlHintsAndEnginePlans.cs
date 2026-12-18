using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static partial class ControlFlowRiskScanner
{
    internal sealed partial class Rule
    {
        private DatabaseCatalog Catalog => catalog;

        private static readonly HashSet<IndexOptionKind> HeapIgnoredIndexOptions =
        [
            IndexOptionKind.PadIndex,
            IndexOptionKind.FillFactor,
            IndexOptionKind.SortInTempDB,
            IndexOptionKind.IgnoreDupKey,
            IndexOptionKind.StatisticsNoRecompute,
        ];

        private static readonly HashSet<TableHintKind> LaqBlockingHints =
        [
            TableHintKind.UpdLock,
            TableHintKind.XLock,
            TableHintKind.HoldLock,
            TableHintKind.ReadCommittedLock,
        ];

        private readonly HashSet<QuerySpecification> _forceOrderQuerySpecs = [];
        private readonly HashSet<string> _scriptViewNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _partitionFunctionBoundaryCounts = new(StringComparer.OrdinalIgnoreCase);

        private void OnBatch5EnterScope(TSqlFragment root, ModuleWalker walker)
        {
            var visitor = new Batch5PreScanVisitor(this, walker);
            root.Accept(visitor);
        }

        private void InspectBatch5QuerySpecification(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            InspectLocalJoinHintOrder(node, walker);
            InspectColumnstoreAndBatchDisqualifiers(node, scopeChain, walker);
        }

        private void InspectLocalJoinHintOrder(QuerySpecification node, ModuleWalker walker)
        {
            if (node.FromClause is null || _forceOrderQuerySpecs.Contains(node))
            {
                return;
            }

            var tableCount = 0;
            QualifiedJoin? hintedJoin = null;
            CountJoinedTables(node.FromClause.TableReferences, ref tableCount, ref hintedJoin);
            if (tableCount >= 3 && hintedJoin is not null)
            {
                EmitBatch4(
                    ControlFlowRiskFindingKind.LocalJoinHintForcesOrder,
                    hintedJoin,
                    $"Local {hintedJoin.JoinHint} join hint implicitly enforces join order for the entire query block (warning 8625).",
                    FindingConfidence.High,
                    walker);
            }
        }

        private static void CountJoinedTables(IEnumerable<TableReference> references, ref int tableCount, ref QualifiedJoin? hintedJoin)
        {
            foreach (var r in references)
            {
                switch (r)
                {
                    case QualifiedJoin qj:
                        if (qj.JoinHint != JoinHint.None)
                        {
                            hintedJoin ??= qj;
                        }

                        CountJoinedTables([qj.FirstTableReference, qj.SecondTableReference], ref tableCount, ref hintedJoin);
                        break;
                    case JoinTableReference join:
                        CountJoinedTables([join.FirstTableReference, join.SecondTableReference], ref tableCount, ref hintedJoin);
                        break;
                    case JoinParenthesisTableReference paren:
                        CountJoinedTables([paren.Join], ref tableCount, ref hintedJoin);
                        break;
                    default:
                        tableCount++;
                        break;
                }
            }
        }

        private void InspectColumnstoreAndBatchDisqualifiers(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (node.FromClause is null)
            {
                return;
            }

            var hasColumnstore = AnyColumnstoreTable(node.FromClause.TableReferences);
            if (!hasColumnstore)
            {
                return;
            }

            if (node.TopRowFilter is { } top && (top.Percent || top.WithTies))
            {
                EmitBatch4(
                    ControlFlowRiskFindingKind.ColumnstoreBatchPushdownDisqualifier,
                    top,
                    "TOP PERCENT / WITH TIES disqualifies the TOP operator from batch mode.",
                    FindingConfidence.High,
                    walker);
            }

            var aggFinder = new Batch5AggregateFinder(this, scopeChain, walker);
            foreach (var element in node.SelectElements)
            {
                element.Accept(aggFinder);
            }

            if (node.WhereClause?.SearchCondition is { } where)
            {
                foreach (var conjunct in PredicateTreeWalker.FlattenAnd(where))
                {
                    InspectColumnstoreFilterConjunct(conjunct, walker);
                }
            }
        }

        private bool AnyColumnstoreTable(IEnumerable<TableReference> references)
        {
            foreach (var r in references)
            {
                switch (r)
                {
                    case NamedTableReference named when catalog.Find(SchemaObjectNameHelper.Qualify(named.SchemaObject)) is { } tbl
                        && tbl.Indexes.Any(i => i.IsColumnstore && !i.IsDisabled):
                        return true;
                    case JoinTableReference join when AnyColumnstoreTable([join.FirstTableReference, join.SecondTableReference]):
                        return true;
                    case JoinParenthesisTableReference paren when AnyColumnstoreTable([paren.Join]):
                        return true;
                }
            }

            return false;
        }

        private void InspectColumnstoreFilterConjunct(BooleanExpression conjunct, ModuleWalker walker)
        {
            var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            conjunct.Accept(new ColumnNameCollectorVisitor(cols));
            if (cols.Count > 1)
            {
                EmitBatch4(
                    ControlFlowRiskFindingKind.ColumnstoreBatchPushdownDisqualifier,
                    conjunct,
                    "A filter conjunct referencing multiple columns disqualifies columnstore scan filter pushdown.",
                    FindingConfidence.High,
                    walker);
                return;
            }

            if (conjunct is LikePredicate { FirstExpression: ColumnReferenceExpression, SecondExpression: StringLiteral pat } like
                && !LikePatternHasLiteralPrefix(pat.Value))
            {
                EmitBatch4(
                    ControlFlowRiskFindingKind.ColumnstoreBatchPushdownDisqualifier,
                    like,
                    "A non-range LIKE pattern on a string column disqualifies columnstore scan filter pushdown.",
                    FindingConfidence.High,
                    walker);
            }
        }

        private static bool LikePatternHasLiteralPrefix(string pattern) =>
            pattern.Length > 0 && pattern[0] is not ('%' or '_' or '[');

        private void InspectBatch5DmlLaq(TSqlStatement dmlNode, TopRowFilter? top, FromClause? fromClause, ModuleWalker walker)
        {
            if (catalog.IsReadCommittedSnapshotOn != true)
            {
                return;
            }

            if (top is { WithTies: true })
            {
                EmitBatch4(
                    ControlFlowRiskFindingKind.OptimizedLockingLaqDisqualified,
                    top,
                    "TOP ... WITH TIES disables Lock After Qualification (LAQ) under Optimized Locking / RCSI.",
                    FindingConfidence.High,
                    walker);
                return;
            }

            if (fromClause is not null)
            {
                foreach (var tbl in EnumerateJoinedTables(fromClause.TableReferences))
                {
                    foreach (var hint in tbl.TableHints)
                    {
                        if (LaqBlockingHints.Contains(hint.HintKind))
                        {
                            EmitBatch4(
                                ControlFlowRiskFindingKind.OptimizedLockingLaqDisqualified,
                                hint,
                                $"{hint.HintKind} hint disables Lock After Qualification (LAQ) under Optimized Locking / RCSI.",
                                FindingConfidence.High,
                                walker);
                            return;
                        }
                    }
                }
            }
        }

        private void InspectBatch5Execute(ExecuteStatement node, ExecutableProcedureReference procRef, string baseName, ModuleWalker walker)
        {
            if (string.Equals(baseName, "sp_create_plan_guide", StringComparison.OrdinalIgnoreCase) && IsSysOrUnqualified(procRef.ProcedureReference.ProcedureReference.Name))
            {
                if (catalog.IsParameterizationForced)
                {
                    var typeParam = FindParameter(procRef.Parameters, "type", 2);
                    var hintsParam = FindParameter(procRef.Parameters, "hints", 5);
                    if (typeParam?.ParameterValue is StringLiteral tLit
                        && string.Equals(tLit.Value, "SQL", StringComparison.OrdinalIgnoreCase)
                        && hintsParam?.ParameterValue is StringLiteral hLit
                        && hLit.Value.Contains("RECOMPILE", StringComparison.OrdinalIgnoreCase))
                    {
                        EmitBatch4(
                            ControlFlowRiskFindingKind.AutoParamRecompileHintIgnored,
                            node,
                            "sp_create_plan_guide RECOMPILE hint is silently stripped on auto-parameterized statements under FORCED parameterization (warning 10525).",
                            FindingConfidence.High,
                            walker);
                    }
                }
            }
            else if (string.Equals(baseName, "sp_invoke_external_rest_endpoint", StringComparison.OrdinalIgnoreCase) && IsSysOrUnqualified(procRef.ProcedureReference.ProcedureReference.Name))
            {
                var headersParam = FindParameter(procRef.Parameters, "headers", 1);
                if (headersParam?.ParameterValue is StringLiteral hLit
                    && hLit.Value.Contains("\"User-Agent\"", StringComparison.OrdinalIgnoreCase))
                {
                    EmitBatch4(
                        ControlFlowRiskFindingKind.ExternalRestUserAgentOverwritten,
                        node,
                        "sys.sp_invoke_external_rest_endpoint silently overwrites caller-supplied User-Agent headers (warning 31616).",
                        FindingConfidence.High,
                        walker);
                }
            }
        }

        private sealed class Batch5PreScanVisitor(Rule owner, ModuleWalker walker) : TSqlFragmentVisitor
        {
            private int _localTranDepth;

            public override void ExplicitVisit(BeginTransactionStatement node)
            {
                _localTranDepth++;
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(CommitTransactionStatement node)
            {
                if (_localTranDepth > 0)
                {
                    _localTranDepth--;
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(RollbackTransactionStatement node)
            {
                if (node.Name is null)
                {
                    _localTranDepth = 0;
                }

                base.ExplicitVisit(node);
            }
            public override void ExplicitVisit(CreateViewStatement node)
            {
                owner._scriptViewNames.Add(SchemaObjectNameHelper.Qualify(node.SchemaObjectName));
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(AlterViewStatement node)
            {
                owner._scriptViewNames.Add(SchemaObjectNameHelper.Qualify(node.SchemaObjectName));
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(CreateOrAlterViewStatement node)
            {
                owner._scriptViewNames.Add(SchemaObjectNameHelper.Qualify(node.SchemaObjectName));
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(SelectStatement node)
            {
                if (node.OptimizerHints.Any(h => h.HintKind == OptimizerHintKind.ForceOrder)
                    && node.QueryExpression is QuerySpecification spec)
                {
                    owner._forceOrderQuerySpecs.Add(spec);
                }

                if (StatementHints.UsesHint(node.OptimizerHints, "OPTIMIZE FOR UNKNOWN")
                    || HasOptimizeForUnknownHint(node.OptimizerHints))
                {
                    var ftFinder = new FullTextPredicateFinder();
                    node.Accept(ftFinder);
                    if (ftFinder.Found)
                    {
                        owner.EmitBatch4(
                            ControlFlowRiskFindingKind.FullTextSilentWarning,
                            node,
                            "OPTIMIZE FOR UNKNOWN is silently ignored on full-text search conditions (warning 30079).",
                            FindingConfidence.High,
                            walker);
                    }
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(NamedTableReference node)
            {
                if (node.SchemaObject.DatabaseIdentifier is not null
                    && node.SchemaObject.BaseIdentifier.Value.StartsWith('#'))
                {
                    owner.EmitBatch4(
                        ControlFlowRiskFindingKind.TempTableDbPrefixIgnored,
                        node,
                        $"Database qualifier '{node.SchemaObject.DatabaseIdentifier.Value}' on temporary table '{node.SchemaObject.BaseIdentifier.Value}' is silently ignored (warning 2701).",
                        FindingConfidence.High,
                        walker);
                }

                var qualifiedName = SchemaObjectNameHelper.Qualify(node.SchemaObject);
                if ((owner.Catalog.TryGetViewDefinitionText(qualifiedName, out _) || owner._scriptViewNames.Contains(qualifiedName))
                    && node.TableHints.Any(h => h.HintKind == TableHintKind.Index)
                    && !node.TableHints.Any(h => h.HintKind is TableHintKind.NoExpand or TableHintKind.ForceSeek))
                {
                    owner.EmitBatch4(
                        ControlFlowRiskFindingKind.ViewIndexHintIgnored,
                        node,
                        $"INDEX hint on view '{qualifiedName}' without NOEXPAND is silently ignored (warning 4430).",
                        FindingConfidence.High,
                        walker);
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(CreateTableStatement node)
            {
                var isTemp = node.SchemaObjectName.BaseIdentifier.Value.StartsWith('#');
                if (isTemp && node.Definition is { TableConstraints: { } constraints }
                    && constraints.OfType<ForeignKeyConstraintDefinition>().FirstOrDefault() is { } fk)
                {
                    owner.EmitBatch4(
                        ControlFlowRiskFindingKind.TempTableForeignKeySkipped,
                        fk,
                        $"FOREIGN KEY constraint on temporary table '{node.SchemaObjectName.BaseIdentifier.Value}' is silently skipped and never enforced (warning 1756).",
                        FindingConfidence.High,
                        walker);
                }

                if (isTemp && node.Definition is { ColumnDefinitions: { } cols })
                {
                    foreach (var col in cols)
                    {
                        if (col.Constraints.OfType<ForeignKeyConstraintDefinition>().FirstOrDefault() is { } colFk)
                        {
                            owner.EmitBatch4(
                                ControlFlowRiskFindingKind.TempTableForeignKeySkipped,
                                colFk,
                                $"FOREIGN KEY constraint on temporary table '{node.SchemaObjectName.BaseIdentifier.Value}' is silently skipped and never enforced (warning 1756).",
                                FindingConfidence.High,
                                walker);
                            break;
                        }
                    }
                }

                if (!isTemp && node.OnFileGroupOrPartitionScheme?.Name?.Value is { } tableFg
                    && node.Definition?.TableConstraints is { } tblConstraints)
                {
                    foreach (var uq in tblConstraints.OfType<UniqueConstraintDefinition>())
                    {
                        if (uq.Clustered != false && uq.OnFileGroupOrPartitionScheme?.Name?.Value is { } idxFg
                            && !string.Equals(tableFg, idxFg, StringComparison.OrdinalIgnoreCase))
                        {
                            owner.EmitBatch4(
                                ControlFlowRiskFindingKind.PartitioningDdlWarning,
                                uq,
                                $"Clustered constraint filegroup '{idxFg}' overrides table filegroup '{tableFg}' (warning 7734).",
                                FindingConfidence.High,
                                walker);
                        }
                    }
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(AlterTableAddTableElementStatement node)
            {
                if (node.SchemaObjectName.BaseIdentifier.Value.StartsWith('#')
                    && node.Definition is { TableConstraints: { } constraints }
                    && constraints.OfType<ForeignKeyConstraintDefinition>().FirstOrDefault() is { } fk)
                {
                    owner.EmitBatch4(
                        ControlFlowRiskFindingKind.TempTableForeignKeySkipped,
                        fk,
                        $"FOREIGN KEY constraint on temporary table '{node.SchemaObjectName.BaseIdentifier.Value}' is silently skipped and never enforced (warning 1756).",
                        FindingConfidence.High,
                        walker);
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(AlterIndexStatement node)
            {
                if (node.AlterIndexType == AlterIndexType.Reorganize && _localTranDepth > 0)
                {
                    owner.EmitBatch4(
                        ControlFlowRiskFindingKind.IndexReorganizeInUserTransaction,
                        node,
                        "ALTER INDEX ... REORGANIZE inside an explicit user transaction takes an exclusive X table lock (warning 2553).",
                        FindingConfidence.High,
                        walker);
                }
                else if (node.AlterIndexType == AlterIndexType.Disable)
                {
                    var tableName = SchemaObjectNameHelper.Qualify(node.OnName);
                    if (owner.Catalog.Find(tableName) is { } tbl)
                    {
                        var idxName = node.Name?.Value;
                        var targetIdx = tbl.Indexes.FirstOrDefault(i => string.Equals(i.Name, idxName, StringComparison.OrdinalIgnoreCase));
                        var hasCascade = targetIdx is { IsClustered: true } && (tbl.Indexes.Any(i => !i.IsClustered && !i.IsDisabled) || owner.Catalog.GetIndexedViewsReferencing(tableName).Count > 0)
                            || targetIdx is { IsUnique: true } && owner.Catalog.ForeignKeys.Any(fk => string.Equals(fk.ReferencedTableQualifiedName, tableName, StringComparison.OrdinalIgnoreCase) && !fk.IsDisabled);
                        if (hasCascade)
                        {
                            owner.EmitBatch4(
                                ControlFlowRiskFindingKind.IndexDisableCascade,
                                node,
                                $"Disabling index '{idxName}' on '{tableName}' silently cascades to disable dependent indexes or foreign keys.",
                                FindingConfidence.High,
                                walker);
                        }
                    }
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(AlterTableRebuildStatement node)
            {
                var tableName = SchemaObjectNameHelper.Qualify(node.SchemaObjectName);
                if (owner.Catalog.Find(tableName) is { } tbl && !tbl.Indexes.Any(i => i.IsClustered))
                {
                    var ignoredOpt = node.IndexOptions.FirstOrDefault(o => HeapIgnoredIndexOptions.Contains(o.OptionKind));
                    if (ignoredOpt is not null)
                    {
                        owner.EmitBatch4(
                            ControlFlowRiskFindingKind.HeapRebuildIndexOptionsIgnored,
                            ignoredOpt,
                            $"Option {ignoredOpt.OptionKind} on ALTER TABLE ... REBUILD is ignored for heap '{tableName}' (warning 11414).",
                            FindingConfidence.High,
                            walker);
                    }
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(CreatePartitionFunctionStatement node)
            {
                var values = node.BoundaryValues.Select(TryFoldNumericWithCasts).ToList();
                if (values.Count >= 2 && values.All(v => v.HasValue))
                {
                    for (var i = 1; i < values.Count; i++)
                    {
                        if (values[i]!.Value < values[i - 1]!.Value)
                        {
                            owner.EmitBatch4(
                                ControlFlowRiskFindingKind.PartitioningDdlWarning,
                                node,
                                $"Boundary values in CREATE PARTITION FUNCTION '{node.Name.Value}' are unsorted; SQL Server sorts them when mapping filegroups (warning 7709).",
                                FindingConfidence.High,
                                walker);
                            break;
                        }
                    }
                }

                owner._partitionFunctionBoundaryCounts[node.Name.Value] = node.BoundaryValues.Count;
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(CreatePartitionSchemeStatement node)
            {
                if (owner._partitionFunctionBoundaryCounts.TryGetValue(node.PartitionFunction.Value, out var boundaryCount)
                    && node.FileGroups.Count > boundaryCount + 2)
                {
                    owner.EmitBatch4(
                        ControlFlowRiskFindingKind.PartitioningDdlWarning,
                        node,
                        $"CREATE PARTITION SCHEME '{node.Name.Value}' lists {node.FileGroups.Count} filegroups for {boundaryCount} boundaries; excess filegroups are ignored (warning 7713).",
                        FindingConfidence.High,
                        walker);
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(CreateFullTextIndexStatement node)
            {
                if (node.OnName is not null && !IsChangeTrackingOff(node.Options))
                {
                    var table = owner.Catalog.Find(SchemaObjectNameHelper.Qualify(node.OnName), walker.CurrentProcScope);
                    if (table is not null && node.FullTextIndexColumns.Any(c =>
                        table.FindColumn(c.Name.Value, owner.Catalog.IdentifierComparer)?.Type?.IsLegacyLob == true))
                    {
                        owner.EmitBatch4(
                            ControlFlowRiskFindingKind.FullTextSilentWarning,
                            node,
                            "Full-text change tracking cannot track WRITETEXT or UPDATETEXT operations on legacy text/ntext/image columns (warning 7657).",
                            FindingConfidence.High,
                            walker);
                    }
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(AlterFullTextIndexStatement node)
            {
                if (node.Action is SetSearchPropertyListAlterFullTextIndexAction { WithNoPopulation: true })
                {
                    owner.EmitBatch4(
                        ControlFlowRiskFindingKind.FullTextSilentWarning,
                        node,
                        "ALTER FULLTEXT INDEX ... SET SEARCH PROPERTY LIST ... WITH NO POPULATION truncates the full-text index, leaving queries returning empty/partial results (warning 31202).",
                        FindingConfidence.High,
                        walker);
                }
                else if (node.Action is SetStopListAlterFullTextIndexAction { WithNoPopulation: true })
                {
                    owner.EmitBatch4(
                        ControlFlowRiskFindingKind.FullTextSilentWarning,
                        node,
                        "ALTER FULLTEXT INDEX ... SET STOPLIST ... WITH NO POPULATION puts the full-text index into an inconsistent state (warning 30022).",
                        FindingConfidence.High,
                        walker);
                }

                base.ExplicitVisit(node);
            }

            private static bool IsChangeTrackingOff(IList<FullTextIndexOption> options) =>
                options.OfType<ChangeTrackingFullTextIndexOption>().Any(o => o.Value == ChangeTrackingOption.Off);

            private static bool HasOptimizeForUnknownHint(IList<OptimizerHint>? hints)
            {
                if (hints is null)
                {
                    return false;
                }

                foreach (var hint in hints)
                {
                    if (hint is OptimizeForOptimizerHint opt && (opt.IsForUnknown || opt.Pairs.Any(pair => pair.IsForUnknown)))
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        private sealed class Batch5AggregateFinder(Rule owner, ScopeChain scopeChain, ModuleWalker walker) : TSqlFragmentVisitor
        {
            public override void ExplicitVisit(FunctionCall node)
            {
                if (node.CallTarget is null && AggregateFunctions.Names.Contains(node.FunctionName.Value) && node.Parameters.Count == 1)
                {
                    var fn = node.FunctionName.Value.ToUpperInvariant();
                    var arg = node.Parameters[0];
                    var argType = owner.TypeOf(arg, scopeChain, walker);
                    if (node.UniqueRowFilter == UniqueRowFilter.Distinct)
                    {
                        owner.EmitBatch4(
                            ControlFlowRiskFindingKind.ColumnstoreBatchPushdownDisqualifier,
                            node,
                            $"{fn}(DISTINCT ...) disqualifies columnstore aggregate pushdown.",
                            FindingConfidence.High,
                            walker);
                    }
                    else if (fn is "MIN" or "MAX" && argType is { IsMax: true } && (argType.IsStringFamily || argType.IsBinaryFamily))
                    {
                        owner.EmitBatch4(
                            ControlFlowRiskFindingKind.ColumnstoreBatchPushdownDisqualifier,
                            node,
                            $"{fn}() over a MAX LOB column disqualifies batch-mode HashAgg.",
                            FindingConfidence.High,
                            walker);
                    }
                    else if (fn != "COUNT" && fn != "COUNT_BIG" && argType is { Category: SqlTypeCategory.Float or SqlTypeCategory.Real or SqlTypeCategory.DateTimeOffset or SqlTypeCategory.UniqueIdentifier }
                        || (fn != "COUNT" && fn != "COUNT_BIG" && argType is { Category: SqlTypeCategory.Decimal, Precision: > 18 }))
                    {
                        owner.EmitBatch4(
                            ControlFlowRiskFindingKind.ColumnstoreBatchPushdownDisqualifier,
                            node,
                            $"{fn}() over {argType} disqualifies columnstore aggregate pushdown.",
                            FindingConfidence.High,
                            walker);
                    }
                    else if (ContainsDivideOrModulo(arg))
                    {
                        owner.EmitBatch4(
                            ControlFlowRiskFindingKind.ColumnstoreBatchPushdownDisqualifier,
                            node,
                            $"{fn}() with division or modulo inside the aggregate disqualifies columnstore aggregate pushdown.",
                            FindingConfidence.High,
                            walker);
                    }
                }

                base.ExplicitVisit(node);
            }

            private static bool ContainsDivideOrModulo(ScalarExpression expr) => expr switch
            {
                BinaryExpression { BinaryExpressionType: BinaryExpressionType.Divide or BinaryExpressionType.Modulo } => true,
                BinaryExpression b => ContainsDivideOrModulo(b.FirstExpression) || ContainsDivideOrModulo(b.SecondExpression),
                ParenthesisExpression p => ContainsDivideOrModulo(p.Expression),
                _ => false,
            };
        }

        private sealed class FullTextPredicateFinder : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void ExplicitVisit(FullTextPredicate node) => Found = true;

            public override void ExplicitVisit(FullTextTableReference node) => Found = true;
        }

        private sealed class ColumnNameCollectorVisitor(HashSet<string> names) : TSqlFragmentVisitor
        {
            public override void ExplicitVisit(ColumnReferenceExpression node)
            {
                if (node.MultiPartIdentifier is { Identifiers.Count: > 0 } id)
                {
                    names.Add(id.Identifiers[^1].Value);
                }
            }
        }
    }
}
