using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Rules;

internal static class HashAggregateOptionsFactory
{
    public static HashAggregateOptions Create(
        RelGroupBy groupBy,
        EngineGroup childGroup,
        EngineGroup group,
        EngineRuleContext context,
        bool batchMode,
        IReadOnlyList<GroupByAggregate>? aggregates)
    {
        var keys = groupBy.GroupByCols.Distinct().ToList();
        var distinct = GroupByAndSetOpCeCalculator.EstimateGroupBy(childGroup.Stats, keys, false, context.CeOptions).EstimatedRows;
        var keyColumns = groupBy.GroupByCols
            .Select(c => context.Memo.ColRefs.Get(c))
            .Select(c => new HashKeyColumn(c.Type, c.IsNullable))
            .ToList();
        var record = Record(groupBy, aggregates, childGroup.Properties.OutputCols.ToList().Select(c => context.Memo.ColRefs.Get(c).Type));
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

    internal static HashAggregateRecord? Record(RelGroupBy groupBy, IReadOnlyList<GroupByAggregate>? aggregates, IEnumerable<SqlType?> childTypes)
    {
        if (groupBy.HasAggregateExpressions && aggregates is null)
        {
            return null;
        }

        var values = new List<RecordColumn>();
        foreach (var aggregate in aggregates ?? [])
        {
            if (RecordColumn.From(aggregate.ResultType) is not { } column)
            {
                return null;
            }

            values.AddRange(Enumerable.Repeat(column, aggregate.SimpleAggCount));
        }

        var keys = new List<RecordColumn>();
        foreach (var type in childTypes)
        {
            if (RecordColumn.From(type) is not { } column)
            {
                return null;
            }

            keys.Add(column);
        }

        return HashRecordWidth.ForAggregate(values, keys);
    }
}
