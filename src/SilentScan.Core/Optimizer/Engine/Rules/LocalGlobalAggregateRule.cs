using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class LocalGlobalAggregateRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "LocalGlobalAggregate";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.Search1 | EngineStages.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) =>
        EngineImplementationPromise.ForLocalAggregate(expr, context);

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelGroupBy { HasGroupingSets: false, GroupByCols.Count: > 0 } gb
        && gb.DistinctAggCols is not { Count: > 0 }
        && gb.Aggregates?.All(aggregate => aggregate.HasLocalStep) != false
        && expr.ChildGroupIds.Count == 1
        && context.RequiredProperties.Parallel
        && context.CostContext.EffectiveDop > 1
        && !UnionArms.DistinctOverConcatDisabled(expr, context.Memo);

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var gb = (RelGroupBy)expr.Op;
        var childId = expr.ChildGroupIds[0];
        var childGroup = context.Memo.GetGroup(childId);
        var group = context.Group;
        var ctx = context.CostContext;

        var childPlan = context.OptimizeChild(childId, context.PassBitmaps(RequiredProperties.AnyParallel));
        if (childPlan is null)
        {
            yield break;
        }

        var gbColNames = gb.GroupByCols
            .Select(c => context.Memo.ColRefs.Get(c).BaseColumnName ?? context.Memo.ColRefs.Get(c).DebugName)
            .ToList();

        var localEstGroups = LocalAggregateRows(childGroup.EstimatedRows, group.EstimatedRows, ctx.EffectiveDop);
        var simpleAggregates = gb.Aggregates?.SelectMany(aggregate => aggregate.SimpleAggregates()).Distinct().ToList();
        var hashOpts = HashAggregateOptionsFactory.Create(gb, childGroup, group, context, batchMode: false, simpleAggregates);

        var localColumns = gb.GroupByCols.Select(context.Memo.ColRefs.RowColumn)
            .Concat(StateTypes(gb, childGroup.Properties.NotNullCols).Select(type => (Type: type, AverageLength: (int?)null)))
            .ToList();
        var localOutputTypes = localColumns.Select(column => column.Type).ToList();
        var stateTypesKnown = gb.Aggregates is { Count: > 0 } && !localOutputTypes.Contains(null);
        var stateRowBytes = stateTypesKnown ? OperatorCostModel.RowBytes(localColumns) : group.AverageRowBytes;
        var stateColumns = stateTypesKnown ? localOutputTypes.Count : Math.Max(1, gb.OutputCols.Count);

        var localName = gb.Aggregates?.Any(aggregate => aggregate.IsExpanded) == true ? "Aggregate" : "Partial Aggregate";
        var localCost = OperatorCostModel.CostHashAggregate(childPlan.Node.Cost, childGroup.EstimatedRows, localEstGroups, ctx, hashOpts);
        var localNode = new PhysicalPlanNode(
            PhysicalOperatorKind.HashAggregate,
            $"Hash Match ({localName} {string.Join(", ", gbColNames)})",
            localEstGroups,
            stateRowBytes,
            localCost,
            [childPlan.Node],
            new PhysicalPlanMetadata(HasAggregateExpressions: gb.HasAggregateExpressions) { GroupByColumns = gbColNames, StateColumns = stateColumns })
        {
            IsParallel = true,
        };

        var exchCost = OperatorCostModel.CostExchange(
            localCost,
            localEstGroups,
            stateRowBytes,
            outputColumns: stateColumns,
            effectiveDop: ctx.EffectiveDop,
            new ExchangeOptions(
                IsOrderPreserving: false,
                HashKeyColumns: gb.GroupByCols.Count,
                HashKeyBytes: gb.GroupByCols.Count > 0 ? ParallelJoinExchangeRule.KeyRowBytes(gb.GroupByCols, context.Memo.ColRefs) ?? 0.0 : 0.0));
        var exchNode = new PhysicalPlanNode(
            PhysicalOperatorKind.ParallelExchange,
            gb.GroupByCols.Count == 0 ? "Parallelism (Gather Streams)" : "Parallelism (Repartition Streams)",
            localEstGroups,
            stateRowBytes,
            exchCost,
            [localNode],
            new PhysicalPlanMetadata())
        {
            IsParallel = true,
        };

        var globalRecord = HashAggregateOptionsFactory.Record(gb, simpleAggregates, localOutputTypes);
        var globalOpts = hashOpts with { RecordWidth = globalRecord?.Width, RecordKeyBytes = globalRecord?.KeyBytes };
        var globalCost = OperatorCostModel.CostHashAggregate(exchCost, localEstGroups, group.EstimatedRows, ctx, globalOpts);
        var globalNode = new PhysicalPlanNode(
            PhysicalOperatorKind.HashAggregate,
            $"Hash Match (Aggregate {string.Join(", ", gbColNames)})",
            group.EstimatedRows,
            stateRowBytes,
            globalCost,
            [exchNode],
            new PhysicalPlanMetadata(HasAggregateExpressions: gb.HasAggregateExpressions) { GroupByColumns = gbColNames, StateColumns = stateColumns })
        {
            IsParallel = true,
        };

        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(globalNode, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, IsParallel: true, IsBatchMode: false));
    }

    private static IEnumerable<SqlType?> StateTypes(RelGroupBy groupBy, ColRefSet notNull)
    {
        var aggregates = groupBy.Aggregates?.ToList() ?? [];
        var states = aggregates.SelectMany(aggregate => aggregate.SimpleAggregates()
            .Where(state => !(groupBy.GroupByCols.Count > 0
                && aggregate is { Name: "SUM", Argument: ScaColRef column }
                && notNull.Contains(column.ColRef)
                && state.Name != GroupByAggregate.AccumulateName))
            .Select(state => (state.Name, state.Argument, state.ResultType, Owner: state.Name == GroupByAggregate.AccumulateName ? aggregate.Name : string.Empty)));
        return states.Distinct().Select(state => state.ResultType);
    }

    internal static double LocalAggregateRows(double inputRows, double groups, int dop)
    {
        if (inputRows == 0.0)
        {
            return 0.0;
        }

        if (dop == 1)
        {
            return groups;
        }

        var rowsPerGroup = CorrelatedExecutionModel.Handle(inputRows / groups);
        var missed = Math.Pow(CorrelatedExecutionModel.Handle(1.0 - CorrelatedExecutionModel.Handle(1.0 / dop)), rowsPerGroup);
        var streamsPerGroup = Math.Max(1.0, CorrelatedExecutionModel.Handle(CorrelatedExecutionModel.Handle(1.0 - missed) * dop));
        return Math.Min(inputRows, CorrelatedExecutionModel.Handle(streamsPerGroup * groups));
    }
}
