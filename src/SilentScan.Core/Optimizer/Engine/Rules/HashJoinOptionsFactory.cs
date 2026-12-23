using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Rules;

internal static class HashJoinOptionsFactory
{
    public static HashJoinOptions Create(
        RelJoin join,
        EngineGroup leftGroup,
        EngineGroup rightGroup,
        EngineRuleContext context,
        bool batchMode)
    {
        var eqPreds = join.Predicates.Where(p => p.Operator == ComparisonOperator.Equal).ToList();
        var leftKeys = eqPreds.Select(p => p.LeftCol).ToList();
        var rightKeys = eqPreds.Select(p => p.RightCol).ToList();
        var carried = EngineMemo.WithJoinColumns(context.Memo.NeededColumns(context.Group.GroupId), join);
        var buildDistinct = GroupByAndSetOpCeCalculator.EstimateGroupBy(
            leftGroup.Stats, leftKeys.Distinct().ToList(), false, context.CeOptions).EstimatedRows;
        return new HashJoinOptions(
            HashKeyColumns: Math.Max(1, eqPreds.Count),
            Kind: join.Kind,
            BatchMode: batchMode,
            FastHash: HashKeyTypes.IsFastHash(ToKeyColumns(leftKeys, context.Memo.ColRefs), ToKeyColumns(rightKeys, context.Memo.ColRefs)),
            BuildKeysDistinct: leftGroup.Properties.HasUniqueKey(ColRefSet.From(leftKeys)),
            BuildDistinct: buildDistinct,
            BuildRecordWidth: RecordWidth(leftGroup, carried, context.Memo.ColRefs),
            ProbeRecordWidth: RecordWidth(rightGroup, carried, context.Memo.ColRefs),
            FrequentValues: context.CeOptions.Estimator == CardinalityEstimator.Legacy ? ExtractFrequentValues(eqPreds, leftGroup, rightGroup) : null,
            SingleBitKey: leftKeys.Count == 1 && context.Memo.ColRefs.Get(leftKeys[0]).Type?.Category == SqlTypeCategory.Bit,
            PredicateUnits: PredicateUnits(join));
    }

    internal static double PredicateUnits(RelJoin join)
    {
        var comparisons = LoopJoinCostModel.ResidualPredicateUnits(join.Predicates.Count);
        return join.ResidualPredicate is { } residual
            ? ScanPredicateCost.TryUnits(join.Predicates.Count, residual) ?? comparisons
            : comparisons;
    }

    internal static List<FrequentValuePair>? ExtractFrequentValues(
        List<JoinColPredicate> eqPreds,
        EngineGroup leftGroup,
        EngineGroup rightGroup)
    {
        if (eqPreds.Count != 1)
        {
            return null;
        }

        const double frequentThreshold = 0.009999999776482582;
        if (!leftGroup.Stats.ColumnStats.TryGetValue(eqPreds[0].LeftCol, out var lInfo)
            || !rightGroup.Stats.ColumnStats.TryGetValue(eqPreds[0].RightCol, out var rInfo)
            || lInfo.LeadingStats is not { HistogramSteps.Count: > 0 } lStat
            || rInfo.LeadingStats is not { HistogramSteps.Count: > 0 } rStat)
        {
            return null;
        }

        var lScale = leftGroup.Stats.RowCount / Math.Max(1.0, leftGroup.Stats.BaseRowCount);
        var rScale = rightGroup.Stats.RowCount / Math.Max(1.0, rightGroup.Stats.BaseRowCount);
        var rLookup = BuildStepFrequencyLookup(rStat.HistogramSteps, rScale);

        var pairs = new List<FrequentValuePair>();
        var lThreshold = frequentThreshold * Math.Max(1.0, leftGroup.Stats.RowCount);
        var rThreshold = frequentThreshold * Math.Max(1.0, rightGroup.Stats.RowCount);
        foreach (var step in lStat.HistogramSteps)
        {
            if (TryBuildFrequentPair(step, lScale, lThreshold, rThreshold, rLookup, out var pair))
            {
                pairs.Add(pair);
            }
        }

        return pairs.Count > 0 ? pairs : null;
    }

    private static Dictionary<string, double> BuildStepFrequencyLookup(
        IReadOnlyList<Catalog.CatalogHistogramStep> steps,
        double scale)
    {
        var lookup = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in steps)
        {
            if (step.EqualRows > 0.0 && Convert.ToString(step.RangeHighKey, System.Globalization.CultureInfo.InvariantCulture) is { } key)
            {
                lookup[key] = step.EqualRows * scale;
            }
        }

        return lookup;
    }

    private static bool TryBuildFrequentPair(
        Catalog.CatalogHistogramStep step,
        double lScale,
        double lThreshold,
        double rThreshold,
        Dictionary<string, double> rLookup,
        out FrequentValuePair pair)
    {
        pair = default;
        if (step.EqualRows <= 0.0
            || Convert.ToString(step.RangeHighKey, System.Globalization.CultureInfo.InvariantCulture) is not { } lKey)
        {
            return false;
        }

        var bFreq = step.EqualRows * lScale;
        if (!rLookup.TryGetValue(lKey, out var pFreq) || pFreq <= 0.0)
        {
            return false;
        }

        if (bFreq < lThreshold && pFreq < rThreshold)
        {
            return false;
        }

        pair = new FrequentValuePair(bFreq, pFreq);
        return true;
    }

    private static double? RecordWidth(EngineGroup group, ColRefSet carried, ColRefTable colRefs)
    {
        var columns = new List<RecordColumn>();
        foreach (var id in group.Properties.OutputCols.Intersect(carried).ToList())
        {
            if (RecordColumn.From(colRefs.Get(id).Type) is not { } column)
            {
                return null;
            }

            columns.Add(column);
        }

        if (colRefs.MergeProbes is { } probes && probes.ProbeColumns(group.Properties.OutputCols) > 0)
        {
            columns.Add(new RecordColumn(sizeof(int), false, false));
        }

        return HashRecordWidth.Compute(columns);
    }

    private static List<HashKeyColumn> ToKeyColumns(IReadOnlyList<ColRefId> keys, ColRefTable colRefs) =>
        keys.Select(k => colRefs.Get(k)).Select(c => new HashKeyColumn(c.Type, c.IsNullable)).ToList();
}
