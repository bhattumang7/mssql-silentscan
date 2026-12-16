namespace SilentScan.Core.Optimizer.Costing;

public static class TopCostModel
{
    private static double H(double value) => CorrelatedExecutionModel.Handle(value);

    public static OperatorCost? Cost(
        OptCostLines child,
        OperatorCost childCost,
        double outputRows,
        double offsetRows,
        bool childUnbound,
        bool emptyComputeScalarAbove = false)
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
        var shift = emptyComputeScalarAbove ? H(CostConstants.ComputeScalarCpuPerRow * outputRows) : 0.0;
        var displayed = lines;
        if (shift != 0.0)
        {
            lines = OptCostLines.FromTotals(
                H(initialFirst + shift),
                H(initialLast + shift),
                H(rewindFirst + shift),
                H(rewindLast + shift),
                H(rebindFirst + shift),
                H(rebindLast + shift),
                outputRows,
                new CpuIo(cpuLast, 0.0)) with { DisplayedLines = displayed };
        }

        return new OperatorCost(
            0.0,
            cpuLast,
            displayed.InitialAtGoal(0.0),
            childCost.MemoryGrantKb,
            childCost.SpillIoCost,
            0.0,
            childCost.EffectiveSubtreeIoCost,
            lines);
    }
}
