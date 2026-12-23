namespace SilentScan.Core.Optimizer.Costing;

public readonly record struct MergeFrequentValue(double OutputRows, double LeftRows, double RightRows);

public sealed record MergeJoinLocalInput
{
    public required int EngineJoinType { get; init; }

    public required bool ManyToMany { get; init; }

    public required int KeyColumnCount { get; init; }

    public required double LeftCard { get; init; }

    public required double RightCard { get; init; }

    public required double OutputCard { get; init; }

    public required double LeftDistinct { get; init; }

    public required double RightDistinct { get; init; }

    public required int RightRowBytes { get; init; }

    public required int CompatibilityLevel { get; init; }

    public required int Dop { get; init; }

    public double RowGoal { get; init; }

    public bool HasResidual { get; init; }

    public JoinWithoutResidualEstimate? WithoutResidual { get; init; }

    public bool PredicateSupportedByExtendedIndex { get; init; }

    public IReadOnlyList<MergeFrequentValue>? FrequentValues { get; init; }
}

public readonly record struct MergeJoinLocal(CpuIo First, CpuIo Last, double LeftRowsPerOutput, double RightRowsPerOutput);

public readonly record struct MergeJoinChild(OptCostLines? Lines, double SubtreeCost, bool HasUnboundParameters);

public sealed record MergeJoinCombineInput
{
    public required MergeJoinLocalInput Local { get; init; }

    public required MergeJoinChild Left { get; init; }

    public required MergeJoinChild Right { get; init; }

    public double ScalarSubtreeCost { get; init; }

    public double CpuWeight { get; init; } = 1.0;

    public double IoWeight { get; init; } = 1.0;
}

public readonly record struct MergeJoinCombined(MergeJoinLocal Local, OptCostLines Lines);

public static class MergeJoinCostModel
{
    private const int InnerType = 1;

    private const int LeftSemiType = 2;

    private const int RightSemiType = 3;

    private const int RightAntiType = 5;

    private const int LeftOuterType = 6;

    private const int RightOuterType = 7;

    private const int FullOuterType = 8;

    private const int FlagGatedCompatibilityLevel = 170;

    private const double Card1 = 1.0;

    private const double NoCard = -1.0;

    private const double ResidualCpuPerRow = 1.0 / 1_000_000.0;

    private const double ExtendedPredicateFactor = 10000.0;

    private const double RightOuterFactor = (1.0 / 1000.0) + 1.0;

    private struct Counters
    {
        public double Io;
        public double Rows;
        public double Writes;
        public double Reads;
    }

    private readonly record struct Side(
        double Left,
        double Right,
        double Output,
        double LeftDup,
        double RightDup,
        double LeftGroups,
        double RightGroups);

    private readonly record struct Shape(int JoinType, bool NoKeyFullOuter, double MatchedCard, int RightRowBytes, int CompatibilityLevel);

    private readonly record struct Cards(double Left, double Right, double Output, double LeftDistinct, double RightDistinct);

    public static MergeJoinLocal LocalCost(MergeJoinLocalInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var joinType = input.EngineJoinType;
        var noKeyFullOuter = input.KeyColumnCount == 0 && joinType == FullOuterType;
        var leftRowsPerOutput = RowGoalModel.CalculateChildsRowGoal(input.LeftCard, input.OutputCard, input.RowGoal).RowsPerOutput;
        var rightRowsPerOutput = RowGoalModel.CalculateChildsRowGoal(input.RightCard, input.OutputCard, input.RowGoal).RowsPerOutput;

        var cards = new Cards(
            AtLeastOne(input.LeftCard),
            AtLeastOne(input.RightCard),
            AtLeastOne(input.OutputCard),
            AtLeastOne(Math.Min(input.LeftDistinct, input.LeftCard)),
            AtLeastOne(Math.Min(input.RightDistinct, input.RightCard)));

        var frequent = input.KeyColumnCount == 1 ? input.FrequentValues : null;
        var frequentCount = 0;
        var frequentLeft = 0.0;
        var frequentRight = 0.0;
        var frequentOutput = 0.0;
        foreach (var value in frequent ?? [])
        {
            if (0.0 >= value.LeftRows || 0.0 >= value.RightRows)
            {
                continue;
            }

            frequentCount++;
            frequentLeft = Handle(frequentLeft + value.LeftRows);
            frequentRight = Handle(frequentRight + value.RightRows);
            frequentOutput = Handle(frequentOutput + value.OutputRows);
        }

        var restLeft = Positive(Handle(cards.Left - Math.Min(frequentLeft, cards.Left)));
        var restRight = Positive(Handle(cards.Right - Math.Min(frequentRight, cards.Right)));
        var restOutput = Positive(Handle(cards.Output - Math.Min(frequentOutput, cards.Output)));
        var restLeftDistinct = AtLeastOne(Handle(cards.LeftDistinct - frequentCount));
        var restRightDistinct = AtLeastOne(Handle(cards.RightDistinct - frequentCount));

        double matched;
        Side remainder;
        if (noKeyFullOuter)
        {
            matched = cards.Left <= Card1
                ? cards.Right
                : cards.Right <= Card1 ? cards.Left : Handle(cards.Left * cards.Right);
            remainder = new Side(restLeft, restRight, restOutput, Card1, Card1, cards.Left, cards.Right);
        }
        else
        {
            matched = MatchedCard(input);
            var rightDup = AtLeastOne(Handle(restRight / restRightDistinct));
            var leftDup = AtLeastOne(Handle(restLeft / restLeftDistinct));
            remainder = new Side(
                restLeft,
                restRight,
                restOutput,
                leftDup,
                rightDup,
                AtLeastOne(Handle(restLeft / leftDup)),
                AtLeastOne(Handle(restRight / rightDup)));
        }

        var shape = new Shape(joinType, noKeyFullOuter, matched, input.RightRowBytes, input.CompatibilityLevel);
        var counters = FrequentThread(frequent, shape, cards.Output, input.Dop);
        var perThread = input.Dop == 1
            ? remainder
            : remainder with { LeftGroups = AtLeastOne(Handle(remainder.LeftGroups / input.Dop)) };
        AddPerRow(ref counters, perThread, shape, frequentValue: false);

        var (first, last) = Total(input, counters, remainder.RightDup, matched, cards.Output, leftRowsPerOutput, rightRowsPerOutput);
        return new MergeJoinLocal(Divide(first, input.Dop), Divide(last, input.Dop), leftRowsPerOutput, rightRowsPerOutput);
    }

    public static MergeJoinCombined Combine(MergeJoinCombineInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var info = input.Local;
        var local = LocalCost(info);
        var localFirst = Weigh(local.First, input);
        var localLast = Weigh(local.Last, input);

        var residual = 0.0;
        if (info.EngineJoinType == RightSemiType)
        {
            residual = input.ScalarSubtreeCost;
            if (info.PredicateSupportedByExtendedIndex)
            {
                residual = Handle(residual + ExtendedPredicateFactor);
            }

            residual = Handle(residual * ResidualCpuPerRow);
        }

        var left = input.Left;
        var right = input.Right;
        var leftRows = local.LeftRowsPerOutput;
        var rightRows = local.RightRowsPerOutput;

        var initialFirst = Add(Add(Add(residual, localFirst), Initial(left, leftRows)), Initial(right, rightRows));
        var initialLast = Add(Add(Add(localLast, residual), InitialAll(left)), InitialAll(right));
        var rewindFirst = Add(Add(Add(residual, localFirst), Rewind(left, leftRows)), Rewind(right, rightRows));
        var rewindLast = Add(Add(Add(localLast, residual), RewindAll(left)), RewindAll(right));
        var rebindFirst = Add(
            Add(Add(residual, left.HasUnboundParameters ? Rebind(left, leftRows) : Rewind(left, leftRows)), localFirst),
            right.HasUnboundParameters ? Rebind(right, rightRows) : Rewind(right, rightRows));
        var rebindLast = Add(
            Add(Add(residual, left.HasUnboundParameters ? RebindAll(left) : RewindAll(left)), localLast),
            right.HasUnboundParameters ? RebindAll(right) : RewindAll(right));

        var lines = OptCostLines.FromTotals(
            initialFirst,
            initialLast,
            rewindFirst,
            rewindLast,
            rebindFirst,
            rebindLast,
            AtLeastOne(info.OutputCard),
            local.Last);
        return new MergeJoinCombined(local, lines);
    }

    private static double MatchedCard(MergeJoinLocalInput input)
    {
        if (input.HasResidual && input.WithoutResidual is null)
        {
            throw new NotSupportedException("A merge join with a residual predicate needs the join estimate without that predicate.");
        }

        return RowGoalModel.CalcCardWithoutResidualPredicate(
            input.EngineJoinType,
            NoCard,
            input.OutputCard,
            null,
            input.HasResidual ? input.WithoutResidual : null).A;
    }

    private static Counters FrequentThread(IReadOnlyList<MergeFrequentValue>? frequent, Shape shape, double outputCard, int dop)
    {
        if (frequent is null || frequent.Count == 0)
        {
            return default;
        }

        var threads = new Counters[dop];
        var next = 0;
        foreach (var value in frequent)
        {
            if (value.LeftRows == 0.0 || value.RightRows == 0.0)
            {
                continue;
            }

            var leftRows = AtLeastOne(value.LeftRows);
            var rightRows = AtLeastOne(value.RightRows);
            var side = new Side(leftRows, rightRows, AtLeastOne(value.OutputRows), leftRows, rightRows, Card1, Card1);
            AddPerRow(ref threads[next], side, shape, frequentValue: true);
            next = next + 1 == dop ? 0 : next + 1;
        }

        var largest = 0;
        var largestTotal = 0.0;
        for (var i = 0; i < dop; i++)
        {
            var total = TotalCost(threads[i], outputCard);
            if (total > largestTotal)
            {
                largest = i;
                largestTotal = total;
            }
        }

        return threads[largest];
    }

    private static double TotalCost(Counters counters, double outputCard)
    {
        var total = Handle(counters.Io + Handle(counters.Rows * CostConstants.MergeCpuPerRow));
        total = Handle(total + Handle(counters.Reads * CostConstants.MergeWorktableReadCpuPerRow));
        total = Handle(total + Handle((CostConstants.MergeOutputCpuPerRow - CostConstants.MergeCpuPerRow) * outputCard));
        return Handle(total + Handle(counters.Writes * CostConstants.MergeWorktableWriteCpuPerRow));
    }

    private static void AddPerRow(ref Counters counters, Side side, Shape shape, bool frequentValue)
    {
        double rows;
        double writes;
        double groups;
        if (shape.NoKeyFullOuter)
        {
            rows = Handle(AtLeastOne(side.Left) * AtLeastOne(side.Right));
            writes = side.Right;
            groups = side.Left;
        }
        else
        {
            var duplicates = Handle(side.LeftDup * side.RightDup);
            var fewestGroups = Math.Min(side.LeftGroups, side.RightGroups);
            var numerator = shape.JoinType is LeftOuterType or RightOuterType or FullOuterType ? shape.MatchedCard : side.Output;
            groups = MatchedGroups(numerator, duplicates, fewestGroups);

            (rows, writes) = shape.JoinType switch
            {
                InnerType or LeftOuterType or RightOuterType or FullOuterType => SharedRows(side, groups, duplicates, frequentValue),
                >= LeftSemiType and <= RightAntiType => SemiRows(side, groups, duplicates),
                _ => (0.0, 0.0),
            };
        }

        counters.Rows = Handle(counters.Rows + rows);
        counters.Writes = Handle(writes + counters.Writes);
        AddWorktable(ref counters, side, shape, groups);
    }

    private static double MatchedGroups(double rows, double duplicates, double fewestGroups) =>
        AtLeastOne(Math.Min(Handle(Math.Ceiling(Handle(rows / duplicates))), fewestGroups));

    private static (double Rows, double Writes) SharedRows(Side side, double groups, double duplicates, bool frequentValue)
    {
        var writes = Handle(groups * side.RightDup);
        if (side.Left <= Card1 || side.Right <= Card1)
        {
            return (Math.Min(Math.Max(side.Left, side.Right), 2.0), writes);
        }

        var unmatchedLeft = Math.Max(0.0, Handle(side.Left - Handle(groups * side.LeftDup)));
        var unmatchedRight = Math.Max(0.0, Handle(side.Right - Handle(groups * side.RightDup)));
        var pairs = Math.Min(duplicates, side.Output);
        var matched = Handle(Handle(Handle(groups * pairs) + unmatchedLeft) + unmatchedRight);
        var sum = Math.Max(Handle(side.Right + side.Left), matched);
        var product = Handle(side.Right * side.Left);
        return (frequentValue ? Math.Max(product, sum) : Math.Min(product, sum), writes);
    }

    private static (double Rows, double Writes) SemiRows(Side side, double groups, double duplicates)
    {
        var writes = Handle(groups * side.RightDup);
        if (side.Left <= Card1 || side.Right <= Card1)
        {
            return (Math.Min(Math.Max(side.Left, side.Right), 2.0), writes);
        }

        var halfPairs = Handle(Handle(duplicates * groups) / 2.0);
        return (Math.Max(Handle(side.Left + side.Right), halfPairs), writes);
    }

    private static void AddWorktable(ref Counters counters, Side side, Shape shape, double groups)
    {
        if (shape.CompatibilityLevel >= FlagGatedCompatibilityLevel)
        {
            var repeated = Handle(Handle(side.RightDup - 1.0) * side.RightGroups);
            groups = Math.Max(0.0, Math.Min(groups, repeated));
        }

        var pages = Handle(Math.Ceiling(Handle(Handle(shape.RightRowBytes * side.RightDup) / CostConstants.PageSizeBytes)));
        var spill = 0.0;
        if (pages > CostConstants.MaxCachedPages)
        {
            var excess = Handle(pages - CostConstants.MaxCachedPages);
            var read = Handle(Handle(excess - 1.0) * CostConstants.SequentialReadIo);
            var perGroup = Handle(Handle(excess - 1.0) * CostConstants.SequentialWriteIo);
            perGroup = Handle(perGroup + CostConstants.RandomWriteIo);
            perGroup = Handle(perGroup + CostConstants.RandomReadIo);
            perGroup = Handle(perGroup + read);
            spill = Handle(perGroup * groups);
        }

        var io = Handle(Handle(groups * CostConstants.MergeWorktableBaseIoPerGroup) + spill);
        counters.Io = Handle(io + counters.Io);
        var duplicates = Handle(side.LeftDup * side.RightDup);
        var reads = Handle(Math.Min(duplicates, side.Output) * side.LeftGroups);
        counters.Reads = Handle(reads + counters.Reads);
    }

    private static (CpuIo First, CpuIo Last) Total(
        MergeJoinLocalInput input,
        Counters counters,
        double rightDup,
        double matched,
        double outputCard,
        double leftRowsPerOutput,
        double rightRowsPerOutput)
    {
        var firstRows = leftRowsPerOutput > Card1 && rightRowsPerOutput > Card1
            ? Handle(rightRowsPerOutput + leftRowsPerOutput)
            : Math.Max(leftRowsPerOutput, rightRowsPerOutput);
        firstRows = Math.Min(firstRows, counters.Rows);

        var outputRate = CostConstants.MergeOutputCpuPerRow - CostConstants.MergeCpuPerRow;
        var first = Handle(CostConstants.MergeCpuPerRow * firstRows);
        var last = Handle(counters.Rows * CostConstants.MergeCpuPerRow);
        first = Handle(first + Handle(outputRate * Positive(Handle(outputCard - Card1))));
        last = Handle(last + Handle(outputCard * outputRate));

        var io = 0.0;
        var writeCpu = 0.0;
        var firstWriteCpu = 0.0;
        var readCpu = 0.0;
        if (input.ManyToMany)
        {
            if (counters.Writes != 0.0)
            {
                firstWriteCpu = Handle(rightDup * CostConstants.MergeWorktableWriteCpuPerRow);
                writeCpu = Handle(counters.Writes * CostConstants.MergeWorktableWriteCpuPerRow);
            }

            if (input.EngineJoinType == RightOuterType)
            {
                first = Handle(RightOuterFactor * first);
                last = Handle(RightOuterFactor * last);
            }

            io = counters.Io;
            readCpu = Handle(counters.Reads * CostConstants.MergeWorktableReadCpuPerRow);
        }

        first = Math.Min(first, last);
        var firstReadCpu = readCpu != 0.0 ? Math.Min(CostConstants.MergeWorktableReadCpuPerRow, readCpu) : 0.0;

        if (input.HasResidual)
        {
            var residual = Handle(matched * ResidualCpuPerRow);
            if (input.PredicateSupportedByExtendedIndex)
            {
                residual = Handle(residual * ExtendedPredicateFactor);
            }

            last = Handle(last + residual);
        }

        first = Handle(first + CostConstants.MergeStartupCpu);
        var firstCpu = Handle(firstReadCpu + Handle(firstWriteCpu + first));
        last = Handle(last + CostConstants.MergeStartupCpu);
        var lastCpu = Handle(readCpu + Handle(writeCpu + last));
        return (new CpuIo(firstCpu, 0.0), new CpuIo(lastCpu, io));
    }

    private static CpuIo Divide(CpuIo value, int dop) =>
        dop == 1 ? value : new CpuIo(Handle(value.Cpu / dop), Handle(value.Io / dop));

    private static double Weigh(CpuIo value, MergeJoinCombineInput input)
    {
        var cpu = input.CpuWeight == 1.0 ? value.Cpu : Handle(input.CpuWeight * value.Cpu);
        var io = input.IoWeight == 1.0 ? value.Io : Handle(input.IoWeight * value.Io);
        return Handle(cpu + io);
    }

    private static double Initial(MergeJoinChild child, double rows) => child.Lines?.Initial(rows) ?? child.SubtreeCost;

    private static double InitialAll(MergeJoinChild child) => child.Lines?.InitialAtGoal(0.0) ?? child.SubtreeCost;

    private static double Rewind(MergeJoinChild child, double rows) => child.Lines?.Rewind(rows) ?? child.SubtreeCost;

    private static double RewindAll(MergeJoinChild child) => child.Lines?.RewindAtGoal(0.0) ?? child.SubtreeCost;

    private static double Rebind(MergeJoinChild child, double rows) => child.Lines?.Rebind(rows) ?? child.SubtreeCost;

    private static double RebindAll(MergeJoinChild child) => child.Lines?.RebindAtGoal(0.0) ?? child.SubtreeCost;

    private static double Add(double a, double b) => Handle(a + b);

    private static double AtLeastOne(double value) => Card1 > value ? Card1 : value;

    private static double Positive(double value) => value > 0.0 ? value : 0.0;

    private static double Handle(double value) => CorrelatedExecutionModel.Handle(value);
}
