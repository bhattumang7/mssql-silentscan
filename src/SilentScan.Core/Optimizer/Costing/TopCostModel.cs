namespace SilentScan.Core.Optimizer.Costing;

public static class TopCostModel
{
    private static double H(double value) => CorrelatedExecutionModel.Handle(value);

    public static OperatorCost? Cost(
        OptCostLines child,
        OperatorCost childCost,
        double outputRows,
        double offsetRows,
        bool childUnbound)
    {
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(childCost);

        var firstGoal = H(offsetRows + (outputRows < 1.0 ? outputRows : 1.0));
        var cpuFirst = H(CostConstants.TopCpuPerRow * firstGoal);
        var cpuLast = H(CostConstants.TopCpuPerRow * H(offsetRows + outputRows));
        var lastGoal = H(outputRows + offsetRows);
        if (child.Card <= lastGoal)
        {
            lastGoal = 0.0;
        }

        var initialFirst = H(cpuFirst + H(child.InitialAtGoal(firstGoal)));
        var initialLast = H(cpuLast + H(child.InitialAtGoal(lastGoal)));
        var rewindFirst = H(cpuFirst + H(child.RewindAtGoal(firstGoal)));
        var rewindLast = H(cpuLast + H(child.RewindAtGoal(lastGoal)));
        var rebindFirst = rewindFirst;
        var rebindLast = rewindLast;
        if (childUnbound)
        {
            rebindFirst = H(cpuFirst + H(child.RebindAtGoal(firstGoal)));
            rebindLast = H(cpuLast + H(child.RebindAtGoal(lastGoal)));
        }

        var lines = OptCostLines.FromTotals(
            initialFirst,
            initialLast,
            rewindFirst,
            rewindLast,
            rebindFirst,
            rebindLast,
            outputRows,
            new CpuIo(cpuLast, 0.0));
        return new OperatorCost(
            0.0,
            cpuLast,
            lines.InitialAtGoal(0.0),
            childCost.MemoryGrantKb,
            childCost.SpillIoCost,
            0.0,
            childCost.EffectiveSubtreeIoCost,
            lines);
    }
}
