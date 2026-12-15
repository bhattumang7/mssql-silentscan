using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

internal static class HashJoinOptionsFactory
{
    public static HashJoinOptions Create(
        RelJoin join,
        EngineGroup leftGroup,
        EngineGroup rightGroup,
        EngineRuleContext context,
        bool batchMode,
        int? buildDistributionCount = null)
    {
        var eqPreds = join.Predicates.Where(p => p.Operator == ComparisonOperator.Equal).ToList();
        var leftKeys = eqPreds.Select(p => p.LeftCol).ToList();
        var rightKeys = eqPreds.Select(p => p.RightCol).ToList();
        var buildDistinct = GroupByAndSetOpCeCalculator.EstimateGroupBy(
            leftGroup.Stats, leftKeys.Distinct().ToList(), false, context.CeOptions).EstimatedRows;
        return new HashJoinOptions(
            HashKeyColumns: Math.Max(1, eqPreds.Count),
            Kind: join.Kind,
            BatchMode: batchMode,
            FastHash: HashKeyTypes.IsFastHash(ToKeyColumns(leftKeys, context.Memo.ColRefs), ToKeyColumns(rightKeys, context.Memo.ColRefs)),
            BuildKeysDistinct: leftGroup.Properties.HasUniqueKey(ColRefSet.From(leftKeys)),
            BuildDistinct: buildDistinct,
            BuildDistributionCount: buildDistributionCount,
            BuildRecordWidth: RecordWidth(leftGroup, context.Memo.ColRefs),
            ProbeRecordWidth: RecordWidth(rightGroup, context.Memo.ColRefs));
    }

    private static double? RecordWidth(EngineGroup group, ColRefTable colRefs)
    {
        var columns = new List<RecordColumn>();
        foreach (var id in group.Properties.OutputCols.ToList())
        {
            if (RecordColumn.From(colRefs.Get(id).Type) is not { } column)
            {
                return null;
            }

            columns.Add(column);
        }

        return HashRecordWidth.Compute(columns);
    }

    private static List<HashKeyColumn> ToKeyColumns(IReadOnlyList<ColRefId> keys, ColRefTable colRefs) =>
        keys.Select(k => colRefs.Get(k)).Select(c => new HashKeyColumn(c.Type, c.IsNullable)).ToList();
}
