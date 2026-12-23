using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using JoinHint = Microsoft.SqlServer.TransactSql.ScriptDom.JoinHint;

namespace SilentScan.Core.Optimizer.Ir;

public sealed record ColRefSortKey(ColRefId ColRef, bool Descending = false);

public sealed record ProjectAssignment(ColRefId OutputCol, ScalarOp Expression);

public sealed record JoinColPredicate(
    ColRefId LeftCol,
    ColRefId RightCol,
    ComparisonOperator Operator = ComparisonOperator.Equal,
    bool IsNullSafeEqual = false);

public sealed record UnionColumnMap(ColRefId OutputCol, ColRefId LeftCol, ColRefId RightCol);

public sealed record ColumnBinding(string ColumnName, ColRefId ColRef);

public abstract record RelOp
{
    protected RelOp()
    {
    }
}

public sealed record RelGet(
    CatalogTable Table,
    string Alias,
    EquatableList<ColRefId> OutputCols,
    EquatableList<ColumnBinding> ColumnBindings,
    TableValuedFunctionKind? TvfKind = null,
    LogGetTableHints? TableHints = null) : RelOp;

public sealed record RelConstTableGet(long RowCount, EquatableList<ColRefId> OutputCols) : RelOp;

public sealed record RelSelect(RelOp Child, ScalarOp Predicate) : RelOp;

public sealed record RelProject(
    RelOp Child,
    EquatableList<ColRefId> OutputCols,
    EquatableList<ProjectAssignment> Assignments) : RelOp;

public sealed record RelJoin(
    RelOp Left,
    RelOp Right,
    JoinKind Kind,
    EquatableList<JoinColPredicate> Predicates,
    ScalarOp? ResidualPredicate = null,
    bool IsApply = false,
    bool IsNullAware = false,
    JoinHint Hint = JoinHint.None) : RelOp
{
    public JoinHint ReplacedHint { get; init; }
    public bool Allows(JoinHint algorithm) => Hint is JoinHint.None or JoinHint.Remote || Hint == algorithm;
}

public sealed record RelGroupBy(
    RelOp Child,
    EquatableList<ColRefId> GroupByCols,
    EquatableList<ColRefId> OutputCols,
    bool HasAggregateExpressions,
    bool HasGroupingSets = false,
    EquatableList<ColRefId>? DistinctAggCols = null,
    EquatableList<ColRefId>? AggInputCols = null,
    bool HasMinMaxOrDistinctAggregate = false,
    bool AllAggregatesInvariantToDuplicates = false,
    EquatableList<EquatableList<ColRefId>>? GroupingSets = null,
    bool HasMinMaxOverStringOrBinary = false,
    EquatableList<GroupByAggregate>? Aggregates = null,
    bool IsUnionDistinct = false) : RelOp
{
    public bool EmptyGroupingList { get; init; }
}

public sealed record RelSort(RelOp Child, EquatableList<ColRefSortKey> OrderBy) : RelOp;

public sealed record RelSequenceProject(
    RelOp Child,
    EquatableList<ColRefId> PartitionByCols,
    EquatableList<ColRefSortKey> OrderBy,
    EquatableList<ColRefId> OutputCols,
    bool IsWindowAggregate = false,
    bool HasFramingClause = false,
    bool IsRowNumber = false,
    EquatableList<ColRefId>? AggInputCols = null,
    bool RequiresRowMode = false,
    bool IsRangeFrame = false,
    bool IsWholePartitionFrame = false,
    int RowsFrameColumns = 0) : RelOp;

public sealed record RelTop(
    RelOp Child,
    long? ConstantCount,
    double? Percent,
    long? Offset,
    bool IsVariable,
    bool WithTies = false,
    bool IsNullTop = false,
    bool IsNullOffset = false,
    double? OrderByDistinctCount = null) : RelOp;

public sealed record RelUnionAll(
    RelOp Left,
    RelOp Right,
    EquatableList<UnionColumnMap> ColumnMappings) : RelOp;

public sealed record RelSpool(
    RelOp Child,
    string SpoolName,
    bool IsRecursive,
    EquatableList<ColRefId> OutputCols) : RelOp;

public sealed record RelRecRef(
    string SpoolName,
    EquatableList<ColRefId> OutputCols) : RelOp;

public sealed record RelUnmodeled(string Reason) : RelOp;
