using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;
using JoinHint = Microsoft.SqlServer.TransactSql.ScriptDom.JoinHint;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class ParallelJoinExchangeRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "ParallelJoinExchange";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.Search1 | EngineStages.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) =>
        JoinImplementationPromise.ForHash(JoinOf(expr.Op)!, expr, context) - 1;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        JoinOf(expr.Op) is { } join
        && expr.ChildGroupIds.Count == 2
        && !join.IsApply
        && join.Allows(JoinHint.Hash)
        && !context.ForceLoop
        && !context.ForceMerge
        && join.Predicates.Any(p => p.Operator == ComparisonOperator.Equal)
        && context.RequiredProperties.Parallel
        && context.CostContext.EffectiveDop > 1;

    private static RelJoin? JoinOf(RelOp op) => op switch
    {
        RelJoin join => join,
        RelBitmapJoin bitmap => bitmap.Join,
        _ => null,
    };

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var join = JoinOf(expr.Op)!;
        var leftId = expr.ChildGroupIds[0];
        var rightId = expr.ChildGroupIds[1];
        var leftGroup = context.Memo.GetGroup(leftId);
        var rightGroup = context.Memo.GetGroup(rightId);
        var group = context.Group;
        var ctx = context.CostContext;

        var largeInput = Math.Max(leftGroup.EstimatedRows, rightGroup.EstimatedRows) >= CostConstants.BatchModeRowstoreThreshold;
        var buildRequired = context.JoinBitmaps(RequiredProperties.AnyParallel, join.Kind, 0, leftId, rightId) with { PreferBatchMode = ctx.BatchModeEnabled && largeInput };
        var buildPlan = context.OptimizeChild(leftId, buildRequired);
        if (buildPlan is null)
        {
            yield break;
        }

        var batchInput = buildPlan.IsBatchMode || largeInput;
        var probeRequired = context.JoinBitmaps(RequiredProperties.AnyParallel, join.Kind, 1, rightId, leftId) with { PreferBatchMode = ctx.BatchModeEnabled && batchInput };
        var probePlan = ctx.BatchModeEnabled && batchInput ? null : context.OptimizeChild(rightId, probeRequired);
        var batchMode = ctx.BatchModeEnabled && (batchInput || probePlan is { IsBatchMode: true });
        if (batchMode)
        {
            var bitmapped = context.ProbeBitmaps(probeRequired, join, leftId, rightId);
            if (probePlan is null || !bitmapped.Equals(probeRequired))
            {
                probeRequired = bitmapped;
                probePlan = context.OptimizeChild(rightId, probeRequired);
            }
        }

        if (probePlan is null)
        {
            yield break;
        }

        var buildRows = buildRequired.Bitmaps.Reduce(leftGroup.EstimatedRows);
        var probeRows = probeRequired.Bitmaps.Reduce(rightGroup.EstimatedRows);
        var outputRows = context.RequiredProperties.Bitmaps.Reduce(group.EstimatedRows);

        var eqPreds = join.Predicates.Where(p => p.Operator == ComparisonOperator.Equal).ToList();
        var eqCount = eqPreds.Count;
        var leftKeyBytes = KeyRowBytes(eqPreds.Select(p => p.LeftCol), context.Memo.ColRefs);
        var rightKeyBytes = KeyRowBytes(eqPreds.Select(p => p.RightCol), context.Memo.ColRefs);
        var joinPreds = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, context.Memo.ColRefs);
        var hasResidual = eqCount > 0 && EngineAccessHelper.HasResidual(join, eqPreds);
        var bitmapExponent = context.RequiredProperties.Bitmaps.Total;
        var metadata = new PhysicalPlanMetadata(JoinKind: join.Kind)
        {
            JoinPredicates = joinPreds,
            HasResidual = hasResidual,
            JoinWithoutResidual = hasResidual
                ? EngineAccessHelper.EstimateWithoutResidual(join, eqPreds, leftGroup, rightGroup, context)
                : null,
            OutputBitmapExponent = bitmapExponent == 0 ? null : bitmapExponent,
            JoinPredicateUnits = HashJoinOptionsFactory.PredicateUnits(join),
        };

        (PhysicalPlanNode Build, PhysicalPlanNode Probe)? inputs = null;
        if (batchMode)
        {
            inputs = (buildPlan.Node, probePlan.Node);
        }
        else if (leftKeyBytes is { } leftBytes && rightKeyBytes is { } rightBytes)
        {
            inputs = (
                Repartition(buildPlan.Node, leftGroup, eqCount, leftBytes, context),
                Repartition(probePlan.Node, rightGroup, eqCount, rightBytes, context));
        }

        var broadcasts = !batchMode
            && leftGroup.EstimatedRows < CostConstants.BroadcastBuildRowLimit
            && ((RowGoalModel.EngineJoinType(join.Kind) - 2) & ~6) != 0;

        if (!broadcasts && inputs is { } pair)
        {
            var hashCost = OperatorCostModel.CostHashJoin(
                new JoinChildInput(pair.Build.Cost, buildRows, leftGroup.AverageRowBytes),
                new JoinChildInput(pair.Probe.Cost, probeRows, rightGroup.AverageRowBytes),
                outputRows,
                ctx,
                EngineAccessHelper.UnderRowGoal(
                    HashJoinOptionsFactory.Create(join, leftGroup, rightGroup, context, batchMode) with
                    {
                        WithoutResidual = metadata.JoinWithoutResidual,
                        BitmapExponent = metadata.OutputBitmapExponent,
                    },
                    probeRows,
                    outputRows,
                    context.RequiredProperties.RowGoal));
            var hashNode = new PhysicalPlanNode(
                PhysicalOperatorKind.HashJoin,
                $"Hash Match ({join.Kind})",
                outputRows,
                group.AverageRowBytes,
                hashCost,
                [pair.Build, pair.Probe],
                metadata)
            {
                IsParallel = true,
                IsBatchMode = batchMode,
                ActiveRowGoal = hashCost.Lines is null ? 0.0 : context.RequiredProperties.RowGoal,
            };

            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(hashNode, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, IsParallel: true, IsBatchMode: batchMode));
        }

        var serialBuild = broadcasts
            ? context.OptimizeChild(leftId, context.JoinBitmaps(RequiredProperties.AnySerial, join.Kind, 0, leftId, rightId))
            : null;
        if (serialBuild is not null)
        {
            var broadcastNode = Broadcast(serialBuild.Node, leftGroup, buildRows, context);
            var broadcastCost = broadcastNode.Cost;

            var broadcastProbe = AsRowModeHeapScan(probePlan.Node, ctx.EffectiveDop);
            var bHashCost = OperatorCostModel.CostHashJoin(
                new JoinChildInput(broadcastCost, buildRows, leftGroup.AverageRowBytes),
                new JoinChildInput(broadcastProbe.Cost, probeRows, rightGroup.AverageRowBytes),
                outputRows,
                ctx,
                EngineAccessHelper.UnderRowGoal(
                    HashJoinOptionsFactory.Create(join, leftGroup, rightGroup, context, batchMode) with
                    {
                        WithoutResidual = metadata.JoinWithoutResidual,
                        BitmapExponent = metadata.OutputBitmapExponent,
                    },
                    probeRows,
                    outputRows,
                    context.RequiredProperties.RowGoal));
            var bHashNode = new PhysicalPlanNode(
                PhysicalOperatorKind.HashJoin,
                $"Hash Match ({join.Kind})",
                outputRows,
                group.AverageRowBytes,
                bHashCost,
                [broadcastNode, broadcastProbe],
                metadata)
            {
                IsParallel = true,
                IsBatchMode = batchMode,
                ActiveRowGoal = bHashCost.Lines is null ? 0.0 : context.RequiredProperties.RowGoal,
            };

            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(bHashNode, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, IsParallel: true, IsBatchMode: batchMode));
        }
    }

    internal static PhysicalPlanNode Broadcast(PhysicalPlanNode input, EngineGroup group, double rows, EngineRuleContext context)
    {
        var ctx = context.CostContext;
        var carried = group.Properties.OutputCols.Intersect(context.Memo.NeededColumns(group.GroupId));
        var rowBytes = carried.Count < group.Properties.OutputCols.Count
            ? CascadesEngine.OutputRowBytes(carried, context.Memo.ColRefs) ?? group.AverageRowBytes
            : group.AverageRowBytes;
        var outputColumns = Math.Max(1, carried.Count);
        var cost = OperatorCostModel.CostExchange(
            input.Cost, rows * ctx.EffectiveDop, rowBytes,
            outputColumns, ctx.EffectiveDop,
            new ExchangeOptions(CompatibilityLevel: ctx.CompatibilityLevel));
        return new PhysicalPlanNode(
            PhysicalOperatorKind.ParallelExchange,
            "Parallelism (Broadcast Streams)",
            rows,
            rowBytes,
            cost,
            [input],
            new PhysicalPlanMetadata { ExchangeOutputColumns = outputColumns })
        {
            IsParallel = true,
        };
    }

    internal static PhysicalPlanNode Repartition(PhysicalPlanNode input, EngineGroup group, int keyColumns, double keyBytes, EngineRuleContext context)
    {
        var ctx = context.CostContext;
        input = AsRowModeHeapScan(input, ctx.EffectiveDop);
        var carried = group.Properties.OutputCols.Intersect(context.Memo.NeededColumns(group.GroupId));
        var rowBytes = CascadesEngine.OutputRowBytes(carried, context.Memo.ColRefs) ?? group.AverageRowBytes;
        var outputColumns = Math.Max(1, carried.Count);
        var cost = OperatorCostModel.CostExchange(
            input.Cost, group.EstimatedRows, rowBytes,
            outputColumns, ctx.EffectiveDop,
            new ExchangeOptions(HashKeyColumns: keyColumns, HashKeyBytes: keyBytes, CompatibilityLevel: ctx.CompatibilityLevel));
        return new PhysicalPlanNode(
            PhysicalOperatorKind.ParallelExchange,
            "Parallelism (Repartition Streams)",
            group.EstimatedRows,
            rowBytes,
            cost,
            [input],
            new PhysicalPlanMetadata { ExchangeHashKeyColumns = keyColumns, ExchangeHashKeyBytes = keyBytes, ExchangeOutputColumns = outputColumns })
        {
            IsParallel = true,
        };
    }

    private static PhysicalPlanNode AsRowModeHeapScan(PhysicalPlanNode input, int dop)
    {
        if (input is not { Kind: PhysicalOperatorKind.TableScan, Children.Count: 0, IsParallel: true, IsBatchMode: false, Cost.Lines: null }
            || input.ActiveRowGoal > 0.0)
        {
            return input;
        }

        var halfStartup = CostConstants.RangeCpuStartup / 2.0;
        var cost = input.Cost;
        var shaped = cost with
        {
            IoCost = cost.IoCost > 0.0 ? cost.IoCost + halfStartup : cost.IoCost,
            CpuCost = cost.CpuCost - (halfStartup / dop),
            SubtreeCost = cost.SubtreeCost + halfStartup - (halfStartup / dop),
            SubtreeIoCost = cost.EffectiveSubtreeIoCost + halfStartup,
        };
        return input with { Cost = shaped };
    }

    internal static double? KeyRowBytes(IEnumerable<ColRefId> keys, ColRefTable colRefs)
    {
        var columns = new List<RecordColumn>();
        foreach (var key in keys)
        {
            if (RecordColumn.From(colRefs.Get(key).Type) is not { } column)
            {
                return null;
            }

            columns.Add(column);
        }

        return HashRecordWidth.MeasureKeys(columns).AverageBytes;
    }
}
