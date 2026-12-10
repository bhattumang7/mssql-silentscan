using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Core.Optimizer.Cascades;

public sealed record SortKey(string ColumnName, bool Descending = false);

public interface ILogicalOp;

public sealed record LogGetTableHints(
    IReadOnlyList<string>? ForcedIndexes = null,
    bool ForceSeek = false,
    bool ForceScan = false);

public sealed record LogGet(
    CatalogTable Table,
    string Alias,
    IReadOnlyList<string> RequiredColumns,
    TableValuedFunctionKind? TvfKind = null,
    LogGetTableHints? TableHints = null) : ILogicalOp;

public sealed record LogSelect(ILogicalOp Child, IFilterPredicate Predicate) : ILogicalOp;

public sealed record LogJoin(
    ILogicalOp Left,
    ILogicalOp Right,
    JoinKind Kind,
    IReadOnlyList<JoinPredicate> Predicates,
    IReadOnlyList<IFilterPredicate>? ResidualPredicates = null,
    bool IsApply = false,
    bool IsNullAware = false) : ILogicalOp;

public sealed record LogGroupBy(
    ILogicalOp Child,
    IReadOnlyList<string> GroupByColumns,
    bool HasAggregateExpressions,
    bool HasGroupingSets = false,
    IReadOnlyList<string>? InputColumns = null) : ILogicalOp;

public sealed record LogSort(ILogicalOp Child, IReadOnlyList<SortKey> OrderBy) : ILogicalOp;

public sealed record LogSequenceProject(
    ILogicalOp Child,
    IReadOnlyList<string> PartitionByColumns,
    IReadOnlyList<SortKey> OrderBy,
    IReadOnlyList<string>? InputColumns = null,
    bool IsWindowAggregate = false) : ILogicalOp;

public sealed record LogTop(
    ILogicalOp Child,
    long? ConstantCount,
    double? Percent,
    long? Offset,
    bool IsVariable,
    bool WithTies = false) : ILogicalOp;

public sealed record LogUnionAll(
    ILogicalOp Left,
    ILogicalOp Right,
    IReadOnlyDictionary<string, string?>? LeftColumnMap = null,
    IReadOnlyDictionary<string, string?>? RightColumnMap = null) : ILogicalOp;

public sealed record LogUnmodeled(string Reason) : ILogicalOp;
