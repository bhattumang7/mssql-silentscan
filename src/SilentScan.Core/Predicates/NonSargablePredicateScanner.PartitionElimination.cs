using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static partial class NonSargablePredicateScanner
{
    private sealed partial class Rule
    {
        private readonly record struct PartitionCandidate(ScalarExpression Wrapper, string PartitionColumn, string TableQualifiedName, string Detail);

        private readonly List<PartitionCandidate> _partitionCandidates = [];

        private Dictionary<string, int> _predicateColumnNameCounts = [];

        private IReadOnlyList<BooleanExpression> _partitionTopLevel = [];

        private TSqlFragment? _partitionLeaf;

        private void BeginPartitionStatement(IEnumerable<BooleanExpression> everyPredicate, IEnumerable<BooleanExpression> eligiblePredicates)
        {
            _partitionCandidates.Clear();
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
            foreach (var candidate in _partitionCandidates.Where(c => _predicateColumnNameCounts.GetValueOrDefault(c.PartitionColumn) == CandidatesOnColumn(c.PartitionColumn)))
            {
                Findings.Add(new SargabilityFinding(
                    SargabilityFindingKind.PartitionEliminationLost, candidate.PartitionColumn, candidate.Detail, sourcePath,
                    candidate.Wrapper.StartLine, candidate.Wrapper.StartColumn,
                    TableQualifiedName: candidate.TableQualifiedName,
                    Indexed: catalog.Find(candidate.TableQualifiedName)?.IsIndexedColumn(candidate.PartitionColumn, catalog.IdentifierComparer),
                    PredicateFragmentText: SourceText(candidate.Wrapper)));
            }

            _partitionCandidates.Clear();
            _partitionTopLevel = [];
            _predicateColumnNameCounts = [];
        }

        private static string SourceText(TSqlFragment fragment) =>
            fragment.ScriptTokenStream is { } tokens && fragment.FirstTokenIndex >= 0 && fragment.LastTokenIndex < tokens.Count
                ? string.Concat(tokens.Skip(fragment.FirstTokenIndex).Take(fragment.LastTokenIndex - fragment.FirstTokenIndex + 1).Select(token => token.Text))
                : Common.FragmentTextRenderer.Render(fragment);

        private int CandidatesOnColumn(string columnName) =>
            _partitionCandidates.Count(c => catalog.IdentifierComparer.Equals(c.PartitionColumn, columnName));

        private void RecordPartitionCandidate(ScalarExpression expression, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (_partitionLeaf is null || WrappedColumn(expression) is not { } wrapped || !IsEligiblePartitionOperand(expression))
            {
                return;
            }

            var (tableQualifiedName, _, columnType) = ResolveIndexInfo(wrapped.Ref, scopeChain, walker);
            if (tableQualifiedName is null
                || catalog.Find(tableQualifiedName, walker.CurrentProcScope) is not { } table
                || !_hintMap.SeekReachable(table, wrapped.Name, catalog.IdentifierComparer)
                || !IsPartitionedOn(table, wrapped.Name)
                || IsSameTypeConversion(expression, columnType))
            {
                return;
            }

            _partitionCandidates.Add(new PartitionCandidate(expression, wrapped.Name, tableQualifiedName, WrapperDetail(expression)));
        }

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

        private bool IsEligiblePartitionOperand(ScalarExpression expression)
        {
            if (_partitionLeaf is not BooleanExpression leaf || !_partitionTopLevel.Contains(leaf))
            {
                return false;
            }

            return leaf switch
            {
                BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals or BooleanComparisonType.LessThan or BooleanComparisonType.GreaterThan or BooleanComparisonType.LessThanOrEqualTo or BooleanComparisonType.GreaterThanOrEqualTo } comparison
                    => (IsSide(comparison.FirstExpression, expression) && IsColumnFree(comparison.SecondExpression))
                        || (IsSide(comparison.SecondExpression, expression) && IsColumnFree(comparison.FirstExpression)),
                BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between } between
                    => IsSide(between.FirstExpression, expression) && IsColumnFree(between.SecondExpression) && IsColumnFree(between.ThirdExpression),
                InPredicate { NotDefined: false, Subquery: null } inList
                    => IsSide(inList.Expression, expression) && inList.Values.All(IsColumnFree),
                _ => false,
            };
        }

        private static bool IsSide(ScalarExpression side, ScalarExpression expression) => ReferenceEquals(UnwrapParentheses(side), expression);

        private static (ColumnReferenceExpression Ref, string Name)? WrappedColumn(ScalarExpression expression) => expression switch
        {
            FunctionCall { Parameters.Count: > 0 } call when !AggregateFunctions.Names.Contains(call.FunctionName.Value) => ColumnOfFunction(call),
            CastCall or ConvertCall or TryCastCall or TryConvertCall or BinaryExpression or CoalesceExpression or NullIfExpression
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
            BinaryExpression binary => binary.BinaryExpressionType.ToString(),
            _ => WrapConstructName(expression),
        };
    }
}
