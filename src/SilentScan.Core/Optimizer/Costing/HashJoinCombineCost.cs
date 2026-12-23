namespace SilentScan.Core.Optimizer.Costing;

public sealed record HashJoinRowGoal(
    double Goal,
    double RowsPerOutput,
    double NeededCard,
    bool BuildUnbound = false,
    bool ProbeUnbound = false);

public sealed record HashJoinCombineInput(
    OperatorCost Build,
    OperatorCost Probe,
    CpuIo LocalFirst,
    CpuIo LocalLast,
    double OutputCard,
    HashJoinRowGoal RowGoal,
    double PredicateCost = 0.0);

public static class HashJoinCombineCost
{
    public static OptCostLines Combine(HashJoinCombineInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var build = input.Build;
        var probe = input.Probe;
        var rows = input.RowGoal.RowsPerOutput;
        var localFirst = H(input.LocalFirst.Cpu + input.LocalFirst.Io);
        var localLast = H(input.LocalLast.Cpu + input.LocalLast.Io);

        var predicate = input.PredicateCost;
        var buildUnbound = input.RowGoal.BuildUnbound;
        var probeUnbound = input.RowGoal.ProbeUnbound;

        var initialFirst = H(localFirst + H(predicate + H(Initial(build, 0.0) + Initial(probe, rows))));
        var initialLast = H(H(predicate + H(Initial(probe, 0.0) + Initial(build, 0.0))) + localLast);
        var rewindFirst = H(H(localFirst + H(predicate + Rewind(build, 0.0))) + Rewind(probe, rows));
        var rewindLast = H(H(H(predicate + Rewind(build, 0.0)) + localLast) + Rewind(probe, 0.0));
        var reboundBuild = buildUnbound ? Rebind(build, 0.0) : Rewind(build, 0.0);
        var rebindFirst = H(H(localFirst + H(predicate + reboundBuild))
            + (probeUnbound ? Rebind(probe, rows) : Rewind(probe, rows)));
        var rebindLast = H(H(H(predicate + reboundBuild) + localLast)
            + (probeUnbound ? Rebind(probe, 0.0) : Rewind(probe, 0.0)));

        return OptCostLines.FromTotals(
            initialFirst,
            initialLast,
            rewindFirst,
            rewindLast,
            rebindFirst,
            rebindLast,
            Math.Max(1.0, input.OutputCard),
            input.LocalLast);
    }

    private static double Initial(OperatorCost child, double rows) => child.Lines?.InitialAtGoal(rows) ?? child.SubtreeCost;

    private static double Rewind(OperatorCost child, double rows) => child.Lines?.RewindAtGoal(rows) ?? child.SubtreeCost;

    private static double Rebind(OperatorCost child, double rows) => child.Lines?.RebindAtGoal(rows) ?? child.SubtreeCost;

    private static double H(double value) => CorrelatedExecutionModel.Handle(value);
}
