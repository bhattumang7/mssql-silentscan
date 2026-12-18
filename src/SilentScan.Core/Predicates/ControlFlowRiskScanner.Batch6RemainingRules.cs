using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static partial class ControlFlowRiskScanner
{
    internal sealed partial class Rule
    {
        private readonly HashSet<string> _rlsBlockTables = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _rlsFilterTables = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _scriptInsteadOfTriggerTables = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<(int Line, int Column)> _emittedBackslashTokens = [];
        private readonly HashSet<TSqlFragment> _emittedBatch6Nodes = [];
        private readonly Stack<bool> _selectIntoStack = [];

        private void OnBatch6EnterScope(TSqlBatch batch, ModuleWalker walker)
        {
            _emittedBackslashTokens.Clear();
            _selectIntoStack.Clear();

            InspectBackslashNewlineTokens(batch, walker);

            var preScan = new Batch6PreScanVisitor(this, walker);
            batch.Accept(preScan);
        }

        public void OnEnterSelectStatementScope(SelectStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            _selectIntoStack.Push(node.Into is not null);

        public void OnLeaveSelectStatementScope(SelectStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (_selectIntoStack.Count > 0)
            {
                _selectIntoStack.Pop();
            }
        }

        private void InspectBatch6QuerySpecification(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            InspectMultipleDistinctAggregates(node, walker);
            InspectRepeatedSubqueries(node, walker);
            InspectBatch6LikePredicates(node, scopeChain, walker);

            if ((_selectIntoStack.Count > 0 && _selectIntoStack.Peek()) || _insertSelectTargets.ContainsKey(node))
            {
                InspectSelectIntoMaskedColumns(node, scopeChain, walker);
            }
        }

        private void InspectBatch6LikePredicates(TSqlFragment root, ScopeChain scopeChain, ModuleWalker walker)
        {
            var collector = new DirectQueryChildCollector<LikePredicate>();
            root.AcceptChildren(collector);
            foreach (var like in collector.Nodes)
            {
                if (UnwrapParens(like.SecondExpression) is StringLiteral
                    && TypeOf(like.FirstExpression, scopeChain, walker)?.Category is
                        SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime or SqlTypeCategory.Float
                        or SqlTypeCategory.Real or SqlTypeCategory.Money or SqlTypeCategory.SmallMoney
                    && _emittedBatch6Nodes.Add(like))
                {
                    EmitBatch6(ControlFlowRiskFindingKind.LikeOnNonStringStyleZero, like, "LIKE on non-string column/expression uses implicit style 0 conversion", walker);
                }
            }
        }

        private void InspectBatch6FunctionCall(FunctionCall node, ModuleWalker walker)
        {
            var name = node.FunctionName.Value.ToUpperInvariant();
            if (name == "EOMONTH" && node.CallTarget is null && node.Parameters.Count == 2 && UnwrapParens(node.Parameters[1]) is NullLiteral)
            {
                EmitBatch6(ControlFlowRiskFindingKind.EomonthNullMonthAsZero, node, "EOMONTH(start_date, NULL) ignores NULL and uses 0 months", walker);
                return;
            }

            if (node.CallTarget is not null)
            {
                return;
            }

            var intArgIndices = name switch
            {
                "SUBSTRING" when node.Parameters.Count >= 3 => new[] { 1, 2 },
                "REPLICATE" when node.Parameters.Count == 2 => new[] { 1 },
                "SPACE" or "CHAR" or "NCHAR" when node.Parameters.Count == 1 => new[] { 0 },
                "STUFF" when node.Parameters.Count == 4 => new[] { 1, 2 },
                "CHARINDEX" when node.Parameters.Count >= 3 => new[] { 2 },
                "DATEFROMPARTS" when node.Parameters.Count == 3 => new[] { 0, 1, 2 },
                "ROUND" when node.Parameters.Count >= 2 => new[] { 1 },
                _ => null,
            };

            if (intArgIndices is null)
            {
                return;
            }

            var scope = walker.CurrentScopeChain();
            foreach (var index in intArgIndices)
            {
                var arg = node.Parameters[index];
                if (HasFractionalNumericValueOrType(arg, scope, walker))
                {
                    EmitBatch6(ControlFlowRiskFindingKind.BuiltinIntArgTruncated, arg, $"{name} integer argument is silently truncated", walker);
                    break;
                }
            }
        }

        private void InspectBatch6LeftRightCall(ScalarExpression lengthArg, ModuleWalker walker, string fnName)
        {
            if (HasFractionalNumericValueOrType(lengthArg, walker.CurrentScopeChain(), walker))
            {
                EmitBatch6(ControlFlowRiskFindingKind.BuiltinIntArgTruncated, lengthArg, $"{fnName} integer length argument is silently truncated", walker);
            }
        }

        private void InspectBatch6InsertStatement(InsertStatement node, ModuleWalker walker)
        {
            var spec = node.InsertSpecification;
            if (spec?.Target is NamedTableReference targetRef)
            {
                CheckRlsBlockBypass(targetRef.SchemaObject, node, walker);
            }
        }

        private void InspectBatch6UpdateStatement(UpdateStatement node, ModuleWalker walker)
        {
            var spec = node.UpdateSpecification;
            if (spec is null)
            {
                return;
            }

            if (ResolveDmlTargetName(spec.Target, spec.FromClause) is { } targetName)
            {
                CheckRlsBlockBypass(targetName, node, walker);
                CheckRlsFilterNoop(targetName, node, walker);

                if (DmlWriteTargetResolver.FindTable(spec.Target, walker.CurrentProcScope, catalog) is { } table)
                {
                    InspectUniqueKeyUpdate(spec, table, walker);
                }
            }
        }

        private void InspectBatch6DeleteStatement(DeleteStatement node, ModuleWalker walker)
        {
            var spec = node.DeleteSpecification;
            if (spec is null)
            {
                return;
            }

            if (ResolveDmlTargetName(spec.Target, spec.FromClause) is { } targetName)
            {
                CheckRlsBlockBypass(targetName, node, walker);
                CheckRlsFilterNoop(targetName, node, walker);
            }
        }

        private void InspectBatch6MergeStatement(MergeStatement node, ModuleWalker walker)
        {
            if (node.MergeSpecification?.Target is NamedTableReference targetRef)
            {
                CheckRlsBlockBypass(targetRef.SchemaObject, node, walker);
                CheckRlsFilterNoop(targetRef.SchemaObject, node, walker);
            }
        }

        private void CheckRlsBlockBypass(SchemaObjectName targetName, TSqlFragment node, ModuleWalker walker)
        {
            var key = NormalizeObjectKey(targetName);
            if (!_rlsBlockTables.Contains(key))
            {
                return;
            }

            var bareName = targetName.BaseIdentifier.Value;
            var hasInsteadOfTrigger = _scriptInsteadOfTriggerTables.Contains(key)
                || _scriptInsteadOfTriggerTables.Contains(bareName)
                || Catalog.TriggerEvents.Any(t =>
                    !t.IsDisabled
                    && t.IsInsteadOf
                    && (t.TableQualifiedName.Equals(key, StringComparison.OrdinalIgnoreCase)
                        || t.TableQualifiedName.EndsWith("." + bareName, StringComparison.OrdinalIgnoreCase)));

            if (hasInsteadOfTrigger && _emittedBatch6Nodes.Add(node))
            {
                EmitBatch6(ControlFlowRiskFindingKind.RlsBlockPredicateBypassedByInsteadOfTrigger, node, $"RLS BLOCK PREDICATE on '{key}' is bypassed by enabled INSTEAD OF trigger", walker);
            }
        }

        private void CheckRlsFilterNoop(SchemaObjectName targetName, TSqlFragment node, ModuleWalker walker)
        {
            var key = NormalizeObjectKey(targetName);
            if (_rlsFilterTables.Contains(key) && _emittedBatch6Nodes.Add(node))
            {
                EmitBatch6(ControlFlowRiskFindingKind.RlsFilterPredicateSilentDmlNoop, node, $"DML on '{key}' may silently affect 0 rows under RLS FILTER PREDICATE", walker);
            }
        }

        private void InspectSelectIntoMaskedColumns(QuerySpecification select, ScopeChain scopeChain, ModuleWalker walker)
        {
            var colCollector = new NodeCollector<ColumnReferenceExpression>();
            foreach (var element in select.SelectElements)
            {
                element.Accept(colCollector);
            }

            foreach (var colRef in colCollector.Nodes)
            {
                var resolved = walker.ResolveCatalogColumn(colRef, scopeChain)?.Column;
                if (resolved?.IsMasked == true)
                {
                    EmitBatch6(ControlFlowRiskFindingKind.DdmPersistedByInsertOrSelectInto, colRef, $"Masked column '{resolved.Name}' is read into INSERT/SELECT INTO", walker);
                    break;
                }
            }
        }

        private void InspectUniqueKeyUpdate(UpdateSpecification spec, CatalogTable table, ModuleWalker walker)
        {
            var uniqueColumns = new HashSet<string>(
                table.Indexes.Where(i => !i.IsDisabled && i.IsUnique).SelectMany(i => i.KeyColumns),
                StringComparer.OrdinalIgnoreCase);

            if (uniqueColumns.Count == 0)
            {
                return;
            }

            foreach (var setClause in spec.SetClauses.OfType<AssignmentSetClause>())
            {
                var colName = setClause.Column?.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value;
                if (colName is not null && uniqueColumns.Contains(colName) && !IsSimpleConstantExpression(setClause.NewValue))
                {
                    EmitBatch6(ControlFlowRiskFindingKind.UniqueKeyUpdateWideSpool, setClause, $"Non-constant UPDATE to unique key column '{colName}' may force wide Eager Spool", walker);
                    break;
                }
            }
        }

        private static bool IsSimpleConstantExpression(ScalarExpression? expr)
        {
            var unwrapped = UnwrapParens(expr);
            return unwrapped is Literal or VariableReference;
        }

        private void InspectMultipleDistinctAggregates(QuerySpecification node, ModuleWalker walker)
        {
            var collector = new DirectQueryChildCollector<FunctionCall>();
            node.AcceptChildren(collector);

            var distinctArgs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var fn in collector.Nodes)
            {
                if (fn.UniqueRowFilter == UniqueRowFilter.Distinct && fn.Parameters.Count > 0)
                {
                    distinctArgs.Add(FragmentTextRenderer.Render(fn.Parameters[0]));
                }
            }

            if (distinctArgs.Count >= 2)
            {
                EmitBatch6(ControlFlowRiskFindingKind.MultipleDistinctAggregatesReread, node, "Multiple DISTINCT aggregates over different expressions force spools or repeated reads", walker);
            }
        }

        private void InspectRepeatedSubqueries(QuerySpecification node, ModuleWalker walker)
        {
            var scalarCollector = new DirectQueryChildCollector<ScalarSubquery>();
            node.AcceptChildren(scalarCollector);
            var seenScalars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var sub in scalarCollector.Nodes)
            {
                if (!seenScalars.Add(FragmentTextRenderer.Render(sub)))
                {
                    EmitBatch6(ControlFlowRiskFindingKind.RepeatedScalarSubqueryOrExists, sub, "Repeated identical scalar subquery in the same query block", walker);
                    return;
                }
            }

            var existsCollector = new DirectQueryChildCollector<ExistsPredicate>();
            node.AcceptChildren(existsCollector);
            var seenExists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var exists in existsCollector.Nodes)
            {
                if (!seenExists.Add(FragmentTextRenderer.Render(exists)))
                {
                    EmitBatch6(ControlFlowRiskFindingKind.RepeatedScalarSubqueryOrExists, exists, "Repeated identical EXISTS predicate in the same query block", walker);
                    return;
                }
            }
        }

        private void InspectBackslashNewlineTokens(TSqlBatch batch, ModuleWalker walker)
        {
            var tokens = batch.ScriptTokenStream;
            if (tokens is null)
            {
                return;
            }

            for (var i = Math.Max(0, batch.FirstTokenIndex); i <= batch.LastTokenIndex && i < tokens.Count; i++)
            {
                var token = tokens[i];
                if (token.TokenType is not (TSqlTokenType.AsciiStringLiteral or TSqlTokenType.UnicodeStringLiteral or TSqlTokenType.HexLiteral))
                {
                    continue;
                }

                if (token.Text is not null
                    && (token.Text.Contains("\\\r\n", StringComparison.Ordinal) || token.Text.Contains("\\\n", StringComparison.Ordinal))
                    && _emittedBackslashTokens.Add((token.Line, token.Column)))
                {
                    Findings.Add(new ControlFlowRiskFinding(
                        ControlFlowRiskFindingKind.StringLiteralBackslashNewlineContinuation,
                        CurrentModule(walker),
                        sourcePath,
                        token.Line,
                        token.Column,
                        "Backslash immediately before newline in literal is silently stripped by SQL Server",
                        FindingConfidence.High));
                }
            }
        }

        private void EmitBatch6(ControlFlowRiskFindingKind kind, TSqlFragment node, string detail, ModuleWalker walker) =>
            EmitBatch4(kind, node, detail, FindingConfidence.Medium, walker);

        private bool HasFractionalNumericValueOrType(ScalarExpression expr, ScopeChain scope, ModuleWalker walker)
        {
            var unwrapped = UnwrapParens(expr);
            if (unwrapped is NumericLiteral num)
            {
                var dot = num.Value.IndexOf('.');
                return dot >= 0 && num.Value[(dot + 1)..].Any(c => c is >= '1' and <= '9');
            }

            if (unwrapped is RealLiteral real
                && double.TryParse(real.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            {
                return d != Math.Truncate(d);
            }

            if (unwrapped is IntegerLiteral)
            {
                return false;
            }

            var type = TypeOf(expr, scope, walker);
            return type is { Category: SqlTypeCategory.Decimal, Scale: > 0 }
                or { Category: SqlTypeCategory.Float or SqlTypeCategory.Real };
        }

        private static ScalarExpression? UnwrapParens(ScalarExpression? expr)
        {
            while (expr is ParenthesisExpression p)
            {
                expr = p.Expression;
            }

            return expr;
        }

        private static string NormalizeObjectKey(SchemaObjectName name)
        {
            var schema = name.SchemaIdentifier?.Value;
            var obj = name.BaseIdentifier.Value;
            return string.IsNullOrEmpty(schema) ? obj : $"{schema}.{obj}";
        }

        private static SchemaObjectName? ResolveDmlTargetName(TableReference? target, FromClause? fromClause)
        {
            if (target is NamedTableReference direct)
            {
                if (fromClause is not null)
                {
                    var alias = direct.SchemaObject.BaseIdentifier.Value;
                    var aliased = FindTableByAlias(fromClause.TableReferences, alias);
                    if (aliased is not null)
                    {
                        return aliased.SchemaObject;
                    }
                }

                return direct.SchemaObject;
            }

            return null;
        }

        private static NamedTableReference? FindTableByAlias(IList<TableReference> refs, string alias)
        {
            foreach (var r in refs)
            {
                if (r is NamedTableReference ntr && string.Equals(ntr.Alias?.Value, alias, StringComparison.OrdinalIgnoreCase))
                {
                    return ntr;
                }

                if (r is JoinTableReference join)
                {
                    var found = FindTableByAlias([join.FirstTableReference, join.SecondTableReference], alias);
                    if (found is not null)
                    {
                        return found;
                    }
                }
            }

            return null;
        }

        private static int? RaiseErrorSeverity(RaiseErrorStatement raise) =>
            UnwrapParens(raise.SecondParameter) is IntegerLiteral lit && int.TryParse(lit.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sev)
                ? sev
                : null;

        private sealed class NodeCollector<T> : TSqlFragmentVisitor where T : TSqlFragment
        {
            public List<T> Nodes { get; } = [];

            public override void Visit(TSqlFragment fragment)
            {
                if (fragment is T match)
                {
                    Nodes.Add(match);
                }

                base.Visit(fragment);
            }
        }

        private sealed class DirectQueryChildCollector<T> : TSqlFragmentVisitor where T : TSqlFragment
        {
            public List<T> Nodes { get; } = [];

            public override void Visit(TSqlFragment fragment)
            {
                if (fragment is T match)
                {
                    Nodes.Add(match);
                    if (typeof(T) == typeof(ScalarSubquery) || typeof(T) == typeof(ExistsPredicate))
                    {
                        return;
                    }
                }

                if (fragment is QuerySpecification)
                {
                    return;
                }

                base.Visit(fragment);
            }
        }

        private sealed class Batch6PreScanVisitor(Rule owner, ModuleWalker walker) : TSqlFragmentVisitor
        {
            public override void ExplicitVisit(CreateSecurityPolicyStatement node)
            {
                RecordSecurityPolicy(node);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(AlterSecurityPolicyStatement node)
            {
                RecordSecurityPolicy(node);
                base.ExplicitVisit(node);
            }

            private void RecordSecurityPolicy(SecurityPolicyStatement node)
            {
                var isOff = node.SecurityPolicyOptions.Any(o => o.OptionKind == SecurityPolicyOptionKind.State && o.OptionState == OptionState.Off);
                if (isOff)
                {
                    return;
                }

                foreach (var action in node.SecurityPredicateActions)
                {
                    if (action.ActionType == SecurityPredicateActionType.Drop || action.TargetObjectName is null)
                    {
                        continue;
                    }

                    var key = NormalizeObjectKey(action.TargetObjectName);
                    if (action.SecurityPredicateType == SecurityPredicateType.Block)
                    {
                        owner._rlsBlockTables.Add(key);
                    }
                    else if (action.SecurityPredicateType == SecurityPredicateType.Filter)
                    {
                        owner._rlsFilterTables.Add(key);
                    }
                }
            }

            public override void ExplicitVisit(CreateTriggerStatement node)
            {
                RecordInsteadOfTrigger(node);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(CreateOrAlterTriggerStatement node)
            {
                RecordInsteadOfTrigger(node);
                base.ExplicitVisit(node);
            }

            private void RecordInsteadOfTrigger(TriggerStatementBody node)
            {
                if (node.TriggerType == TriggerType.InsteadOf && node.TriggerObject?.Name is { } target)
                {
                    owner._scriptInsteadOfTriggerTables.Add(NormalizeObjectKey(target));
                    owner._scriptInsteadOfTriggerTables.Add(target.BaseIdentifier.Value);
                }
            }

            public override void Visit(TSqlFragment fragment)
            {
                if (fragment is PrimaryExpression pe
                    && pe.Collation?.Value is { } targetCollation
                    && CollationCodePageCatalog.TryGetCodePage(targetCollation) is { } targetPage)
                {
                    var srcType = UncollatedSourceType(pe);
                    var srcCollationName = srcType?.Collation?.Name ?? owner.Catalog.DefaultCollation?.Name ?? "SQL_Latin1_General_CP1_CI_AS";
                    if (srcType is { IsNonUnicodeString: true }
                        && srcType.Collation is not { IsUtf8: true }
                        && CollationCodePageCatalog.TryGetCodePage(srcCollationName) is { } srcPage
                        && srcPage != targetPage
                        && owner._emittedBatch6Nodes.Add(pe))
                    {
                        owner.EmitBatch6(ControlFlowRiskFindingKind.CollateCodePageCorruption, pe, $"COLLATE changes code page from {srcPage} to {targetPage} and may corrupt characters", walker);
                    }
                }

                base.Visit(fragment);
            }

            private SqlType? UncollatedSourceType(PrimaryExpression node) => node switch
            {
                CastCall c => SqlTypeReferenceResolver.Resolve(c.DataType, columnCollation: null, owner.Catalog.TypeAliases),
                ConvertCall cv => SqlTypeReferenceResolver.Resolve(cv.DataType, columnCollation: null, owner.Catalog.TypeAliases),
                StringLiteral sl => sl.IsNational ? null : new SqlType(SqlTypeCategory.VarChar, Collation: owner.Catalog.DefaultCollation),
                ColumnReferenceExpression col => walker.ResolveCatalogColumn(col, walker.CurrentScopeChain())?.Column.Type,
                VariableReference vr => owner._declaredVariableTypes.GetValueOrDefault(vr.Name),
                ParenthesisExpression pe => owner.TypeOf(pe.Expression, walker.CurrentScopeChain(), walker),
                _ => null,
            };

            public override void ExplicitVisit(MoneyLiteral node)
            {
                var dot = node.Value.IndexOf('.');
                if (dot >= 0 && node.Value.Length - dot - 1 > 4 && node.Value[(dot + 5)..].Any(c => c is >= '1' and <= '9'))
                {
                    owner.EmitBatch6(ControlFlowRiskFindingKind.MoneyLiteralRounding, node, $"MONEY literal '{node.Value}' has more than 4 fractional digits and is rounded", walker);
                }

                base.ExplicitVisit(node);
            }

            public override void Visit(TSqlStatement node)
            {
                if (node is not (BeginEndBlockStatement or IfStatement or WhileStatement or TryCatchStatement))
                {
                    var nvCollector = new NodeCollector<NextValueForExpression>();
                    node.Accept(nvCollector);
                    if (nvCollector.Nodes.Count >= 2)
                    {
                        var seenSeqs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var nv in nvCollector.Nodes)
                        {
                            var seqKey = NormalizeObjectKey(nv.SequenceName);
                            if (!seenSeqs.Add(seqKey))
                            {
                                owner.EmitBatch6(ControlFlowRiskFindingKind.RepeatedNextValueForSameSequence, nv, $"Repeated NEXT VALUE FOR '{seqKey}' in one statement returns the same value per row", walker);
                                break;
                            }
                        }
                    }
                }

                base.Visit(node);
            }

            public override void ExplicitVisit(StatementList node)
            {
                CheckRaiserrorFollowedByAtAtError(node.Statements);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(TSqlBatch node)
            {
                CheckRaiserrorFollowedByAtAtError(node.Statements);
                base.ExplicitVisit(node);
            }

            private void CheckRaiserrorFollowedByAtAtError(IList<TSqlStatement> statements)
            {
                for (var i = 0; i < statements.Count; i++)
                {
                    if (statements[i] is RaiseErrorStatement raise
                        && RaiseErrorSeverity(raise) is <= 10
                        && !raise.RaiseErrorOptions.HasFlag(RaiseErrorOptions.SetError))
                    {
                        var hasErrorCheck = false;
                        for (var j = i + 1; j < statements.Count; j++)
                        {
                            var gvCollector = new NodeCollector<GlobalVariableExpression>();
                            statements[j].Accept(gvCollector);
                            if (gvCollector.Nodes.Any(g => g.Name.Equals("@@ERROR", StringComparison.OrdinalIgnoreCase)))
                            {
                                hasErrorCheck = true;
                                break;
                            }
                        }

                        if (hasErrorCheck && owner._emittedBatch6Nodes.Add(raise))
                        {
                            owner.EmitBatch6(ControlFlowRiskFindingKind.RaiserrorLowSeverityLeavesErrorZero, raise, "RAISERROR with severity <= 10 without WITH SETERROR leaves @@ERROR = 0", walker);
                        }
                    }
                }
            }
        }
    }
}
