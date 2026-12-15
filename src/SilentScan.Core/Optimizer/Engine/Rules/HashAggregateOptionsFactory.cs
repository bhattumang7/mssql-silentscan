using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

internal static class HashAggregateOptionsFactory
{
    public static HashAggregateOptions Create(
        RelGroupBy groupBy,
        EngineGroup childGroup,
        EngineGroup group,
        EngineRuleContext context,
        bool batchMode)
    {
        var keys = groupBy.GroupByCols.Distinct().ToList();
        var distinct = GroupByAndSetOpCeCalculator.EstimateGroupBy(childGroup.Stats, keys, false, context.CeOptions).EstimatedRows;
        var keyColumns = groupBy.GroupByCols
            .Select(c => context.Memo.ColRefs.Get(c))
            .Select(c => new HashKeyColumn(c.Type, c.IsNullable))
            .ToList();
        var record = groupBy.HasAggregateExpressions ? null : Record(childGroup, context.Memo.ColRefs);
        return new HashAggregateOptions(
            GroupRowBytes: group.AverageRowBytes,
            GroupKeyColumns: groupBy.GroupByCols.Count,
            HasAggregateExpressions: groupBy.HasAggregateExpressions,
            BatchMode: batchMode,
            FastHash: HashKeyTypes.IsFastHash(keyColumns),
            GroupDistinct: distinct,
            RecordWidth: record?.Width,
            RecordKeyBytes: record?.KeyBytes);
    }

    private static HashAggregateRecord? Record(EngineGroup childGroup, ColRefTable colRefs)
    {
        var columns = new List<RecordColumn>();
        foreach (var id in childGroup.Properties.OutputCols.ToList())
        {
            if (RecordColumn.From(colRefs.Get(id).Type) is not { } column)
            {
                return null;
            }

            columns.Add(column);
        }

        return HashRecordWidth.ForAggregate([], columns);
    }
}
