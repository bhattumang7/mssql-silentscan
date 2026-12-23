using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class UnionArmsToConcatRule : IEngineRule
{
    private const int ModernCompatibilityLevel = 160;

    public int RuleId { get; set; }

    public string Name => "UnionArmsToConcat";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.TrivialPlan | EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => EngineImplementationPromise.Default;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) => expr.Op is RelUnionArms;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        if (Concatenate(expr, context, EquatableList<ColRefSortKey>.Empty, "Concatenation", parallel) is { } plain)
        {
            yield return EngineSubstitute.FromPhysical(plain);
        }

        var order = context.RequiredProperties.RequiredOrder;
        if (order.Count > 0
            && Concatenate(expr, context, order, "Concatenation (Merge)", parallel) is { } merged)
        {
            yield return EngineSubstitute.FromPhysical(merged);
        }
    }

    private static DeliveredPlan? Concatenate(
        EngineGroupExpr expr,
        EngineRuleContext context,
        EquatableList<ColRefSortKey> order,
        string label,
        bool parallel)
    {
        var children = new List<PhysicalPlanNode>(expr.ChildGroupIds.Count);
        var required = order.Count > 0
            ? new RequiredProperties(order, parallel)
            : context.PassBitmaps(new RequiredProperties(order, parallel));
        foreach (var childId in expr.ChildGroupIds)
        {
            if (context.OptimizeChild(childId, required) is not { } child)
            {
                return null;
            }

            children.Add(child.Node);
        }

        var group = context.Group;
        var node = new PhysicalPlanNode(
            PhysicalOperatorKind.Concatenation,
            label,
            group.EstimatedRows,
            group.AverageRowBytes,
            order.Count > 0
                ? MergeUnionCost(
                    children,
                    group.EstimatedRows,
                    context.CostContext with { EffectiveDop = parallel ? context.CostContext.EffectiveDop : 1 },
                    expr.ChildGroupIds.Any(childId => !context.Memo.GetGroup(childId).Properties.OuterRefs.IsEmpty))
                : EngineAccessHelper.CombineConcatCosts(children, isMergeConcat: false, group.EstimatedRows, parallel ? context.CostContext.EffectiveDop : 1),
            children,
            new PhysicalPlanMetadata())
        {
            IsParallel = parallel,
        };
        return new DeliveredPlan(node, order, ColRefSet.Empty, parallel, IsBatchMode: false);
    }

    public static OperatorCost MergeUnionCost(
        IReadOnlyList<PhysicalPlanNode> children,
        double outputRows,
        CostModelContext context,
        bool hasUnboundParameters)
    {
        ArgumentNullException.ThrowIfNull(children);
        ArgumentNullException.ThrowIfNull(context);

        var first = children[0].EstimatedRows;
        var rest = Math.Max(1.0, children.Sum(static child => child.EstimatedRows) - first);
        var local = MergeJoinCostModel.LocalCost(new MergeJoinLocalInput
        {
            EngineJoinType = RowGoalModel.EngineJoinType(JoinKind.Inner),
            ManyToMany = false,
            KeyColumnCount = 1,
            LeftCard = first,
            RightCard = rest,
            OutputCard = outputRows,
            LeftDistinct = first,
            RightDistinct = rest,
            RightRowBytes = children[0].AverageRowBytes,
            CompatibilityLevel = context.CompatibilityLevel,
            Dop = Math.Max(1, context.EffectiveDop),
        });
        var io = children.Sum(static child => child.Cost.EffectiveSubtreeIoCost) + local.Last.Io;
        return new OperatorCost(
            local.Last.Io,
            local.Last.Cpu,
            children.Sum(static child => child.Cost.SubtreeCost) + local.Last.Cpu + local.Last.Io,
            children.Max(static child => child.Cost.MemoryGrantKb),
            children.Sum(static child => child.Cost.SpillIoCost),
            0.0,
            io,
            MergeUnionLines(children, local.Last, outputRows, context, hasUnboundParameters));
    }

    private static OptCostLines? MergeUnionLines(
        IReadOnlyList<PhysicalPlanNode> children,
        CpuIo localLast,
        double outputRows,
        CostModelContext context,
        bool hasUnboundParameters)
    {
        var lines = children.Select(static child => child.Cost.Lines).OfType<OptCostLines>().ToList();
        if (context.EffectiveDop > 1 || lines.Count != children.Count)
        {
            return null;
        }

        var outputRate = CostConstants.MergeOutputCpuPerRow - CostConstants.MergeCpuPerRow;
        var firstCpu = (outputRate * Math.Max(0.0, outputRows - 1.0)) + CostConstants.MergeCpuPerRow + CostConstants.MergeStartupCpu;
        var lastTotal = localLast.Cpu + localLast.Io;
        var firstTotal = Math.Min(firstCpu + localLast.Io, lastTotal);
        var modern = context.CompatibilityLevel >= ModernCompatibilityLevel;
        var goal = Math.Min(1.0, outputRows);
        var search = Combine(lines, firstTotal, lastTotal, goal, modern, hasUnboundParameters, outputRows, localLast);
        var shown = Combine(lines.Select(static line => line.Displayed()).ToList(), firstTotal, lastTotal, goal, modern, hasUnboundParameters, outputRows, localLast);
        return search with { DisplayedLines = shown };
    }

    private static OptCostLines Combine(
        List<OptCostLines> children,
        double localFirst,
        double localLast,
        double goal,
        bool modern,
        bool hasUnboundParameters,
        double outputRows,
        CpuIo initialLastRow)
    {
        var streamed = modern ? children : [children[0]];
        double First(Func<OptCostLines, double, double> at) =>
            localFirst + streamed.Select((child, index) => at(child, index == 0 ? goal : 1.0)).Sum();
        double Last(Func<OptCostLines, double, double> at) =>
            localLast + children.Sum(child => at(child, Math.Max(1.0, child.Card)));
        Func<OptCostLines, double, double> initial = static (child, rows) => child.Initial(rows);
        Func<OptCostLines, double, double> rewind = static (child, rows) => child.Rewind(rows);
        Func<OptCostLines, double, double> rebind = hasUnboundParameters ? static (child, rows) => child.Rebind(rows) : rewind;
        return OptCostLines.FromTotals(
            First(initial),
            Last(initial),
            First(rewind),
            Last(rewind),
            First(rebind),
            Last(rebind),
            outputRows,
            initialLastRow);
    }
}
