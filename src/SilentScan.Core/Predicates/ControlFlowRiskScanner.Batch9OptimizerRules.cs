using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static partial class ControlFlowRiskScanner
{
    internal sealed partial class Rule
    {
        private readonly HashSet<string> _mstvfNames = new(StringComparer.OrdinalIgnoreCase);

        private void OnBatch9EnterScope(TSqlBatch batch, ModuleWalker walker)
        {
            var visitor = new Batch9PreScanVisitor(this, walker);
            batch.Accept(visitor);
        }

        private void InspectBatch9QuerySpecification(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (node.OrderByClause is not null
                || node.GroupByClause is not null
                || node.UniqueRowFilter == UniqueRowFilter.Distinct
                || node.TopRowFilter is not null)
            {
                var projectedCount = CountProjectedColumns(node, scopeChain, walker);
                if (projectedCount > 2046)
                {
                    EmitBatch6(ControlFlowRiskFindingKind.WideExchangeColumnLimit, node, $"Query projects {projectedCount} columns (> 2046 parallel Exchange limit), forcing the entire plan serial", walker);
                }
            }

            if (HasColumnstoreSourceTable(node, walker))
            {
                InspectBatchModeWindowAndSort(node, scopeChain, walker);
            }
        }

        private int CountProjectedColumns(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            var count = 0;
            foreach (var elem in node.SelectElements)
            {
                if (elem is SelectStarExpression star)
                {
                    if (node.FromClause is not null)
                    {
                        var tables = new NodeCollector<NamedTableReference>();
                        node.FromClause.Accept(tables);
                        foreach (var t in tables.Nodes)
                        {
                            if (star.Qualifier is null || star.Qualifier.Identifiers.LastOrDefault()?.Value.Equals(t.Alias?.Value ?? t.SchemaObject.BaseIdentifier.Value, StringComparison.OrdinalIgnoreCase) == true)
                            {
                                var tbl = Catalog.Find(SchemaObjectNameHelper.Qualify(t.SchemaObject), walker.CurrentProcScope);
                                if (tbl is not null)
                                {
                                    count += tbl.Columns.Count;
                                }
                            }
                        }
                    }
                }
                else
                {
                    count++;
                }
            }

            return count;
        }

        private bool HasColumnstoreSourceTable(QuerySpecification node, ModuleWalker walker)
        {
            if (node.FromClause is null)
            {
                return false;
            }

            var tables = new NodeCollector<NamedTableReference>();
            node.FromClause.Accept(tables);
            foreach (var t in tables.Nodes)
            {
                var tbl = Catalog.Find(SchemaObjectNameHelper.Qualify(t.SchemaObject), walker.CurrentProcScope);
                if (tbl is not null && tbl.Indexes.Any(i => !i.IsDisabled && i.IsColumnstore))
                {
                    return true;
                }
            }

            return false;
        }

        private void InspectBatchModeWindowAndSort(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            var fnCollector = new DirectQueryChildCollector<FunctionCall>();
            node.AcceptChildren(fnCollector);
            foreach (var fn in fnCollector.Nodes)
            {
                if (fn.OverClause is null)
                {
                    continue;
                }

                var name = fn.FunctionName.Value.ToUpperInvariant();
                if (name == "FIRST_VALUE")
                {
                    EmitBatch6(ControlFlowRiskFindingKind.BatchModeWindowOrSortDisqualifier, fn, "FIRST_VALUE() is not supported in Batch-Mode Window Aggregate and falls back to Row Mode", walker);
                    return;
                }

                if (name == "LAST_VALUE" && !IsSingleOffsetSameDirectionFrame(fn.OverClause.WindowFrameClause))
                {
                    EmitBatch6(ControlFlowRiskFindingKind.BatchModeWindowOrSortDisqualifier, fn, "LAST_VALUE() without a 1-row same-direction frame falls back to Row Mode", walker);
                    return;
                }

                if (name == "NTILE" && fn.Parameters.Count > 0 && UnwrapParens(fn.Parameters[0]) is not Literal)
                {
                    EmitBatch6(ControlFlowRiskFindingKind.BatchModeWindowOrSortDisqualifier, fn, "NTILE() with non-constant argument falls back to Row Mode", walker);
                    return;
                }

                if (fn.OverClause.WindowFrameClause is { } frame && !IsBatchEligibleWindowFrame(name, frame))
                {
                    EmitBatch6(ControlFlowRiskFindingKind.BatchModeWindowOrSortDisqualifier, fn, $"{name}() with sliding window frame falls back to Row Mode", walker);
                    return;
                }
            }

            if (node.OrderByClause is { } orderBy)
            {
                if (CountProjectedColumns(node, scopeChain, walker) > 1024)
                {
                    EmitBatch6(ControlFlowRiskFindingKind.BatchModeWindowOrSortDisqualifier, orderBy, "Sort with > 1024 output columns falls back to Row Mode", walker);
                    return;
                }

                if ((Catalog.CompatibilityLevel ?? 170) < 170)
                {
                    foreach (var elem in orderBy.OrderByElements)
                    {
                        var sortType = TypeOf(elem.Expression, scopeChain, walker);
                        if (sortType is { IsMax: true } or { IsLegacyLob: true })
                        {
                            EmitBatch6(ControlFlowRiskFindingKind.BatchModeWindowOrSortDisqualifier, elem, "LOB sort key below compatibility level 170 falls back to Row Mode Sort", walker);
                            return;
                        }
                    }
                }
            }
        }

        private static bool IsSingleOffsetSameDirectionFrame(WindowFrameClause? frame)
        {
            if (frame?.Top is not { } top || frame.Bottom is not { } bottom)
            {
                return false;
            }

            return ((top.WindowDelimiterType == WindowDelimiterType.ValuePreceding && bottom.WindowDelimiterType == WindowDelimiterType.ValuePreceding)
                || (top.WindowDelimiterType == WindowDelimiterType.ValueFollowing && bottom.WindowDelimiterType == WindowDelimiterType.ValueFollowing))
                && LiteralComparisonFolder.TryFoldToNumeric(top.OffsetValue) == 1m
                && LiteralComparisonFolder.TryFoldToNumeric(bottom.OffsetValue) == 1m;
        }

        private static bool IsBatchEligibleWindowFrame(string fnName, WindowFrameClause frame)
        {
            var top = frame.Top;
            var bottom = frame.Bottom;
            if (top is null)
            {
                return true;
            }

            if (top.WindowDelimiterType == WindowDelimiterType.UnboundedPreceding
                && (bottom is null || bottom.WindowDelimiterType is WindowDelimiterType.CurrentRow or WindowDelimiterType.UnboundedFollowing))
            {
                return fnName != "LAST_VALUE";
            }

            return (fnName == "LAST_VALUE" || fnName == "COUNT_BIG") && IsSingleOffsetSameDirectionFrame(frame);
        }

        private void InspectBatch9InsertStatement(InsertStatement node, ModuleWalker walker)
        {
            if (node.InsertSpecification is not
                {
                    Target: NamedTableReference { TableHints: var hints } target,
                    InsertSource: SelectInsertSource { Select: QuerySpecification { FromClause: not null } },
                }
                || !hints.Any(h => h.HintKind == TableHintKind.TabLock)
                || (Catalog.CompatibilityLevel is < 130))
            {
                return;
            }

            var table = DmlWriteTargetResolver.FindTable(target, walker.CurrentProcScope, Catalog);
            if (table is null || table.Kind != CatalogTableKind.Table)
            {
                return;
            }

            var hasEnabledClusteredRowstore = table.Indexes.Any(i => !i.IsDisabled && i.IsClustered && !i.IsColumnstore);
            var hasEnabledNonclusteredRowstore = table.Indexes.Any(i => !i.IsDisabled && !i.IsClustered && !i.IsColumnstore);
            if (!hasEnabledClusteredRowstore && hasEnabledNonclusteredRowstore)
            {
                EmitBatch6(ControlFlowRiskFindingKind.TablockInsertWithNciForcedSerial, node, $"INSERT ... WITH (TABLOCK) into '{table.QualifiedName}' with enabled nonclustered index(es) forces the Insert zone serial", walker);
            }
        }

        private void InspectBatch9UpdateStatement(UpdateStatement node, ModuleWalker walker)
        {
            var spec = node.UpdateSpecification;
            if (spec?.Target is null || ResolveDmlTargetName(spec.Target, spec.FromClause) is not { } targetName)
            {
                return;
            }

            var table = Catalog.Find(SchemaObjectNameHelper.Qualify(targetName), walker.CurrentProcScope);
            if (table is null)
            {
                return;
            }

            var jsonIndexedCols = new HashSet<string>(
                table.Indexes.Where(i => !i.IsDisabled && i.IsJsonIndex).SelectMany(i => i.KeyColumns),
                StringComparer.OrdinalIgnoreCase);

            var modifiesJsonIndexedCol = false;
            var modifiesLobCol = false;

            foreach (var setClause in spec.SetClauses.OfType<AssignmentSetClause>())
            {
                var colName = setClause.Column?.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value;
                if (colName is null)
                {
                    continue;
                }

                if (jsonIndexedCols.Contains(colName)
                    || (table.Indexes.Any(i => !i.IsDisabled && i.IsJsonIndex) && table.FindColumn(colName, Catalog.IdentifierComparer)?.Type?.Category == SqlTypeCategory.Json))
                {
                    modifiesJsonIndexedCol = true;
                }

                var colType = table.FindColumn(colName, Catalog.IdentifierComparer)?.Type;
                if (IsLobType(colType))
                {
                    modifiesLobCol = true;
                }
            }

            foreach (var mutator in spec.SetClauses.OfType<FunctionCallSetClause>())
            {
                var colName = mutator.MutatorFunction?.CallTarget is MultiPartIdentifierCallTarget target
                    ? target.MultiPartIdentifier.Identifiers.LastOrDefault()?.Value
                    : null;
                if (colName is not null && IsLobType(table.FindColumn(colName, Catalog.IdentifierComparer)?.Type))
                {
                    modifiesLobCol = true;
                }
            }

            if (modifiesJsonIndexedCol)
            {
                EmitBatch6(ControlFlowRiskFindingKind.NoParallelForJsonIndexUpdate, node, $"UPDATE modifying JSON-indexed column on '{table.QualifiedName}' forces the entire plan serial", walker);
            }

            if (modifiesLobCol && IsSelfReferencingTarget(table, spec.Target, spec.FromClause, spec.WhereClause, walker))
            {
                EmitBatch6(ControlFlowRiskFindingKind.LobSelfReferencingDml, node, $"Self-referencing UPDATE modifying a LOB column on '{table.QualifiedName}' forces the entire plan serial", walker);
            }
        }

        private void InspectBatch9DeleteStatement(DeleteStatement node, ModuleWalker walker)
        {
            var spec = node.DeleteSpecification;
            if (spec?.Target is null || ResolveDmlTargetName(spec.Target, spec.FromClause) is not { } targetName)
            {
                return;
            }

            var table = Catalog.Find(SchemaObjectNameHelper.Qualify(targetName), walker.CurrentProcScope);
            if (table is null || !table.Columns.Any(c => IsLobType(c.Type)))
            {
                return;
            }

            if (IsSelfReferencingTarget(table, spec.Target, spec.FromClause, spec.WhereClause, walker))
            {
                EmitBatch6(ControlFlowRiskFindingKind.LobSelfReferencingDml, node, $"Self-referencing DELETE on LOB table '{table.QualifiedName}' forces the entire plan serial", walker);
            }
        }

        private void InspectBatch9MergeStatement(MergeStatement node, ModuleWalker walker)
        {
            var spec = node.MergeSpecification;
            if (spec?.Target is null)
            {
                return;
            }

            var table = DmlWriteTargetResolver.FindTable(spec.Target, walker.CurrentProcScope, Catalog);
            if (table is null || !table.Indexes.Any(i => !i.IsDisabled && i.IsJsonIndex))
            {
                return;
            }

            var jsonIndexedCols = new HashSet<string>(
                table.Indexes.Where(i => !i.IsDisabled && i.IsJsonIndex).SelectMany(i => i.KeyColumns),
                StringComparer.OrdinalIgnoreCase);

            foreach (var action in spec.ActionClauses)
            {
                if (action.Action is UpdateMergeAction update)
                {
                    foreach (var setClause in update.SetClauses.OfType<AssignmentSetClause>())
                    {
                        var colName = setClause.Column?.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value;
                        if (colName is not null && (jsonIndexedCols.Contains(colName) || table.FindColumn(colName, Catalog.IdentifierComparer)?.Type?.Category == SqlTypeCategory.Json))
                        {
                            EmitBatch6(ControlFlowRiskFindingKind.NoParallelForJsonIndexUpdate, node, $"MERGE modifying JSON-indexed column on '{table.QualifiedName}' forces the entire plan serial", walker);
                            return;
                        }
                    }
                }
            }
        }

        private bool IsSelfReferencingTarget(CatalogTable table, TableReference target, FromClause? fromClause, WhereClause? whereClause, ModuleWalker walker)
        {
            var subTableCount = 0;
            if (fromClause is not null)
            {
                var fromRefs = new NodeCollector<NamedTableReference>();
                fromClause.Accept(fromRefs);
                foreach (var r in fromRefs.Nodes)
                {
                    if (DmlWriteTargetResolver.FindTable(r, walker.CurrentProcScope, Catalog)?.QualifiedName.Equals(table.QualifiedName, StringComparison.OrdinalIgnoreCase) == true)
                    {
                        subTableCount++;
                    }
                }
            }

            if (subTableCount > 1)
            {
                return true;
            }

            if (whereClause is not null)
            {
                var whereRefs = new NodeCollector<NamedTableReference>();
                whereClause.Accept(whereRefs);
                if (whereRefs.Nodes.Any(r => DmlWriteTargetResolver.FindTable(r, walker.CurrentProcScope, Catalog)?.QualifiedName.Equals(table.QualifiedName, StringComparison.OrdinalIgnoreCase) == true))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsLobType(SqlType? type) =>
            type is { IsMax: true } or { IsLegacyLob: true } or { Category: SqlTypeCategory.Xml or SqlTypeCategory.Json };

        private sealed class Batch9PreScanVisitor(Rule owner, ModuleWalker walker) : TSqlFragmentVisitor
        {
            public override void ExplicitVisit(CreateFunctionStatement node) => RecordMstvf(node);
            public override void ExplicitVisit(AlterFunctionStatement node) => RecordMstvf(node);
            public override void ExplicitVisit(CreateOrAlterFunctionStatement node) => RecordMstvf(node);

            private void RecordMstvf(FunctionStatementBody node)
            {
                if (node.ReturnType is TableValuedFunctionReturnType && node.Name is not null)
                {
                    owner._mstvfNames.Add(NormalizeObjectKey(node.Name));
                    owner._mstvfNames.Add(node.Name.BaseIdentifier.Value);
                }
            }

            public override void ExplicitVisit(SchemaObjectFunctionTableReference node)
            {
                if (node.SchemaObject is not null
                    && (owner._mstvfNames.Contains(NormalizeObjectKey(node.SchemaObject))
                        || owner._mstvfNames.Contains(node.SchemaObject.BaseIdentifier.Value))
                    && node.Parameters.Any(p => UnwrapParens(p) is not (Literal or VariableReference)))
                {
                    owner.EmitBatch6(ControlFlowRiskFindingKind.MstvfWithNonConstantArgument, node, $"MSTVF '{NormalizeObjectKey(node.SchemaObject)}' called with non-constant/non-parameter argument forces the entire plan serial", walker);
                }

                base.ExplicitVisit(node);
            }
        }
    }
}
