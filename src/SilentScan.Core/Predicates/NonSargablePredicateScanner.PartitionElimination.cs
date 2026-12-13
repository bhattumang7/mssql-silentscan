using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static partial class NonSargablePredicateScanner
{
    private sealed partial class Rule
    {
        private readonly record struct PartitionCandidate(
            ScalarExpression Wrapper, string PartitionColumn, string TableQualifiedName, string Detail,
            SargabilityFindingKind Kind = SargabilityFindingKind.PartitionEliminationLost);

        private enum PartitionLeafKind
        {
            Other,
            Bare,
            Wrapped,
            Converted,
        }

        private readonly record struct PartitionLeafClass(PartitionLeafKind Kind, string? Table, string? Column, ScalarExpression? Cause, string? Detail);

        private static readonly PartitionLeafClass NotPartitioned = new(PartitionLeafKind.Other, null, null, null, null);

        private readonly List<PartitionCandidate> _partitionCandidates = [];

        private Dictionary<string, int> _predicateColumnNameCounts = [];

        private Dictionary<string, int> _partitionOrBareReferences = [];

        private HashSet<TSqlFragment> _partitionOrLeaves = new(ReferenceEqualityComparer.Instance);

        private HashSet<TSqlFragment> _recompileScopes = new(ReferenceEqualityComparer.Instance);

        private bool _partitionStatementRecompiles;

        private IReadOnlyList<BooleanExpression> _partitionTopLevel = [];

        private TSqlFragment? _partitionLeaf;

        private void BeginPartitionStatement(TSqlFragment statement, IEnumerable<BooleanExpression> everyPredicate, IEnumerable<BooleanExpression> eligiblePredicates)
        {
            _partitionCandidates.Clear();
            _partitionOrLeaves.Clear();
            _partitionOrBareReferences = new Dictionary<string, int>(catalog.IdentifierComparer);
            _partitionStatementRecompiles = _recompileScopes.Contains(statement);
            _partitionTopLevel = [.. eligiblePredicates.SelectMany(PredicateTreeWalker.FlattenAnd)];
            _predicateColumnNameCounts = new Dictionary<string, int>(catalog.IdentifierComparer);
            foreach (var predicate in everyPredicate)
            {
                var references = new ColumnAliasHelpers.RawColumnReferenceCollector();
                predicate.Accept(references);
                foreach (var name in references.References.Select(ColumnName).OfType<string>())
                {
                    _predicateColumnNameCounts[name] = _predicateColumnNameCounts.GetValueOrDefault(name) + 1;
                }
            }
        }

        private void CompletePartitionStatement()
        {
            foreach (var candidate in _partitionCandidates.Where(c =>
                _predicateColumnNameCounts.GetValueOrDefault(c.PartitionColumn) == CandidatesOnColumn(c.PartitionColumn) + _partitionOrBareReferences.GetValueOrDefault(c.PartitionColumn)))
            {
                Findings.Add(new SargabilityFinding(
                    candidate.Kind, candidate.PartitionColumn, candidate.Detail, sourcePath,
                    candidate.Wrapper.StartLine, candidate.Wrapper.StartColumn,
                    TableQualifiedName: candidate.TableQualifiedName,
                    Indexed: catalog.Find(candidate.TableQualifiedName)?.IsIndexedColumn(candidate.PartitionColumn, catalog.IdentifierComparer),
                    PredicateFragmentText: SourceText(candidate.Wrapper)));
            }

            _partitionCandidates.Clear();
            _partitionOrLeaves.Clear();
            _partitionOrBareReferences = [];
            _partitionTopLevel = [];
            _predicateColumnNameCounts = [];
        }

        private static string SourceText(TSqlFragment fragment) =>
            Common.FragmentTextRenderer.SourceText(fragment, fragment.LastTokenIndex) ?? Common.FragmentTextRenderer.Render(fragment);

        private int CandidatesOnColumn(string columnName) =>
            _partitionCandidates.Count(c => catalog.IdentifierComparer.Equals(c.PartitionColumn, columnName));

        private void RecordPartitionCandidate(ScalarExpression expression, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (_partitionLeaf is null || WrappedColumn(expression) is not { } wrapped || !IsEligiblePartitionOperand(expression, scopeChain, walker))
            {
                return;
            }

            if (ResolvePartitionColumn(wrapped.Ref, wrapped.Name, scopeChain, walker) is not { } partition)
            {
                RecordPartitionedViewCandidate(expression, wrapped, scopeChain);
                return;
            }

            if (IsSameTypeConversion(expression, partition.Type))
            {
                return;
            }

            _partitionCandidates.Add(new PartitionCandidate(expression, wrapped.Name, partition.Table, WrapperDetail(expression)));
        }

        private (string Table, SqlType? Type)? ResolvePartitionColumn(ColumnReferenceExpression reference, string columnName, ScopeChain scopeChain, ModuleWalker walker)
        {
            var (tableQualifiedName, _, columnType) = ResolveIndexInfo(reference, scopeChain, walker);
            return tableQualifiedName is not null
                && catalog.Find(tableQualifiedName, walker.CurrentProcScope) is { } table
                && _hintMap.SeekReachable(table, columnName, catalog.IdentifierComparer)
                && IsPartitionedOn(table, columnName)
                ? (tableQualifiedName, columnType)
                : null;
        }

        private void RecordPartitionConversion(TSqlFragment leaf, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (!IsPartitionLeafInScope(leaf)
                || leaf is not BooleanComparisonExpression comparison
                || ClassifyComparison(comparison, scopeChain, walker) is not { Kind: PartitionLeafKind.Converted, Cause: { } operand, Column: { } column, Table: { } table, Detail: { } detail })
            {
                return;
            }

            _partitionCandidates.Add(new PartitionCandidate(operand, column, table, detail));
        }

        private bool IsPartitionLeafInScope(TSqlFragment leaf) =>
            leaf is BooleanExpression expression && (_partitionTopLevel.Contains(expression) || _partitionOrLeaves.Contains(leaf));

        private void PreparePartitionOrGroups(BooleanExpression condition, ScopeChain scopeChain, ModuleWalker walker)
        {
            foreach (var conjunct in PredicateTreeWalker.FlattenAnd(condition).Where(_partitionTopLevel.Contains))
            {
                if (conjunct is BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or } disjunction)
                {
                    AcceptPartitionOrGroup(disjunction, scopeChain, walker);
                }
            }
        }

        private void AcceptPartitionOrGroup(BooleanBinaryExpression disjunction, ScopeChain scopeChain, ModuleWalker walker)
        {
            var leaves = PredicateTreeWalker.FlattenOr(disjunction).ToList();
            var classes = leaves.Select(leaf => ClassifyPartitionLeaf(leaf, scopeChain, walker)).ToList();
            var causes = classes.Where(c => c.Kind is PartitionLeafKind.Wrapped or PartitionLeafKind.Converted).ToList();
            if (leaves.Count < 2
                || causes.Count == 0
                || classes.Any(c => c.Kind == PartitionLeafKind.Other)
                || classes.Select(c => (c.Table, c.Column)).Distinct().Count() != 1
                || causes.Select(c => c.Kind).Distinct().Count() != 1
                || causes.Select(c => SourceText(c.Cause!)).Distinct(StringComparer.Ordinal).Count() != 1)
            {
                return;
            }

            _partitionOrLeaves.UnionWith(leaves);
            var column = classes[0].Column!;
            _partitionOrBareReferences[column] = _partitionOrBareReferences.GetValueOrDefault(column) + classes.Count(c => c.Kind == PartitionLeafKind.Bare);
        }

        private PartitionLeafClass ClassifyPartitionLeaf(BooleanExpression leaf, ScopeChain scopeChain, ModuleWalker walker) => leaf switch
        {
            BooleanComparisonExpression comparison => ClassifyComparison(comparison, scopeChain, walker),
            BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between } between
                when IsColumnFree(between.SecondExpression) && IsColumnFree(between.ThirdExpression)
                => ClassifySide(between.FirstExpression, [between.SecondExpression, between.ThirdExpression], scopeChain, walker),
            InPredicate { NotDefined: false, Subquery: null } inList when inList.Values.All(IsColumnFree)
                => ClassifySide(inList.Expression, [.. inList.Values], scopeChain, walker),
            _ => NotPartitioned,
        };

        private PartitionLeafClass ClassifyComparison(BooleanComparisonExpression comparison, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (comparison.ComparisonType is not (BooleanComparisonType.Equals or BooleanComparisonType.LessThan or BooleanComparisonType.GreaterThan
                or BooleanComparisonType.LessThanOrEqualTo or BooleanComparisonType.GreaterThanOrEqualTo))
            {
                return NotPartitioned;
            }

            if (IsColumnFree(comparison.SecondExpression) && ClassifySide(comparison.FirstExpression, [comparison.SecondExpression], scopeChain, walker) is { Kind: not PartitionLeafKind.Other } first)
            {
                return first;
            }

            if (IsColumnFree(comparison.FirstExpression) && ClassifySide(comparison.SecondExpression, [comparison.FirstExpression], scopeChain, walker) is { Kind: not PartitionLeafKind.Other } second)
            {
                return second;
            }

            if (comparison.ComparisonType == BooleanComparisonType.Equals)
            {
                if (IsColocatedJoinPartner(comparison.FirstExpression, comparison.SecondExpression, scopeChain, walker)
                    && ClassifySide(comparison.FirstExpression, [comparison.SecondExpression], scopeChain, walker) is { Kind: not PartitionLeafKind.Other } joinFirst)
                {
                    return joinFirst;
                }

                if (IsColocatedJoinPartner(comparison.SecondExpression, comparison.FirstExpression, scopeChain, walker)
                    && ClassifySide(comparison.SecondExpression, [comparison.FirstExpression], scopeChain, walker) is { Kind: not PartitionLeafKind.Other } joinSecond)
                {
                    return joinSecond;
                }
            }

            return NotPartitioned;
        }

        private PartitionLeafClass ClassifySide(ScalarExpression side, IReadOnlyList<ScalarExpression> others, ScopeChain scopeChain, ModuleWalker walker)
        {
            var expression = UnwrapParentheses(side);
            if (expression is ColumnReferenceExpression reference)
            {
                return ClassifyBareSide(reference, others, scopeChain, walker);
            }

            if (WrappedColumn(expression) is not { } wrapped
                || ReducerFor(scopeChain, walker).Reduce(expression) is not null
                || ResolvePartitionColumn(wrapped.Ref, wrapped.Name, scopeChain, walker) is not { } partition
                || IsSameTypeConversion(expression, partition.Type))
            {
                return NotPartitioned;
            }

            return new PartitionLeafClass(PartitionLeafKind.Wrapped, partition.Table, wrapped.Name, expression, WrapperDetail(expression));
        }

        private PartitionLeafClass ClassifyBareSide(ColumnReferenceExpression reference, IReadOnlyList<ScalarExpression> others, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (ColumnName(reference) is not { } name || ResolvePartitionColumn(reference, name, scopeChain, walker) is not { } partition || partition.Type is not { } columnType)
            {
                return NotPartitioned;
            }

            if (_partitionStatementRecompiles)
            {
                return NotPartitioned;
            }

            var converted = new List<(ScalarExpression Operand, SqlType Type)>();
            foreach (var other in others.Select(UnwrapParentheses))
            {
                if (other is Literal)
                {
                    continue;
                }

                if (OperandType(other, scopeChain, walker) is not { } operandType)
                {
                    return NotPartitioned;
                }

                if (LosesPartitionElimination(columnType, operandType, catalog.CompatibilityLevel))
                {
                    converted.Add((other, operandType));
                }
            }

            return converted.Count == 0
                ? new PartitionLeafClass(PartitionLeafKind.Bare, partition.Table, name, null, null)
                : new PartitionLeafClass(
                    PartitionLeafKind.Converted, partition.Table, name, converted[0].Operand,
                    PartitionEliminationDetail.ImplicitConversionPrefix + converted[0].Type.Category.ToString().ToLowerInvariant());
        }

        private static bool LosesPartitionElimination(SqlType columnType, SqlType operandType, int? compatibilityLevel)
        {
            var comparisonCollation = columnType.IsStringFamily && operandType.IsStringFamily
                ? ExpressionTypeInferencer.DominantCollation(columnType.Collation, operandType.Collation)
                : null;
            if (ConversionModel.Compare(columnType, operandType, comparisonCollation, compatibilityLevel) is { } outcome)
            {
                if (outcome.ColumnConverted || outcome.Decision is { KeepsSeek: false } || WidensInteger(columnType.Category, operandType.Category))
                {
                    return true;
                }
            }
            else if (OperandConversion.Compare(columnType.Category, operandType.Category) is < 0)
            {
                return true;
            }

            if (columnType.IsStringFamily && operandType.IsStringFamily
                && columnType.Collation is { } colCollation && operandType.Collation is { } opCollation
                && !colCollation.EqualsForType(opCollation, columnType.IsUnicodeString && operandType.IsUnicodeString))
            {
                return true;
            }

            return false;
        }

        private static bool WidensInteger(SqlTypeCategory column, SqlTypeCategory operand) =>
            IsIntegerCategory(column) && IsIntegerCategory(operand) && OperandConversion.Compare(column, operand) is < 0;

        private SqlType? OperandType(ScalarExpression operand, ScopeChain scopeChain, ModuleWalker walker) =>
            ScalarExpressionResolver.ResolveScalarType(
                operand, scopeChain, sourcePath, new ScalarExpressionResolver.ScalarTypeContext(walker.Ledger, catalog.TypeAliases, catalog, VariableTypes));

        private bool IsPartitionedOn(CatalogTable table, string columnName) =>
            table.PartitionSchemeName is { } scheme
            && table is { Kind: CatalogTableKind.Table, IsMemoryOptimized: false }
            && catalog.IdentifierComparer.Equals(table.PartitioningColumnName, columnName)
            && catalog.TryGetPartitionFunctionSignature(scheme, out var signature)
            && signature.BoundaryValues.Count > 0
            && table.Indexes.All(index => index.IsDisabled
                || (catalog.IdentifierComparer.Equals(index.PartitionSchemeName, scheme)
                    && catalog.IdentifierComparer.Equals(index.PartitioningColumnName, columnName)));

        private bool IsSameTypeConversion(ScalarExpression expression, SqlType? columnType)
        {
            var target = expression switch
            {
                CastCall cast => cast.DataType,
                ConvertCall convert => convert.DataType,
                TryCastCall tryCast => tryCast.DataType,
                TryConvertCall tryConvert => tryConvert.DataType,
                _ => null,
            };
            return target is not null
                && columnType is not null
                && SqlTypeReferenceResolver.Resolve(target, columnCollation: null, catalog.TypeAliases, unsizedStringOrBinaryDefaultLength: 30) is { } targetType
                && ConvertSeekability.IsSameOutputType(targetType, columnType);
        }

        private bool IsEligiblePartitionOperand(ScalarExpression expression, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (_partitionLeaf is not BooleanExpression leaf || !IsPartitionLeafInScope(leaf))
            {
                return false;
            }

            return leaf switch
            {
                BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals or BooleanComparisonType.LessThan or BooleanComparisonType.GreaterThan or BooleanComparisonType.LessThanOrEqualTo or BooleanComparisonType.GreaterThanOrEqualTo } comparison
                    => (IsSide(comparison.FirstExpression, expression)
                            && (IsColumnFree(comparison.SecondExpression)
                                || (comparison.ComparisonType == BooleanComparisonType.Equals && IsColocatedJoinPartner(expression, comparison.SecondExpression, scopeChain, walker))))
                        || (IsSide(comparison.SecondExpression, expression)
                            && (IsColumnFree(comparison.FirstExpression)
                                || (comparison.ComparisonType == BooleanComparisonType.Equals && IsColocatedJoinPartner(expression, comparison.FirstExpression, scopeChain, walker)))),
                BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between } between
                    => IsSide(between.FirstExpression, expression) && IsColumnFree(between.SecondExpression) && IsColumnFree(between.ThirdExpression),
                InPredicate { NotDefined: false, Subquery: null } inList
                    => IsSide(inList.Expression, expression) && inList.Values.All(IsColumnFree),
                _ => false,
            };
        }

        private bool IsColocatedJoinPartner(ScalarExpression candidateSide, ScalarExpression otherSide, ScopeChain scopeChain, ModuleWalker walker)
        {
            (ColumnReferenceExpression Ref, string? Name) candidateCol = default;
            if (UnwrapParentheses(candidateSide) as ColumnReferenceExpression is { } bareCol)
            {
                candidateCol = (bareCol, ColumnName(bareCol));
            }
            else if (WrappedColumn(UnwrapParentheses(candidateSide)) is { } wrappedCol)
            {
                candidateCol = (wrappedCol.Ref, wrappedCol.Name);
            }
            if (candidateCol.Ref is null || candidateCol.Name is null
                || ResolvePartitionColumn(candidateCol.Ref, candidateCol.Name, scopeChain, walker) is not { } p1)
            {
                return false;
            }

            if (UnwrapParentheses(otherSide) is not ColumnReferenceExpression otherColRef
                || ColumnName(otherColRef) is not { } otherColName)
            {
                return false;
            }

            var (otherTable, _, _) = ResolveIndexInfo(otherColRef, scopeChain, walker);
            if (otherTable is null || catalog.IdentifierComparer.Equals(p1.Table, otherTable))
            {
                return false;
            }

            return HasBareFilterOnColumn(otherColName, otherTable, scopeChain, walker);
        }

        private bool HasBareFilterOnColumn(string columnName, string tableQualifiedName, ScopeChain scopeChain, ModuleWalker walker)
        {
            foreach (var conjunct in _conjuncts)
            {
                switch (UnwrapBooleanParentheses(conjunct))
                {
                    case BooleanComparisonExpression
                        {
                            ComparisonType: BooleanComparisonType.Equals or BooleanComparisonType.LessThan or BooleanComparisonType.GreaterThan
                                or BooleanComparisonType.LessThanOrEqualTo or BooleanComparisonType.GreaterThanOrEqualTo,
                        } cmp
                        when (IsBareColumnInTable(cmp.FirstExpression, columnName, tableQualifiedName, scopeChain, walker) && IsColumnFree(cmp.SecondExpression))
                            || (IsBareColumnInTable(cmp.SecondExpression, columnName, tableQualifiedName, scopeChain, walker) && IsColumnFree(cmp.FirstExpression)):
                        return true;
                    case BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between } between
                        when IsBareColumnInTable(between.FirstExpression, columnName, tableQualifiedName, scopeChain, walker)
                            && IsColumnFree(between.SecondExpression) && IsColumnFree(between.ThirdExpression):
                        return true;
                    case InPredicate { NotDefined: false, Subquery: null } inList
                        when IsBareColumnInTable(inList.Expression, columnName, tableQualifiedName, scopeChain, walker)
                            && inList.Values.All(IsColumnFree):
                        return true;
                }
            }

            return false;
        }

        private bool IsBareColumnInTable(ScalarExpression expression, string columnName, string tableQualifiedName, ScopeChain scopeChain, ModuleWalker walker) =>
            UnwrapParentheses(expression) is ColumnReferenceExpression colRef
            && ColumnName(colRef) is { } name
            && catalog.IdentifierComparer.Equals(name, columnName)
            && ResolveIndexInfo(colRef, scopeChain, walker).TableQualifiedName is { } resolvedTable
            && catalog.IdentifierComparer.Equals(resolvedTable, tableQualifiedName);

        private static bool IsSide(ScalarExpression side, ScalarExpression expression) => ReferenceEquals(UnwrapParentheses(side), expression);

        private static (ColumnReferenceExpression Ref, string Name)? WrappedColumn(ScalarExpression expression) => expression switch
        {
            FunctionCall { Parameters.Count: > 0 } call when !AggregateFunctions.Names.Contains(call.FunctionName.Value) => ColumnOfFunction(call),
            CastCall or ConvertCall or TryCastCall or TryConvertCall or ParseCall or TryParseCall or BinaryExpression or CoalesceExpression or NullIfExpression
                or IIfCall or SearchedCaseExpression or SimpleCaseExpression => FindAnyColumn(expression),
            _ => null,
        };

        private static (ColumnReferenceExpression Ref, string Name)? ColumnOfFunction(FunctionCall call)
        {
            var skipped = DatePartFirstFunctions.Contains(call.FunctionName.Value) ? 1 : 0;
            return FirstNamedColumn([.. call.Parameters.Skip(skipped)]) ?? NestedColumn(call);
        }

        private static string WrapperDetail(ScalarExpression expression) => expression switch
        {
            FunctionCall call => call.FunctionName.Value,
            CastCall => "CAST",
            ConvertCall => "CONVERT",
            TryCastCall => "TRY_CAST",
            TryConvertCall => "TRY_CONVERT",
            ParseCall => "PARSE",
            TryParseCall => "TRY_PARSE",
            BinaryExpression binary => binary.BinaryExpressionType.ToString(),
            _ => WrapConstructName(expression),
        };
    }
}
