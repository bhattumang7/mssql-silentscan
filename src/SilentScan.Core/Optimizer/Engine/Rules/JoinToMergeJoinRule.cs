using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class JoinToMergeJoinRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "JoinToMergeJoin";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.Search1 | EngineStages.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) =>
        context.ForceMerge ? 30 : 12;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (!context.AllowMergeJoin || expr.Op is not RelJoin join || expr.ChildGroupIds.Count != 2 || join.IsApply)
        {
            return false;
        }

        if ((context.ForceLoop || context.ForceHash) && !context.ForceMerge)
        {
            return false;
        }

        if (!context.ForceMerge)
        {
            return JoinEquiKeyAvailability.HasKeys(join, context.Memo.GetGroup(expr.ChildGroupIds[0]), context.Memo.GetGroup(expr.ChildGroupIds[1]));
        }

        return join.Predicates.Any(p => p.Operator == ComparisonOperator.Equal);
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var join = (RelJoin)expr.Op;
        var eqPreds = join.Predicates.Where(p => p.Operator == ComparisonOperator.Equal).ToList();
        var leftId = expr.ChildGroupIds[0];
        var rightId = expr.ChildGroupIds[1];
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
        var hasResidual = HasResidual(join, eqPreds);
        var withoutResidual = hasResidual ? EstimateWithoutResidual(join, eqPreds, leftGroup, rightGroup, context) : (JoinWithoutResidualEstimate?)null;
        var mergeOpts = new MergeJoinOptions(
            Kind: join.Kind,
            IsManyToMany: isManyToMany,
            LeftDistinct: leftDistinct,
            RightDistinct: rightDistinct,
            RowGoal: context.RequiredProperties.RowGoal,
            KeyColumnCount: eqPreds.Count,
            HasResidual: hasResidual,
            WithoutResidual: withoutResidual);
        var joinPreds = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, context.Memo.ColRefs);

        var leftRowGoal = RowGoalModel.CalculateChildsRowGoal(leftGroup.EstimatedRows, group.EstimatedRows, context.RequiredProperties.RowGoal).RowGoal;
        var rightRowGoal = RowGoalModel.CalculateChildsRowGoal(rightGroup.EstimatedRows, group.EstimatedRows, context.RequiredProperties.RowGoal).RowGoal;

        foreach (var (leftKeys, rightKeys) in BuildCandidateOrders(eqPreds, context.RequiredProperties.RequiredOrder, group.Properties.EquivalenceClasses))
        {
            var leftPlan = context.OptimizeChild(leftId, new RequiredProperties(leftKeys, parallel, RowGoal: leftRowGoal));
            var rightPlan = context.OptimizeChild(rightId, new RequiredProperties(rightKeys, parallel, RowGoal: rightRowGoal));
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
                    MergeWithoutResidual = withoutResidual,
                })
            {
                IsParallel = parallel,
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

    private static bool HasResidual(RelJoin join, List<JoinColPredicate> eqPreds) =>
        join.ResidualPredicate is not null || eqPreds.Count != join.Predicates.Count;

    private static JoinWithoutResidualEstimate EstimateWithoutResidual(
        RelJoin join,
        List<JoinColPredicate> eqPreds,
        EngineGroup left,
        EngineGroup right,
        EngineRuleContext context)
    {
        var keysOnly = join with { Predicates = EquatableList.From(eqPreds), ResidualPredicate = null };

        double Estimate(JoinKind kind) => JoinCeCalculator.EstimateJoin(
            left.Stats,
            right.Stats,
            keysOnly with { Kind = kind },
            context.Memo.ColRefs,
            context.CeOptions,
            left.Properties,
            right.Properties).EstimatedRows;

        var output = Estimate(join.Kind);
        var leftAnti = join.Kind switch
        {
            JoinKind.LeftOuter or JoinKind.FullOuter => Estimate(JoinKind.LeftAntiSemi),
            JoinKind.LeftAntiSemi => output,
            _ => 0.0,
        };
        var rightAnti = join.Kind switch
        {
            JoinKind.RightOuter or JoinKind.FullOuter => Estimate(JoinKind.RightAntiSemi),
            JoinKind.RightAntiSemi => output,
            _ => 0.0,
        };
        return new JoinWithoutResidualEstimate(output, leftAnti, rightAnti);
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
