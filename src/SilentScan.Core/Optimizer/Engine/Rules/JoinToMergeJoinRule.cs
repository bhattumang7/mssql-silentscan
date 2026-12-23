using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using JoinHint = Microsoft.SqlServer.TransactSql.ScriptDom.JoinHint;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class JoinToMergeJoinRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "JoinToMergeJoin";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.Search1 | EngineStages.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) =>
        IsKeylessFull(expr, context)
            ? EngineImplementationPromise.Default
            : JoinImplementationPromise.ForMerge(expr, context);

    internal static bool IsKeylessFull(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelJoin { IsApply: false } join
        && expr.ChildGroupIds.Count == 2
        && IsKeylessFullJoin(join, context.Memo.GetGroup(expr.ChildGroupIds[0]), context.Memo.GetGroup(expr.ChildGroupIds[1]), context);

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (!context.AllowMergeJoin || expr.Op is not RelJoin join || expr.ChildGroupIds.Count != 2 || join.IsApply || !join.Allows(JoinHint.Merge))
        {
            return false;
        }

        if ((context.ForceLoop || context.ForceHash) && !context.ForceMerge)
        {
            return false;
        }

        if (join.Kind == JoinKind.FullOuter)
        {
            return true;
        }

        if (!context.ForceMerge)
        {
            return JoinEquiKeyAvailability.HasKeys(join, context.Memo.GetGroup(expr.ChildGroupIds[0]), context.Memo.GetGroup(expr.ChildGroupIds[1]));
        }

        return join.Predicates.Any(p => p.Operator == ComparisonOperator.Equal);
    }

    private static bool IsKeylessFullJoin(RelJoin join, EngineGroup left, EngineGroup right, EngineRuleContext context) =>
        join.Kind == JoinKind.FullOuter
        && (context.ForceMerge
            ? !join.Predicates.Any(p => p.Operator == ComparisonOperator.Equal)
            : !JoinEquiKeyAvailability.HasKeys(join, left, right));

    private static IEnumerable<EngineSubstitute> ApplyKeylessFullJoin(RelJoin join, int leftId, int rightId, EngineRuleContext context)
    {
        if (context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1)
        {
            yield break;
        }

        var leftGroup = context.Memo.GetGroup(leftId);
        var rightGroup = context.Memo.GetGroup(rightId);
        var group = context.Group;
        var rowGoal = context.RequiredProperties.RowGoal;
        var leftRequired = new RequiredProperties(
            EquatableList<ColRefSortKey>.Empty,
            false,
            RowGoal: RowGoalModel.CalculateChildsRowGoal(leftGroup.EstimatedRows, group.EstimatedRows, rowGoal).RowGoal);
        var rightRequired = new RequiredProperties(
            EquatableList<ColRefSortKey>.Empty,
            false,
            RowGoal: RowGoalModel.CalculateChildsRowGoal(rightGroup.EstimatedRows, group.EstimatedRows, rowGoal).RowGoal);
        leftRequired = context.ForJoinInput(context.JoinBitmaps(leftRequired, join.Kind, 0, leftId, rightId), leftGroup);
        rightRequired = context.ForJoinInput(context.JoinBitmaps(rightRequired, join.Kind, 1, rightId, leftId), rightGroup);

        var leftPlan = context.OptimizeChild(leftId, leftRequired);
        var rightPlan = context.OptimizeChild(rightId, rightRequired);
        if (leftPlan is null || rightPlan is null)
        {
            yield break;
        }

        var mergeOpts = new MergeJoinOptions(
            Kind: join.Kind,
            IsManyToMany: leftGroup.EstimatedRows > 1.0,
            LeftDistinct: leftGroup.EstimatedRows,
            RightDistinct: rightGroup.EstimatedRows,
            RowGoal: rowGoal,
            KeyColumnCount: 0,
            HasResidual: join.Predicates.Count > 0 || join.ResidualPredicate is not null,
            PredicateUnits: HashJoinOptionsFactory.PredicateUnits(join));
        var cost = OperatorCostModel.CostMergeJoin(
            new JoinChildInput(leftPlan.Node.Cost, leftGroup.EstimatedRows, leftGroup.AverageRowBytes),
            new JoinChildInput(rightPlan.Node.Cost, rightGroup.EstimatedRows, rightGroup.AverageRowBytes),
            group.EstimatedRows,
            context.CostContext with { EffectiveDop = 1 },
            mergeOpts);

        var node = new PhysicalPlanNode(
            PhysicalOperatorKind.MergeJoin,
            $"Merge Join ({join.Kind})",
            group.EstimatedRows,
            group.AverageRowBytes,
            cost,
            [leftPlan.Node, rightPlan.Node],
            new PhysicalPlanMetadata(JoinKind: join.Kind, KeyColumnCount: 0)
            {
                IsManyToMany = mergeOpts.IsManyToMany,
                JoinPredicates = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, context.Memo.ColRefs),
                MergeLeftDistinct = mergeOpts.LeftDistinct,
                MergeRightDistinct = mergeOpts.RightDistinct,
                HasResidual = mergeOpts.HasResidual,
                JoinPredicateUnits = mergeOpts.PredicateUnits,
            })
        {
            ActiveRowGoal = rowGoal,
        };

        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(node, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, false, IsBatchMode: false));
    }

    private static DeliveredPlan? RepartitionedInput(
        EngineRuleContext context,
        int groupId,
        EngineGroup group,
        IEnumerable<ColRefId> keys,
        RequiredProperties required)
    {
        var keyColumns = keys.ToList();
        var input = context.OptimizeChild(groupId, RequiredProperties.AnyParallel with { RowGoal = required.RowGoal, Bitmaps = required.Bitmaps });
        if (input is null || ParallelJoinExchangeRule.KeyRowBytes(keyColumns, context.Memo.ColRefs) is not { } keyBytes)
        {
            return null;
        }

        var node = ParallelJoinExchangeRule.Repartition(input.Node, group, keyColumns.Count, keyBytes, context);
        var repartitioned = input with { Node = node, DeliveredOrder = EquatableList<ColRefSortKey>.Empty, IsParallel = true };
        return EnginePropertyEnforcer.Enforce(
            repartitioned,
            required,
            group.Properties.EquivalenceClasses,
            context.Memo.ColRefs,
            context.CostContext,
            group.Properties.OutputCols.Count,
            !group.Properties.OuterRefs.IsEmpty,
            group.Properties.MaxCardinality);
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var join = (RelJoin)expr.Op;
        var leftId = expr.ChildGroupIds[0];
        var rightId = expr.ChildGroupIds[1];
        return IsKeylessFullJoin(join, context.Memo.GetGroup(leftId), context.Memo.GetGroup(rightId), context)
            ? ApplyKeylessFullJoin(join, leftId, rightId, context)
            : ApplyKeyedJoin(join, leftId, rightId, context);
    }

    private static IEnumerable<EngineSubstitute> ApplyKeyedJoin(RelJoin join, int leftId, int rightId, EngineRuleContext context)
    {
        var eqPreds = join.Predicates.Where(p => p.Operator == ComparisonOperator.Equal).ToList();
        var leftGroup = context.Memo.GetGroup(leftId);
        var rightGroup = context.Memo.GetGroup(rightId);
        var group = context.Group;
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };

        var leftEqCols = ColRefSet.From(eqPreds.Select(p => p.LeftCol));
        var isManyToMany = !leftGroup.Properties.HasUniqueKey(leftEqCols);
        var leftDistinct = GroupByAndSetOpCeCalculator.EstimateGroupBy(
            leftGroup.Stats, eqPreds.Select(p => p.LeftCol).Distinct().ToList(), false, context.CeOptions).EstimatedRows;
        var rightDistinct = GroupByAndSetOpCeCalculator.EstimateGroupBy(
            rightGroup.Stats, eqPreds.Select(p => p.RightCol).Distinct().ToList(), false, context.CeOptions).EstimatedRows;
        var hasResidual = EngineAccessHelper.HasResidual(join, eqPreds);
        var withoutResidual = hasResidual ? EngineAccessHelper.EstimateWithoutResidual(join, eqPreds, leftGroup, rightGroup, context) : (JoinWithoutResidualEstimate?)null;
        var mergeOpts = new MergeJoinOptions(
            Kind: join.Kind,
            IsManyToMany: isManyToMany,
            LeftDistinct: leftDistinct,
            RightDistinct: rightDistinct,
            RowGoal: context.RequiredProperties.RowGoal,
            KeyColumnCount: eqPreds.Count,
            HasResidual: hasResidual,
            WithoutResidual: withoutResidual,
            PredicateUnits: HashJoinOptionsFactory.PredicateUnits(join),
            FrequentValues: context.CeOptions.Estimator == CardinalityEstimator.Legacy
                ? HashJoinOptionsFactory.ExtractFrequentValues(eqPreds, leftGroup, rightGroup)?
                    .ConvertAll(pair => new MergeFrequentValue(pair.BuildRows * pair.ProbeRows, pair.BuildRows, pair.ProbeRows))
                : null);
        var joinPreds = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, context.Memo.ColRefs);

        var leftRowGoal = RowGoalModel.CalculateChildsRowGoal(leftGroup.EstimatedRows, group.EstimatedRows, context.RequiredProperties.RowGoal).RowGoal;
        var rightRowGoal = RowGoalModel.CalculateChildsRowGoal(rightGroup.EstimatedRows, group.EstimatedRows, context.RequiredProperties.RowGoal).RowGoal;

        foreach (var (leftKeys, rightKeys) in BuildCandidateOrders(eqPreds, context.RequiredProperties.RequiredOrder, group.Properties.EquivalenceClasses))
        {
            var leftRequired = context.JoinBitmaps(new RequiredProperties(leftKeys, parallel, RowGoal: leftRowGoal), join.Kind, 0, leftId, rightId);
            var rightRequired = context.JoinBitmaps(new RequiredProperties(rightKeys, parallel, RowGoal: rightRowGoal), join.Kind, 1, rightId, leftId);
            if (!parallel)
            {
                leftRequired = context.ForJoinInput(leftRequired, leftGroup);
                rightRequired = context.ForJoinInput(rightRequired, rightGroup);
            }

            var leftPlan = parallel
                ? RepartitionedInput(context, leftId, leftGroup, eqPreds.Select(p => p.LeftCol), leftRequired)
                : context.OptimizeChild(leftId, leftRequired);
            var rightPlan = parallel
                ? RepartitionedInput(context, rightId, rightGroup, eqPreds.Select(p => p.RightCol), rightRequired)
                : context.OptimizeChild(rightId, rightRequired);
            if (leftPlan is null || rightPlan is null)
            {
                continue;
            }

            var cost = OperatorCostModel.CostMergeJoin(
                new JoinChildInput(leftPlan.Node.Cost, leftGroup.EstimatedRows, leftGroup.AverageRowBytes),
                new JoinChildInput(rightPlan.Node.Cost, rightGroup.EstimatedRows, rightGroup.AverageRowBytes),
                group.EstimatedRows,
                ctx,
                mergeOpts);

            var node = new PhysicalPlanNode(
                PhysicalOperatorKind.MergeJoin,
                $"Merge Join ({join.Kind})",
                group.EstimatedRows,
                group.AverageRowBytes,
                cost,
                [leftPlan.Node, rightPlan.Node],
                new PhysicalPlanMetadata(JoinKind: join.Kind, KeyColumnCount: eqPreds.Count)
                {
                    IsManyToMany = isManyToMany,
                    JoinPredicates = joinPreds,
                    MergeLeftDistinct = leftDistinct,
                    MergeRightDistinct = rightDistinct,
                    HasResidual = hasResidual,
                    JoinWithoutResidual = withoutResidual,
                    JoinPredicateUnits = mergeOpts.PredicateUnits,
                })
            {
                IsParallel = parallel,
                ActiveRowGoal = context.RequiredProperties.RowGoal,
            };

            var deliveredOrder = join.Kind switch
            {
                JoinKind.Inner or JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi =>
                    leftPlan.DeliveredOrder.Count >= leftKeys.Count ? leftPlan.DeliveredOrder : leftKeys,
                JoinKind.RightOuter or JoinKind.RightSemi or JoinKind.RightAntiSemi =>
                    rightPlan.DeliveredOrder.Count >= rightKeys.Count ? rightPlan.DeliveredOrder : rightKeys,
                _ => EquatableList<ColRefSortKey>.Empty,
            };
            var eqBound = join.Kind switch
            {
                JoinKind.Inner => leftPlan.EqualityBound.Union(rightPlan.EqualityBound),
                JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi => leftPlan.EqualityBound,
                JoinKind.RightOuter or JoinKind.RightSemi or JoinKind.RightAntiSemi => rightPlan.EqualityBound,
                _ => ColRefSet.Empty,
            };
            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(node, deliveredOrder, eqBound, parallel, IsBatchMode: false));
        }
    }

    private static IEnumerable<(EquatableList<ColRefSortKey> LeftKeys, EquatableList<ColRefSortKey> RightKeys)> BuildCandidateOrders(
        List<JoinColPredicate> eqPreds,
        EquatableList<ColRefSortKey> requiredOrder,
        ColRefEquivalenceClasses eqClasses)
    {
        var aligned = new List<(JoinColPredicate Pred, bool Desc)>(eqPreds.Count);
        var used = new bool[eqPreds.Count];
        foreach (var rk in requiredOrder)
        {
            var matched = false;
            for (var i = 0; i < eqPreds.Count; i++)
            {
                if (!used[i]
                    && (eqClasses.AreEquivalent(eqPreds[i].LeftCol, rk.ColRef)
                        || eqClasses.AreEquivalent(eqPreds[i].RightCol, rk.ColRef)))
                {
                    used[i] = true;
                    aligned.Add((eqPreds[i], rk.Descending));
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                break;
            }
        }

        for (var i = 0; i < eqPreds.Count; i++)
        {
            if (!used[i])
            {
                aligned.Add((eqPreds[i], false));
            }
        }

        yield return (
            EquatableList.From(aligned.Select(a => new ColRefSortKey(a.Pred.LeftCol, a.Desc))),
            EquatableList.From(aligned.Select(a => new ColRefSortKey(a.Pred.RightCol, a.Desc))));

        if (requiredOrder.Count == 0)
        {
            yield return (
                EquatableList.From(aligned.Select(a => new ColRefSortKey(a.Pred.LeftCol, true))),
                EquatableList.From(aligned.Select(a => new ColRefSortKey(a.Pred.RightCol, true))));
        }
    }
}
