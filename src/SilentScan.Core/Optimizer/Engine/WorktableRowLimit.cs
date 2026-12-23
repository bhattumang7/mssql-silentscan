using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine;

internal sealed class WorktableRowLimit(bool robustPlan)
{
    public const int FixedRowTooWide = 8618;

    public const int OverflowableRowTooWide = 8619;

    private const int FixedPartTooWide = 1;

    private const int OverflowablePartTooWide = 2;

    private const int MaximumRowBytes = 8060;

    private const int MinimumRowBytes = 9;

    private const int RecordHeaderBytes = 4;

    private const int OverflowPointerBytes = 24;

    private const int LargeObjectBytes = 8000;

    private const int VariantBytes = 8016;

    private const int HashedLargeObjectBytes = 96;

    private const int HashedLengthPrefixBytes = 2;

    private const int RowNumberBytes = 8;

    private static readonly RecordColumn[] HashHeader =
    [
        new RecordColumn(4, false, false),
        new RecordColumn(4, false, false),
        new RecordColumn(4, false, false),
    ];

    private static readonly RecordColumn[] InnerMatchColumn = [new RecordColumn(4, false, false)];

    private static readonly RecordColumn[] RangeFrameColumn = [new RecordColumn(1, false, true)];

    private int refusedParts;

    public bool RobustPlan => robustPlan;

    public int? ErrorNumber =>
        (refusedParts & FixedPartTooWide) != 0
            ? FixedRowTooWide
            : (refusedParts & OverflowablePartTooWide) != 0 && robustPlan ? OverflowableRowTooWide : null;

    public bool Refuses(PhysicalPlanNode top, PhysicalPlanNode produced, PhysicalPlanNode input, EngineGroupExpr expression, int groupId, EngineMemo memo, IReadOnlyList<ColRefSortKey> requiredOrder)
    {
        var parts = EnforcerParts(top, produced, input, expression, groupId, memo, requiredOrder) | OperatorParts(produced, expression, groupId, memo);
        if ((parts & FixedPartTooWide) == 0 && !(robustPlan && (parts & OverflowablePartTooWide) != 0))
        {
            return false;
        }

        refusedParts |= parts;
        return true;
    }

    internal static int Measure(IEnumerable<RecordColumn> columns)
    {
        var fixedBytes = RecordHeaderBytes;
        var count = 0;
        var variableCount = 0;
        var variableBytes = 0L;
        var bitCounter = 7;
        foreach (var column in columns)
        {
            count++;
            if (column.IsBit)
            {
                bitCounter = (bitCounter + 1) & 7;
                if (bitCounter == 0)
                {
                    fixedBytes++;
                }
            }
            else if (column.IsVariable)
            {
                variableCount++;
                variableBytes += Math.Min(column.MaxBytes, OverflowPointerBytes);
            }
            else
            {
                fixedBytes += column.MaxBytes;
            }
        }

        var withNulls = (long)fixedBytes + (count == 0 ? 0 : 2 + ((count + 7) / 8));
        if (Math.Max(withNulls, MinimumRowBytes) > MaximumRowBytes)
        {
            return FixedPartTooWide;
        }

        var overflowable = withNulls + (variableCount == 0 ? 0 : 2 + variableBytes + (2L * variableCount));
        return overflowable > MaximumRowBytes ? OverflowablePartTooWide : 0;
    }

    internal static RecordColumn Column(SqlType? type)
    {
        if (type is null)
        {
            return new RecordColumn(0, false, false);
        }

        if (type.IsMax || type.Category is SqlTypeCategory.Xml or SqlTypeCategory.Text or SqlTypeCategory.NText
            or SqlTypeCategory.Image or SqlTypeCategory.Json or SqlTypeCategory.Geometry or SqlTypeCategory.Geography
            or SqlTypeCategory.HierarchyId)
        {
            return new RecordColumn(LargeObjectBytes, true, false);
        }

        if (type.Category == SqlTypeCategory.SqlVariant)
        {
            return new RecordColumn(VariantBytes, true, false);
        }

        if (type.Category == SqlTypeCategory.Bit)
        {
            return new RecordColumn(1, false, true);
        }

        var sized = type.Category is SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.NChar
            or SqlTypeCategory.NVarChar or SqlTypeCategory.Binary or SqlTypeCategory.VarBinary;
        if ((sized && (!type.LengthKnown || type.Length is null or <= 0)) || !HashKeyTypes.TryMaxLengthBytes(type, out var bytes))
        {
            return new RecordColumn(0, false, false);
        }

        var variable = type.Category is SqlTypeCategory.VarChar or SqlTypeCategory.NVarChar or SqlTypeCategory.VarBinary;
        return new RecordColumn(bytes, variable, false);
    }

    internal static RecordColumn HashedValue(SqlType? type)
    {
        var column = Column(type);
        if (!column.IsVariable)
        {
            return column;
        }

        if (column.MaxBytes == LargeObjectBytes && (type!.IsMax || type.Category is not (SqlTypeCategory.VarChar or SqlTypeCategory.NVarChar or SqlTypeCategory.VarBinary)))
        {
            return new RecordColumn(HashedLargeObjectBytes, true, false);
        }

        return type!.Category == SqlTypeCategory.SqlVariant
            ? new RecordColumn(column.MaxBytes + HashedLengthPrefixBytes, true, false)
            : new RecordColumn(column.MaxBytes + HashedLengthPrefixBytes, false, false);
    }

    private static int EnforcerParts(PhysicalPlanNode top, PhysicalPlanNode produced, PhysicalPlanNode input, EngineGroupExpr expression, int groupId, EngineMemo memo, IReadOnlyList<ColRefSortKey> requiredOrder)
    {
        var parts = 0;
        for (var node = top; node is not null && !ReferenceEquals(node, input); node = node.Children.Count > 0 ? node.Children[0] : null)
        {
            if (node.Kind == PhysicalOperatorKind.Sort)
            {
                parts |= GroupParts(groupId, memo, ColRefSet.From(requiredOrder.Select(static key => key.ColRef)), []);
            }
            else if (node.Kind == PhysicalOperatorKind.TableSpool)
            {
                parts |= SpoolParts(groupId, memo);
            }
        }

        if (expression.Op is RelGroupBy && produced is { Kind: PhysicalOperatorKind.Sort, Details.IsDistinctSort: true })
        {
            parts |= GroupParts(groupId, memo, ColRefSet.Empty, []);
        }
        else if (expression.Op is RelSpool && produced.Kind == PhysicalOperatorKind.TableSpool)
        {
            parts |= SpoolParts(groupId, memo);
        }

        return parts;
    }

    private static int OperatorParts(PhysicalPlanNode node, EngineGroupExpr expression, int groupId, EngineMemo memo)
    {
        var inputs = expression.ChildGroupIds;
        var parts = 0;
        if (expression.Op is RelJoin or RelGroupBy && node.Children.Count == inputs.Count)
        {
            for (var i = 0; i < inputs.Count; i++)
            {
                if (node.Children[i].Kind == PhysicalOperatorKind.TableSpool)
                {
                    parts |= SpoolParts(inputs[i], memo);
                }
            }
        }

        if (node.IsBatchMode)
        {
            return parts;
        }

        switch (node.Kind)
        {
            case PhysicalOperatorKind.HashJoin when inputs.Count == 2:
                parts |= GroupParts(inputs[0], memo, ColRefSet.Empty, HashHeader) | GroupParts(inputs[1], memo, ColRefSet.Empty, HashHeader);
                break;
            case PhysicalOperatorKind.MergeJoin when inputs.Count == 2 && node.Details.IsManyToMany && expression.Op is RelJoin join:
                parts |= GroupParts(inputs[1], memo, ColRefSet.Empty, MarksInnerRows(join.Kind) ? InnerMatchColumn : []);
                break;
            case PhysicalOperatorKind.HashUnion:
                parts |= GroupParts(groupId, memo, ColRefSet.Empty, HashHeader);
                break;
            case PhysicalOperatorKind.HashAggregate when expression.Op is RelGroupBy groupBy:
                parts |= HashAggregateParts(groupBy, memo.ColRefs);
                break;
            case PhysicalOperatorKind.Filter when expression.Op is RelSequenceProject { IsWholePartitionFrame: false } window && inputs.Count == 1 && (window.IsRangeFrame || window.RowsFrameColumns > 0):
                parts |= WindowSpoolParts(inputs[0], memo, window);
                break;
        }

        return parts;
    }

    private static bool MarksInnerRows(JoinKind kind) =>
        kind is JoinKind.RightSemi or JoinKind.RightAntiSemi or JoinKind.RightOuter or JoinKind.FullOuter;

    private static int WindowSpoolParts(int groupId, EngineMemo memo, RelSequenceProject window)
    {
        var added = window.IsRangeFrame
            ? RangeFrameColumn
            : Enumerable.Repeat(new RecordColumn(RowNumberBytes, false, false), window.RowsFrameColumns).ToArray();
        if (Measure(SpooledColumns(memo.GetGroup(groupId).Properties.OutputCols, memo.ColRefs, added)) == 0)
        {
            return 0;
        }

        return Measure(SpooledColumns(memo.NeededColumns(groupId), memo.ColRefs, added));
    }

    private static IEnumerable<RecordColumn> SpooledColumns(ColRefSet columns, ColRefTable colRefs, RecordColumn[] added) =>
        added.Concat(columns.ToList().Select(colRefs.Get).Where(static column => column.WindowCall is null).Select(static column => Column(column.Type)));

    private static int HashAggregateParts(RelGroupBy groupBy, ColRefTable colRefs)
    {
        var columns = new List<RecordColumn>(HashHeader);
        columns.AddRange(groupBy.GroupByCols.Select(id => Column(colRefs.Get(id).Type)));
        foreach (var aggregate in groupBy.Aggregates ?? EquatableList<GroupByAggregate>.Empty)
        {
            columns.AddRange(Enumerable.Repeat(HashedValue(aggregate.ResultType), aggregate.SimpleAggCount));
        }

        return Measure(columns);
    }

    private static int SpoolParts(int groupId, EngineMemo memo)
    {
        var sparse = memo.GetGroup(groupId).Properties.OutputCols.ToList()
            .Select(memo.ColRefs.Get)
            .Any(static column => column.BaseTable is { } table && column.BaseColumnName is { } name && table.FindColumn(name) is { IsSparse: true });
        return sparse ? 0 : GroupParts(groupId, memo, ColRefSet.Empty, []);
    }

    private static int GroupParts(int groupId, EngineMemo memo, ColRefSet keys, RecordColumn[] header)
    {
        if (Measure(Columns(memo.GetGroup(groupId).Properties.OutputCols.Union(keys), memo.ColRefs, header)) == 0)
        {
            return 0;
        }

        return Measure(Columns(memo.NeededColumns(groupId).Union(keys), memo.ColRefs, header));
    }

    private static IEnumerable<RecordColumn> Columns(ColRefSet columns, ColRefTable colRefs, RecordColumn[] header) =>
        header.Concat(columns.ToList().Select(id => Column(colRefs.Get(id).Type)));
}
