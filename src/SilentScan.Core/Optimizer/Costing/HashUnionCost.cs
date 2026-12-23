namespace SilentScan.Core.Optimizer.Costing;

public sealed record HashUnionLocalInput(
    double BuildRows,
    double ProbeRows,
    double OutputRows,
    double BuildDistinct,
    double RecordWidth,
    int Columns,
    bool FastHash);

public static class HashUnionCost
{
    public static CpuIo Local(HashUnionLocalInput input, CostModelContext context)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(context);

        var dop = (double)Math.Max(1, context.EffectiveDop);
        var build = input.BuildRows;
        var output = input.OutputRows;
        var probe = Math.Max(1.0, input.ProbeRows);
        var width = input.RecordWidth;
        var memory = context.AvailableMemoryBytes;
        var distinct = Math.Max(1.0, Math.Min(input.BuildDistinct, build));
        var buckets = OperatorCostModel.HashBucketCount(memory, width, HashBucketCardKind.Distinct, build, distinct, context.HighEndMachine);
        var chain = Math.Max(1.0, Handle(distinct / buckets / dop));
        var half = Math.Max(1.0, (chain + 1.0) / 2.0);

        var keyBytes = CostConstants.HashRowHeaderBytes + CostConstants.HashFixedRowBytes;
        var widthSteps = width - keyBytes > 4.0 ? Math.Ceiling((width - 4.0 - keyBytes) / 4.0) : 0.0;
        var extraKeys = input.Columns > 1 ? input.Columns - 1.0 : 0.0;

        var walk = Math.Max(0.0, Handle(buckets * chain * Math.Max(0.0, chain - 1.0) / 2.0));
        var buildDuplicates = Math.Max(1.0, Handle((build - distinct) / dop)) * half;
        var newRows = output - distinct;
        var added = chain * Math.Max(1.0, Handle(newRows / dop));
        var matched = Math.Max(1.0, Handle((probe - newRows) / dop)) * half;
        var comparisons = Handle(Handle(Handle(walk + buildDuplicates) + added) + matched);

        var perThread = distinct / dop;
        var buildCpu = Handle(
            (perThread * CostConstants.HashBuildBaseCpuPerRow)
            + (perThread * CostConstants.HashExtraKeyColCpu * extraKeys)
            + (perThread * CostConstants.HashExtraWidthCpu * widthSteps));
        var probeCpu = Handle((probe + build) / dop * CostConstants.HashProbeCpuPerRow);
        var matchCpu = Handle(comparisons * CostConstants.HashMatchCpuPerRow);
        var outputCpu = Handle(output * CostConstants.HashOutputCpuPerRow);
        var cpu = Handle(Handle(Handle(buildCpu + probeCpu) + matchCpu) + outputCpu);
        if (!input.FastHash)
        {
            cpu = Handle(cpu * CostConstants.HashSlowKeyCpuFactor);
        }

        return new CpuIo(Handle(cpu + CostConstants.HashStartupCpu), Spill(build, probe, output, width, dop, memory));
    }

    public static OperatorCost Combine(
        IReadOnlyList<OperatorCost> inputs,
        CpuIo local,
        double outputRows,
        bool hasUnboundParameters,
        double memoryGrantKb)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        var total = local.Cpu + local.Io;
        var subtree = inputs.Sum(static input => input.SubtreeCost) + total;
        var io = inputs.Sum(static input => input.EffectiveSubtreeIoCost) + local.Io;
        var lines = inputs.Select(static input => input.Lines).OfType<OptCostLines>().ToList();
        OptCostLines? combined = null;
        if (lines.Count == inputs.Count)
        {
            var search = CombineLines(lines, total, outputRows, hasUnboundParameters, local);
            var shown = CombineLines(lines.Select(static line => line.Displayed()).ToList(), total, outputRows, hasUnboundParameters, local);
            combined = search with { DisplayedLines = shown };
        }

        return new OperatorCost(
            local.Io,
            local.Cpu,
            subtree,
            memoryGrantKb,
            inputs.Sum(static input => input.SpillIoCost) + local.Io,
            0.0,
            io,
            combined);
    }

    private static OptCostLines CombineLines(
        List<OptCostLines> inputs,
        double local,
        double outputRows,
        bool hasUnboundParameters,
        CpuIo initialLastRow)
    {
        var last = inputs[^1];
        var earlier = inputs.Take(inputs.Count - 1).ToList();

        var initialFirst = local + earlier.Sum(static input => input.InitialAtGoal(0.0)) + last.InitialAtGoal(1.0);
        var initialLast = local + inputs.Sum(static input => input.InitialAtGoal(0.0));
        var rewindFirst = local + last.RewindAtGoal(1.0);
        var rewindLast = local + inputs.Sum(static input => input.RewindAtGoal(0.0));
        var rebindFirst = hasUnboundParameters
            ? local + earlier.Sum(static input => input.RebindAtGoal(0.0)) + last.RebindAtGoal(1.0)
            : rewindFirst;
        var rebindLast = hasUnboundParameters ? local + inputs.Sum(static input => input.RebindAtGoal(0.0)) : rewindLast;

        return OptCostLines.FromTotals(
            initialFirst,
            initialLast,
            rewindFirst,
            rewindLast,
            rebindFirst,
            rebindLast,
            Math.Max(1.0, outputRows),
            initialLastRow);
    }

    private static double Spill(double build, double probe, double output, double width, double dop, double memory)
    {
        var bytes = Handle(output * width / dop);
        if (memory > bytes)
        {
            return 0.0;
        }

        var fanOut = OperatorCostModel.HashSpillFanOut(memory);
        var levels = Math.Ceiling(Handle(Handle(Math.Log(Handle(bytes / memory))) / Handle(Math.Log(fanOut))));
        if (!(levels > 0.0))
        {
            return 0.0;
        }

        var share = levels > 1.0 ? levels : Handle((bytes - memory) / bytes);
        var buildPages = Handle(share * build * width / dop / CostConstants.PageSizeBytes);
        var probePages = Handle(share * probe * width / dop / CostConstants.PageSizeBytes);
        return Handle((CostConstants.HashSpillIoPerPage * buildPages) + (CostConstants.HashSpillIoPerPage * probePages));
    }

    private static double Handle(double value) => CorrelatedExecutionModel.Handle(value);
}
