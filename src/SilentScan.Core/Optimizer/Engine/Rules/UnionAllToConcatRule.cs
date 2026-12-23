using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class UnionAllToConcatRule : IEngineRule
{
    private const int FixesCompatibilityLevel = 170;

    public int RuleId { get; set; }

    public string Name => "UnionAllToConcat";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => EngineImplementationPromise.Default;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelUnionAll && expr.ChildGroupIds.Count == 2;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var union = (RelUnionAll)expr.Op;
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var rowGoal = context.RequiredProperties.RowGoal;
        var group = context.Group;
        var batchMode = context.CostContext.BatchModeEnabled
            && group.EstimatedRows >= CostConstants.BatchModeRowstoreThreshold
            && Costing.EngineOperatorCostVerifier.SupportsBatchModeTypes(group.Properties.OutputCols, context.Memo.ColRefs);

        var forms = context.Memo.UnionForms;
        var concatDisabled = (forms & (UnionHintForms.Merge | UnionHintForms.Concat)) == UnionHintForms.Merge;
        var mergeDisabled = (forms & (UnionHintForms.Merge | UnionHintForms.Concat)) == UnionHintForms.Concat;
        var arms = UnionArms.OfUnionAll(expr, context.Memo);

        var childReq = context.PassBitmaps(new RequiredProperties(EquatableList<ColRefSortKey>.Empty, parallel, rowGoal, batchMode));
        if (!concatDisabled && Inputs(context, arms.Select(arm => (arm.GroupId, childReq))) is { } plans)
        {
            var isBatch = batchMode && plans.Exists(static plan => plan.IsBatchMode);
            var children = plans.Select(static plan => plan.Node).ToList();
            var combinedCost = EngineAccessHelper.CombineConcatCosts(children, isMergeConcat: false, group.EstimatedRows, parallel ? context.CostContext.EffectiveDop : 1);
            var node = new PhysicalPlanNode(
                PhysicalOperatorKind.Concatenation,
                "Concatenation",
                group.EstimatedRows,
                group.AverageRowBytes,
                combinedCost,
                children,
                new PhysicalPlanMetadata())
            {
                IsParallel = parallel,
                IsBatchMode = isBatch,
            };

            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(node, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, parallel, isBatch));
        }

        var required = context.RequiredProperties.RequiredOrder;
        if (mergeDisabled || (!concatDisabled && required.Count == 0))
        {
            yield break;
        }

        var keepsRequiredOrderOnly = context.CostContext.CompatibilityLevel >= FixesCompatibilityLevel
            || context.CeOptions.QueryOptimizerHotfixesEnabled;
        var mergeOrder = keepsRequiredOrderOnly ? required : WithEveryColumn(union, required);
        var orders = new List<(int GroupId, RequiredProperties Required)>(arms.Count);
        foreach (var arm in arms)
        {
            if (MapOrder(union, mergeOrder, group.Properties.EquivalenceClasses, arm) is not { } order)
            {
                yield break;
            }

            orders.Add((arm.GroupId, new RequiredProperties(order, parallel, rowGoal)));
        }

        if (Inputs(context, orders) is not { } ordered)
        {
            yield break;
        }

        var orderedChildren = ordered.Select(static plan => plan.Node).ToList();
        var mergeCost = UnionArmsToConcatRule.MergeUnionCost(
            orderedChildren,
            group.EstimatedRows,
            context.CostContext with { EffectiveDop = parallel ? context.CostContext.EffectiveDop : 1 },
            arms.Exists(arm => !context.Memo.GetGroup(arm.GroupId).Properties.OuterRefs.IsEmpty));
        var mergeNode = new PhysicalPlanNode(
            PhysicalOperatorKind.Concatenation,
            "Concatenation (Merge)",
            group.EstimatedRows,
            group.AverageRowBytes,
            mergeCost,
            orderedChildren,
            new PhysicalPlanMetadata())
        {
            IsParallel = parallel,
        };

        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(mergeNode, mergeOrder, ColRefSet.Empty, parallel, IsBatchMode: false));
    }

    private static List<DeliveredPlan>? Inputs(EngineRuleContext context, IEnumerable<(int GroupId, RequiredProperties Required)> inputs)
    {
        var plans = new List<DeliveredPlan>();
        foreach (var (groupId, required) in inputs)
        {
            if (context.OptimizeChild(groupId, required) is not { } plan)
            {
                return null;
            }

            plans.Add(plan);
        }

        return plans;
    }

    private static EquatableList<ColRefSortKey> WithEveryColumn(RelUnionAll union, EquatableList<ColRefSortKey> required)
    {
        var keys = new List<ColRefSortKey>(required);
        foreach (var mapping in union.ColumnMappings)
        {
            if (!keys.Exists(key => key.ColRef == mapping.OutputCol))
            {
                keys.Add(new ColRefSortKey(mapping.OutputCol));
            }
        }

        return EquatableList.From(keys);
    }

    private static EquatableList<ColRefSortKey>? MapOrder(
        RelUnionAll union,
        EquatableList<ColRefSortKey> requiredOrder,
        ColRefEquivalenceClasses eqClasses,
        UnionArm arm)
    {
        var keys = new List<ColRefSortKey>(requiredOrder.Count);
        foreach (var key in requiredOrder)
        {
            var position = 0;
            while (position < union.ColumnMappings.Count
                && union.ColumnMappings[position].OutputCol != key.ColRef
                && !eqClasses.AreEquivalent(union.ColumnMappings[position].OutputCol, key.ColRef))
            {
                position++;
            }

            if (position == union.ColumnMappings.Count)
            {
                return null;
            }

            keys.Add(new ColRefSortKey(arm.Columns[position], key.Descending));
        }

        return EquatableList.From(keys);
    }
}
