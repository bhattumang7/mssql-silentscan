using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Costing;

public sealed record RangeAccessOptions(
    int Rebinds = 0,
    int Rewinds = 0,
    bool IsOrderedRebind = false);

public sealed record NestedLoopsOptions(
    double InnerRebindIoFactor = 1.0,
    double InnerRewindIoFactor = 0.0,
    bool IsCorrelated = false,
    double DistinctOuterKeys = 1.0,
    double ResidualPredicateCost = 0.0,
    double InnerRowsPerExecution = 1.0,
    double? TotalInnerIoOverride = null);

internal enum HashBucketCardKind
{
    None = 0,
    Distinct = 1,
    Rows = 2,
    DistinctAlternate = 3,
    One = 4,
}

public sealed record JoinChildInput(
    OperatorCost Cost,
    double Rows,
    int RowBytes = 32);

public readonly record struct FrequentValuePair(double BuildRows, double ProbeRows);

public sealed record HashJoinOptions(
    int HashKeyColumns = 1,
    JoinKind Kind = JoinKind.Inner,
    double? MemoryGrantOverrideKb = null,
    bool BatchMode = false,
    bool FastHash = true,
    bool BuildKeysDistinct = false,
    double? BuildDistinct = null,
    int? BuildDistributionCount = null,
    int? ProbeDistributionCount = null,
    double? BuildRecordWidth = null,
    double? ProbeRecordWidth = null,
    IReadOnlyList<FrequentValuePair>? FrequentValues = null,
    HashJoinRowGoal? RowGoal = null,
    bool SingleBitKey = false,
    double PredicateUnits = 0.0,
    JoinWithoutResidualEstimate? WithoutResidual = null,
    int? BitmapExponent = null);

public sealed record MergeJoinOptions(
    JoinKind Kind = JoinKind.Inner,
    bool IsManyToMany = false,
    double? LeftDistinct = null,
    double? RightDistinct = null,
    double RowGoal = 0.0,
    int KeyColumnCount = 1,
    bool HasResidual = false,
    JoinWithoutResidualEstimate? WithoutResidual = null,
    IReadOnlyList<MergeFrequentValue>? FrequentValues = null,
    double PredicateUnits = 0.0);

public sealed record SortOptions(
    bool IsTopNSort = false,
    long? TopN = null,
    double? MemoryGrantOverrideKb = null,
    bool BatchMode = false,
    bool ChildHasUnboundParameters = false,
    double? OutputRows = null);

public sealed record HashAggregateOptions(
    int GroupRowBytes = 32,
    int GroupKeyColumns = 1,
    bool HasAggregateExpressions = false,
    double? MemoryGrantOverrideKb = null,
    bool BatchMode = false,
    bool FastHash = true,
    double? GroupDistinct = null,
    double? RecordWidth = null,
    double? RecordKeyBytes = null,
    double RowGoal = 0.0,
    bool FlowDistinct = false,
    bool ChildHasUnboundParameters = false);

public sealed record ExchangeOptions(
    bool IsOrderPreserving = false,
    double HashKeyBytes = 0.0,
    int HashKeyColumns = 0,
    int CompatibilityLevel = 160,
    bool TraceFlag2301 = false);

public static class OperatorCostModel
{
    public static int EstimateAverageRowBytes(CatalogTable table, IReadOnlyList<string>? columnNames = null)
    {
        ArgumentNullException.ThrowIfNull(table);

        IEnumerable<CatalogColumn> columns = table.Columns;
        if (columnNames is { Count: > 0 })
        {
            var selected = columnNames
                .Select(name => table.FindColumn(name))
                .OfType<CatalogColumn>()
                .ToList();
            if (selected.Count > 0)
            {
                columns = selected;
            }
        }

        return RowBytesForTypes(columns.Select(col => (SqlType?)col.Type));
    }

    public static int RowBytesForTypes(IEnumerable<SqlType?> types) => RowBytes(types.Select(type => (type, (int?)null)));

    public static int RowBytes(IEnumerable<(SqlType? Type, int? AverageLength)> columns)
    {
        var count = 0;
        var bits = 0;
        var fixedBytes = 0;
        var variableCount = 0;
        var variableBytes = 0;
        foreach (var (type, averageLength) in columns)
        {
            count++;
            if (type is { Category: SqlTypeCategory.Bit })
            {
                bits++;
            }
            else if (type is { Category: SqlTypeCategory.VarChar or SqlTypeCategory.VarBinary or SqlTypeCategory.NVarChar })
            {
                variableCount++;
                variableBytes += EstimateVarBytes(type, averageLength);
            }
            else
            {
                fixedBytes += EstimateColumnBytes(type);
            }
        }

        var rowBytes = RecordHeaderBytes + fixedBytes + ((bits + 7) / 8) + NullBitmapPrefixBytes + ((count + 7) / 8);
        if (variableCount > 0)
        {
            rowBytes += VariableCountBytes + (variableCount * VariableOffsetBytes) + variableBytes;
        }

        return Math.Max(MinimumRecordBytes, rowBytes);
    }

    private const int RecordHeaderBytes = 4;
    private const int NullBitmapPrefixBytes = 2;
    private const int VariableCountBytes = 2;
    private const int VariableOffsetBytes = 2;
    private const int MinimumRecordBytes = 9;
    private const int LargeValueBytes = 32;

    private static int EstimateColumnBytes(SqlType? type)
    {
        if (type is null)
        {
            return 8;
        }

        return type.Category switch
        {
            SqlTypeCategory.Bit or SqlTypeCategory.TinyInt => 1,
            SqlTypeCategory.SmallInt => 2,
            SqlTypeCategory.Int or SqlTypeCategory.Real or SqlTypeCategory.SmallDateTime or SqlTypeCategory.SmallMoney => 4,
            SqlTypeCategory.Date => 3,
            SqlTypeCategory.BigInt or SqlTypeCategory.Float or SqlTypeCategory.DateTime or SqlTypeCategory.Money => 8,
            SqlTypeCategory.DateTime2 or SqlTypeCategory.Time => 8,
            SqlTypeCategory.DateTimeOffset => 10,
            SqlTypeCategory.UniqueIdentifier => 16,
            SqlTypeCategory.Decimal => DecimalStorageLength.OfPrecision(type.Precision ?? 18),
            SqlTypeCategory.Char or SqlTypeCategory.Binary => Math.Max(1, type.Length ?? 10),
            SqlTypeCategory.NChar => Math.Max(2, (type.Length ?? 10) * 2),
            _ => 16,
        };
    }

    private static int EstimateVarBytes(SqlType type, int? averageLength)
    {
        var multiplier = type.Category == SqlTypeCategory.NVarChar ? 2 : 1;
        if (type.IsMax || type.Length is null or <= 0)
        {
            return LargeValueBytes * multiplier;
        }

        return averageLength is > 0 ? averageLength.Value : type.Length.Value * multiplier / 2;
    }

    public static double ComputePhysicalIOs(
        double totalExecutions,
        double distinctExecutions,
        double totalPages,
        double pagesPerExec,
        bool isOrdered)
    {
        if (totalExecutions <= 0.0 || distinctExecutions <= 0.0 || pagesPerExec <= 0.0)
        {
            return 0.0;
        }

        var safePages = Math.Max(1.0, totalPages);
        var clampedPerExec = Math.Min(safePages, pagesPerExec);
        var distinctBound = Math.Min(distinctExecutions, totalExecutions);

        if (isOrdered || clampedPerExec >= safePages)
        {
            var hitRatio = 1.0 - Math.Pow(1.0 - (1.0 / safePages), distinctBound);
            return Math.Min(totalExecutions, Math.Max(1.0, safePages * hitRatio));
        }

        var pMiss = 1.0 - (clampedPerExec / safePages);
        if (pMiss <= 0.0)
        {
            return Math.Min(totalExecutions, safePages);
        }

        var thresholdExecs = Math.Log(pMiss) / Math.Log(1.0 - (1.0 / safePages));
        if (distinctBound <= thresholdExecs)
        {
            var expected = safePages * (1.0 - Math.Pow(1.0 - (1.0 / safePages), distinctBound));
            return Math.Min(totalExecutions, Math.Max(1.0, expected));
        }

        var execsToFill = distinctBound > 1.0 && thresholdExecs < distinctBound
            ? Math.Max(thresholdExecs, Math.Log(1.0 - (thresholdExecs / distinctBound)) / Math.Log(1.0 - (1.0 / distinctBound)))
            : thresholdExecs;
        var tail = Math.Max(0.0, totalExecutions - execsToFill) * pMiss;
        var baseIOs = safePages * (1.0 - Math.Pow(1.0 - (1.0 / safePages), thresholdExecs));
        return Math.Min(totalExecutions, Math.Max(1.0, baseIOs + tail));
    }

    public static (double RebindIoFactor, double RewindIoFactor) ComputeCorrelatedIoFactors(
        double outerRows,
        double distinctOuterKeys,
        double weightedPages,
        bool isOrdered,
        double cachedPages = 1280.0)
    {
        var safeOuter = Math.Max(1.0, outerRows);
        var distinct = Math.Clamp(distinctOuterKeys, 1.0, safeOuter);
        var totalPhysIos = ComputePhysicalIOs(safeOuter, distinct, Math.Max(1.0, weightedPages), Math.Max(1.0, cachedPages), isOrdered);
        var extraIos = Math.Max(0.0, totalPhysIos - 1.0);
        var rebinds = Math.Max(0.0, distinct - 1.0);
        var rewinds = Math.Max(0.0, safeOuter - distinct);

        if (rebinds <= 0.0)
        {
            var rewindOnly = rewinds > 0.0 ? Math.Clamp(extraIos / rewinds, 0.0, 1.0) : 0.0;
            return (0.0, rewindOnly);
        }

        var rebindExtra = Math.Min(rebinds, extraIos);
        var rebindFactor = Math.Clamp(rebindExtra / rebinds, 0.0, 1.0);
        var rewindExtra = Math.Max(0.0, extraIos - rebindExtra);
        var rewindFactor = rewinds > 0.0 ? Math.Clamp(rewindExtra / rewinds, 0.0, 1.0) : 0.0;
        return (rebindFactor, rewindFactor);
    }

    public static OperatorCost CostRangeScanOrSeek(
        double rowsRead,
        double totalTableRows,
        double totalPages,
        bool isSeek,
        CostModelContext ctx,
        RangeAccessOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var opts = options ?? new RangeAccessOptions();
        var safeRows = Math.Max(1.0, rowsRead);
        var safeTotalRows = Math.Max(1.0, totalTableRows);
        var safeTotalPages = Math.Max(1.0, totalPages);
        var dop = Math.Max(1, ctx.EffectiveDop);

        var pagesTouched = isSeek
            ? Math.Max(1.0, Math.Ceiling(safeTotalPages * Math.Clamp(safeRows / safeTotalRows, 0.0, 1.0)))
            : safeTotalPages;

        var singleCpu = (CostConstants.RangeCpuStartup + safeRows * CostConstants.RangeCpuPerRow) / dop;
        var seqPages = Math.Max(0.0, pagesTouched - 1.0);
        var singleIo = CostConstants.RandomReadIo + seqPages * CostConstants.SequentialReadIo;

        var totalCpu = singleCpu * (1.0 + opts.Rebinds + opts.Rewinds);
        var totalIo = singleIo;

        if (opts.Rebinds > 0)
        {
            var totalExecs = 1.0 + opts.Rebinds;
            var effectiveTableSlots = Math.Max(1.0, safeTotalPages / pagesTouched);
            var effectiveCacheSlots = Math.Max(1.0, ctx.EstimatedPagesCached / pagesTouched);
            var physIOs = ComputePhysicalIOs(totalExecs, totalExecs, effectiveTableSlots, effectiveCacheSlots, opts.IsOrderedRebind);
            totalIo = singleIo * Math.Max(1.0, physIOs);
        }

        if (opts.Rewinds > 0 && pagesTouched >= ctx.EstimatedPagesCached)
        {
            var rewindSeqPages = Math.Max(0.0, seqPages - ctx.EstimatedPagesCached);
            var rewindIo = CostConstants.RandomReadIo + rewindSeqPages * CostConstants.SequentialReadIo;
            totalIo += opts.Rewinds * rewindIo;
        }

        return new OperatorCost(totalIo, totalCpu, totalIo + totalCpu);
    }

    public static OperatorCost CostKeyOrRidLookup(
        double outerRows,
        double totalTablePages,
        bool isOrdered,
        CostModelContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var safeOuter = Math.Max(1.0, outerRows);
        var dop = Math.Max(1, ctx.EffectiveDop);
        var singleCpu = (CostConstants.RangeCpuStartup + CostConstants.RangeCpuPerRow) / dop;
        var totalCpu = safeOuter * singleCpu;
        var physIOs = ComputePhysicalIOs(safeOuter, safeOuter, Math.Max(1.0, totalTablePages), ctx.EstimatedPagesCached, isOrdered);
        var totalIo = physIOs * CostConstants.RandomReadIo;

        return new OperatorCost(totalIo, totalCpu, totalIo + totalCpu);
    }

    public static OperatorCost CostNestedLoopsJoin(
        JoinChildInput outer,
        OperatorCost innerSingleExecutionCost,
        CostModelContext ctx,
        NestedLoopsOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(outer);
        ArgumentNullException.ThrowIfNull(innerSingleExecutionCost);
        ArgumentNullException.ThrowIfNull(ctx);

        var opts = options ?? new NestedLoopsOptions();
        var safeOuter = Math.Max(1.0, outer.Rows);
        var innerRowsPerExec = Math.Max(1.0, opts.InnerRowsPerExecution);
        var dop = Math.Max(1, ctx.EffectiveDop);
        var localCpu = (safeOuter * innerRowsPerExec * CostConstants.NestedLoopsCpuPerOuterRow) / dop;
        if (opts.ResidualPredicateCost > 0.0)
        {
            localCpu += (opts.ResidualPredicateCost * CostConstants.PredicateExprCpuPerUnit * safeOuter * innerRowsPerExec) / dop;
        }

        double rebinds;
        double rewinds;
        if (!opts.IsCorrelated)
        {
            rebinds = 0.0;
            rewinds = Math.Max(0.0, safeOuter - 1.0);
        }
        else
        {
            var distinct = Math.Clamp(opts.DistinctOuterKeys, 1.0, safeOuter);
            rebinds = Math.Max(0.0, distinct - 1.0);
            rewinds = Math.Max(0.0, safeOuter - distinct);
        }

        var innerSingleIo = innerSingleExecutionCost.EffectiveSubtreeIoCost;
        var innerSingleCpu = innerSingleExecutionCost.EffectiveSubtreeCpuCost;
        var innerCpu = innerSingleCpu * safeOuter;
        var innerIo = opts.TotalInnerIoOverride ?? (innerSingleIo
            + rebinds * innerSingleIo * Math.Clamp(opts.InnerRebindIoFactor, 0.0, 1.0)
            + rewinds * innerSingleIo * Math.Clamp(opts.InnerRewindIoFactor, 0.0, 1.0));

        var subtree = outer.Cost.SubtreeCost + localCpu + innerCpu + innerIo;
        var subtreeIo = outer.Cost.EffectiveSubtreeIoCost + innerIo;
        var memGrant = outer.Cost.MemoryGrantKb + innerSingleExecutionCost.MemoryGrantKb;
        return new OperatorCost(0.0, localCpu, subtree, memGrant, outer.Cost.SpillIoCost + innerSingleExecutionCost.SpillIoCost, 0.0, subtreeIo);
    }

    public static OperatorCost CostHashJoin(
        JoinChildInput build,
        JoinChildInput probe,
        double outputRows,
        CostModelContext ctx,
        HashJoinOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(ctx);

        var opts = options ?? new HashJoinOptions();
        var buildRows = build.Rows;
        var probeRows = probe.Rows;
        var dop = Math.Max(1, ctx.EffectiveDop);
        var buildDop = Math.Max(1, Math.Min(dop, opts.BuildDistributionCount ?? dop));
        var probeDop = Math.Max(1, Math.Min(dop, opts.ProbeDistributionCount ?? dop));

        var buildWidth = opts.BuildRecordWidth ?? build.RowBytes + CostConstants.HashRowHeaderBytes;
        var probeWidth = opts.ProbeRecordWidth ?? probe.RowBytes + CostConstants.HashRowHeaderBytes;
        var keyBytes = CostConstants.HashRowHeaderBytes + CostConstants.HashFixedRowBytes;

        var widthSteps = 0.0;
        if (buildWidth - keyBytes > 4.0)
        {
            widthSteps = Math.Ceiling(Saturate(Saturate(Saturate(buildWidth - 4.0) - keyBytes) / 4.0));
        }

        var extraKeys = opts.HashKeyColumns > 1 ? opts.HashKeyColumns - 1.0 : 0.0;

        var effectiveGrantKb = opts.MemoryGrantOverrideKb ?? (ctx.AvailableMemoryBytes / 1024.0);
        var memoryBytes = effectiveGrantKb * 1024.0;

        var distinct = Math.Max(1.0, Math.Min(opts.BuildDistinct ?? buildRows, buildRows));
        var buckets = HashBucketCount(memoryBytes, buildWidth, HashBucketCardKind.Rows, buildRows, distinct, ctx.HighEndMachine);
        var chain = Saturate(buildRows / buckets);
        if (opts.BuildKeysDistinct)
        {
            chain /= 2.0;
        }

        chain = Saturate(Saturate(chain) / buildDop);
        if (chain < 1.0 || opts.BatchMode)
        {
            chain = 1.0;
        }

        var matchRows = Math.Max(0.0, outputRows);
        if (opts.WithoutResidual is not null)
        {
            var cards = RowGoalModel.CalcCardWithoutResidualPredicate(
                RowGoalModel.EngineJoinType(opts.Kind), matchRows, matchRows, opts.BitmapExponent, opts.WithoutResidual);
            matchRows = Math.Max(matchRows, Saturate(Saturate(cards.B + cards.A) + cards.C));
        }

        double rawCpu;
        double firstBuild;
        double firstProbeAndMatch;
        double firstFrequentBuild = 0.0;
        double firstFrequentProbe = 0.0;
        double firstFrequentMatch = 0.0;
        var neededCard = Math.Max(matchRows, opts.RowGoal?.NeededCard ?? matchRows);
        var firstShare = 1.0 / Math.Max(1.0, Math.Min(probeRows, neededCard));
        if (opts.HashKeyColumns == 1 && !opts.BatchMode && opts.FrequentValues is { Count: > 0 } frequentPairs)
        {
            double totalFreqBuild = 0.0;
            double totalFreqProbe = 0.0;
            var threadFreqCpu = new double[buildDop];
            var threadFreqParts = new HashRowCpu[buildDop];
            var threadIdx = 0;
            foreach (var pair in frequentPairs)
            {
                var bFreq = Math.Max(0.0, pair.BuildRows);
                var pFreq = Math.Max(0.0, pair.ProbeRows);
                var mFreq = bFreq * pFreq;
                totalFreqBuild += bFreq;
                totalFreqProbe += pFreq;
                var pairParts = HashPerRowCpu(bFreq, pFreq, mFreq, 0.0, widthSteps, extraKeys, opts.Kind);
                var held = threadFreqParts[threadIdx];
                var heldProbe = opts.SingleBitKey ? held.Probe / 2.0 : held.Probe;
                threadFreqCpu[threadIdx] = Saturate(threadFreqCpu[threadIdx] - (held.Probe - heldProbe) + pairParts.Total);
                threadFreqParts[threadIdx] = new HashRowCpu(Saturate(held.Build + pairParts.Build), Saturate(heldProbe + pairParts.Probe), Saturate(held.Match + pairParts.Match));
                threadIdx = threadIdx + 1 == buildDop ? 0 : threadIdx + 1;
            }

            totalFreqBuild = Math.Min(buildRows, totalFreqBuild);
            totalFreqProbe = Math.Min(probeRows, totalFreqProbe);
            var nonFreqBuild = Math.Max(0.0, buildRows - totalFreqBuild);
            var nonFreqProbe = Math.Max(0.0, probeRows - totalFreqProbe);
            var nonFreqChain = Saturate(nonFreqBuild / buckets);
            if (opts.BuildKeysDistinct)
            {
                nonFreqChain /= 2.0;
            }

            nonFreqChain = Math.Max(1.0, Saturate(nonFreqChain / buildDop));
            var matchFloor = Saturate(nonFreqChain * Saturate(probeRows / probeDop));
            var nonFreqCpu = HashPerRowCpu(
                Saturate(nonFreqBuild / buildDop),
                Saturate(nonFreqProbe / probeDop),
                Math.Max(Saturate(matchRows / dop), matchFloor),
                nonFreqChain,
                widthSteps,
                extraKeys,
                opts.Kind);
            var maxFreqCpu = threadFreqCpu.Max();
            var maxFreqParts = threadFreqParts[Array.IndexOf(threadFreqCpu, maxFreqCpu)];
            var outputCpu = Saturate(matchRows * CostConstants.HashOutputCpuPerRow);
            rawCpu = Saturate(Saturate(nonFreqCpu.Total + maxFreqCpu) + outputCpu);
            firstBuild = nonFreqCpu.Build;
            firstProbeAndMatch = Saturate(Saturate(firstShare * nonFreqCpu.Probe) + Saturate(firstShare * nonFreqCpu.Match));
            firstFrequentBuild = maxFreqParts.Build;
            firstFrequentProbe = maxFreqParts.Probe;
            firstFrequentMatch = maxFreqParts.Match;
        }
        else
        {
            var probeRowsPerThread = Saturate(probeRows / probeDop);
            var matchPerThread = Saturate(matchRows / dop);
            var chainMatch = Saturate(chain * probeRowsPerThread);
            if (matchPerThread <= chainMatch)
            {
                matchPerThread = chainMatch;
            }

            var buildRowsPerThread = Saturate((buildRows > 0.0 ? buildRows : 0.0) / buildDop);
            var probeCpuRows = Saturate((probeRows > 0.0 ? probeRows : 0.0) / probeDop);

            var perRowCpu = HashPerRowCpu(buildRowsPerThread, probeCpuRows, matchPerThread, chain, widthSteps, extraKeys, opts.Kind);
            var outputCpu = Saturate(matchRows * CostConstants.HashOutputCpuPerRow);
            rawCpu = Saturate(perRowCpu.Total + outputCpu);
            firstBuild = perRowCpu.Build;
            firstProbeAndMatch = Saturate(Saturate(firstShare * perRowCpu.Probe) + Saturate(firstShare * perRowCpu.Match));
        }

        var firstCpu = Saturate(Saturate(firstBuild + firstProbeAndMatch) + firstFrequentBuild);
        firstCpu = Saturate(firstCpu + Saturate(firstShare * firstFrequentProbe));
        firstCpu = Saturate(firstCpu + Saturate(firstShare * firstFrequentMatch));
        firstCpu = Saturate(firstCpu + CostConstants.HashOutputCpuPerRow);
        if (firstCpu > rawCpu)
        {
            firstCpu = rawCpu;
        }

        if (!opts.FastHash && !opts.BatchMode)
        {
            rawCpu = Saturate(rawCpu * CostConstants.HashSlowKeyCpuFactor);
            firstCpu = Saturate(firstCpu * CostConstants.HashSlowKeyCpuFactor);
        }

        rawCpu = Saturate(rawCpu + CostConstants.HashStartupCpu);
        firstCpu = Saturate(firstCpu + CostConstants.HashStartupCpu);

        var spillIo = opts.BatchMode ? 0.0 : HashSpillIo(buildRows, probeRows, buildWidth, probeWidth, buildDop, probeDop, memoryBytes);
        var predicateCost = Saturate(opts.PredicateUnits * CostConstants.ScalarCpuPerUnit);

        var grant = MemoryGrantCalculator.EstimateHashGrant(Math.Max(1.0, buildRows), build.RowBytes, Math.Max(1.0, probeRows), probe.RowBytes, opts.BatchMode, isHashJoin: true, dop: dop);

        if (opts.BatchMode)
        {
            var speedup = dop > 1 ? CostConstants.BatchModeCpuSpeedup : CostConstants.BatchModeSerialCpuSpeedup;
            rawCpu /= speedup;
            firstCpu /= speedup;
        }

        var subtree = Saturate(Saturate(predicateCost + Saturate(probe.Cost.SubtreeCost + build.Cost.SubtreeCost)) + Saturate(rawCpu + spillIo));
        var subtreeIo = build.Cost.EffectiveSubtreeIoCost + probe.Cost.EffectiveSubtreeIoCost + spillIo;
        var totalGrant = grant.DesiredKb + Math.Max(build.Cost.MemoryGrantKb, probe.Cost.MemoryGrantKb);
        var totalSpill = build.Cost.SpillIoCost + probe.Cost.SpillIoCost + spillIo;
        if (opts.RowGoal is not { Goal: > 0.0 } rowGoal)
        {
            return new OperatorCost(spillIo, rawCpu, subtree, totalGrant, totalSpill, grant.DesiredKb, subtreeIo);
        }

        var lines = HashJoinCombineCost.Combine(new HashJoinCombineInput(
            build.Cost,
            probe.Cost,
            new CpuIo(firstCpu, spillIo),
            new CpuIo(rawCpu, spillIo),
            outputRows,
            rowGoal,
            predicateCost));
        return new OperatorCost(spillIo, rawCpu, lines.InitialAtGoal(rowGoal.Goal), totalGrant, totalSpill, grant.DesiredKb, subtreeIo, lines);
    }

    private readonly record struct HashRowCpu(double Build, double Probe, double Match)
    {
        public double Total => Saturate(Saturate(Probe + Build) + Match);
    }

    private static HashRowCpu HashPerRowCpu(
        double buildRowsPerThread,
        double probeRowsPerThread,
        double matchRowsPerThread,
        double chain,
        double widthSteps,
        double extraKeys,
        JoinKind kind)
    {
        var chainMatch = Saturate(chain * probeRowsPerThread);
        var effectiveMatch = matchRowsPerThread <= chainMatch ? chainMatch : matchRowsPerThread;
        var widthCpu = Saturate(Saturate(buildRowsPerThread * CostConstants.HashExtraWidthCpu) * widthSteps);
        var keyCpu = Saturate(Saturate(buildRowsPerThread * CostConstants.HashExtraKeyColCpu) * extraKeys);
        var baseCpu = Saturate(buildRowsPerThread * CostConstants.HashBuildBaseCpuPerRow);
        var buildCpu = Saturate(widthCpu + Saturate(baseCpu + keyCpu));
        if (kind == JoinKind.LeftOuter)
        {
            buildCpu = Saturate(buildCpu * 1.001);
        }

        var probeCpu = Saturate(CostConstants.HashProbeCpuPerRow * probeRowsPerThread);
        var matchCpu = Saturate(CostConstants.HashMatchCpuPerRow * effectiveMatch);
        return new HashRowCpu(buildCpu, probeCpu, matchCpu);
    }

    private static double Saturate(double value)
    {
        if (double.IsNaN(value))
        {
            return 0.0;
        }

        if (value > double.MaxValue)
        {
            return double.MaxValue;
        }

        return value < -double.MaxValue ? -double.MaxValue : value;
    }

    private static uint ToUInt32Saturating(double value)
    {
        if (value >= 4294967295.0)
        {
            return uint.MaxValue;
        }

        return value > 0.0 ? (uint)(long)value : 0u;
    }

    internal static double HashBucketCount(
        double memoryBytes,
        double buildWidth,
        HashBucketCardKind cardKind,
        double buildRows,
        double distinct,
        bool highEndMachine)
    {
        var card = cardKind switch
        {
            HashBucketCardKind.Distinct or HashBucketCardKind.DistinctAlternate => distinct,
            HashBucketCardKind.Rows => buildRows,
            HashBucketCardKind.One => 1.0,
            _ => 0.0,
        };
        var memoryUnits = Saturate(memoryBytes / 65536.0);
        var cappedUnits = memoryUnits < 2147483647.0 ? memoryUnits : 2147483647.0;
        var memoryWord = cappedUnits > 0.0 ? ToUInt32Saturating(cappedUnits) : 0u;
        var widthWord = ToUInt32Saturating(buildWidth);
        var divisor = widthWord < 2u ? 1u : widthWord;
        var rowsInMemory = (double)(unchecked(memoryWord << 16) / divisor);
        var rowCap = Saturate(CostConstants.HashBucketRowCapFactor * card);
        if (rowCap < rowsInMemory)
        {
            rowsInMemory = rowCap;
        }

        var candidates = ToUInt32Saturating(rowsInMemory) / CostConstants.HashBucketDivisor;
        uint start;
        var doublings = 0u;
        if (candidates > 0x7cfffu)
        {
            start = 0x7d000u;
        }
        else if (candidates > 0x80u)
        {
            start = candidates;
        }
        else
        {
            doublings = 1u;
            start = 0x100u;
        }

        while ((int)start >= 0)
        {
            doublings++;
            start = unchecked(start * 2u);
        }

        var shift = doublings < 1u ? doublings : doublings - 1u;
        var buckets = (double)(0x80000000u >> (int)(shift & 0x1f));
        if (highEndMachine && buckets < distinct)
        {
            buckets = distinct;
        }

        return buckets;
    }

    private static double HashSpillIo(
        double buildRows,
        double probeRows,
        double buildWidth,
        double probeWidth,
        int buildDop,
        int probeDop,
        double memoryBytes)
    {
        var buildBytes = Saturate(Saturate(buildWidth * buildRows) / buildDop);
        var probeRowsScaled = probeRows;
        if (memoryBytes > buildBytes)
        {
            return 0.0;
        }

        var fanOut = HashSpillFanOut(memoryBytes);
        var levels = Math.Ceiling(Saturate(Saturate(Math.Log(Saturate(buildBytes / memoryBytes))) / Saturate(Math.Log(fanOut))));
        if (levels <= 0.0)
        {
            return 0.0;
        }

        var spillPerPage = CostConstants.HashSpillIoPerPage;
        double buildIo;
        if (levels > 1.0)
        {
            var buildPages = Saturate(Saturate(Saturate(Saturate(levels * buildRows) * buildWidth) / buildDop) / CostConstants.PageSizeBytes);
            buildIo = Saturate(spillPerPage * buildPages);
            probeRowsScaled = Saturate(probeRows * levels);
        }
        else
        {
            var fraction = Saturate(Saturate(buildBytes - memoryBytes) / buildBytes);
            var buildPages = Saturate(Saturate(Saturate(Saturate(fraction * buildRows) * buildWidth) / buildDop) / CostConstants.PageSizeBytes);
            buildIo = Saturate(spillPerPage * buildPages);
            probeRowsScaled = Saturate(probeRows * fraction);
        }

        var probePages = Saturate(Saturate(Saturate(probeRowsScaled * probeWidth) / probeDop) / CostConstants.PageSizeBytes);
        return Saturate(buildIo + Saturate(spillPerPage * probePages));
    }

    public static OperatorCost CostMergeJoin(
        JoinChildInput left,
        JoinChildInput right,
        double outputRows,
        CostModelContext ctx,
        MergeJoinOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(ctx);

        var opts = options ?? new MergeJoinOptions();
        var predicateCost = opts.PredicateUnits * CostConstants.ScalarCpuPerUnit;
        var combined = MergeJoinCostModel.Combine(new MergeJoinCombineInput
        {
            ScalarSubtreeCost = opts.PredicateUnits,
            Local = new MergeJoinLocalInput
            {
                EngineJoinType = RowGoalModel.EngineJoinType(opts.Kind),
                ManyToMany = opts.IsManyToMany,
                KeyColumnCount = opts.KeyColumnCount,
                LeftCard = left.Rows,
                RightCard = right.Rows,
                OutputCard = outputRows,
                LeftDistinct = opts.LeftDistinct ?? left.Rows,
                RightDistinct = opts.RightDistinct ?? right.Rows,
                RightRowBytes = right.RowBytes,
                CompatibilityLevel = ctx.CompatibilityLevel,
                Dop = Math.Max(1, ctx.EffectiveDop),
                RowGoal = opts.RowGoal,
                HasResidual = opts.HasResidual,
                WithoutResidual = opts.WithoutResidual,
                FrequentValues = opts.FrequentValues,
            },
            Left = new MergeJoinChild(left.Cost.Lines, left.Cost.SubtreeCost, false),
            Right = new MergeJoinChild(right.Cost.Lines, right.Cost.SubtreeCost, false),
        });

        var local = combined.Local.Last;
        var subtree = opts.RowGoal > 0.0
            ? combined.Lines.InitialAtGoal(opts.RowGoal)
            : local.Cpu + local.Io + predicateCost + left.Cost.SubtreeCost + right.Cost.SubtreeCost;
        var subtreeIo = left.Cost.EffectiveSubtreeIoCost + right.Cost.EffectiveSubtreeIoCost + local.Io;
        var maxGrant = left.Cost.MemoryGrantKb + right.Cost.MemoryGrantKb;
        return new OperatorCost(local.Io, local.Cpu, subtree, maxGrant, left.Cost.SpillIoCost + right.Cost.SpillIoCost, 0.0, subtreeIo, combined.Lines);
    }

    public static OperatorCost CostSort(
        OperatorCost childCost,
        double inputRows,
        int avgRowBytes,
        CostModelContext ctx,
        SortOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(childCost);
        ArgumentNullException.ThrowIfNull(ctx);

        var opts = options ?? new SortOptions();
        var safeIn = Math.Max(1.0, inputRows);
        var safeBytes = Math.Max(8, avgRowBytes);
        var dop = Math.Max(1, ctx.EffectiveDop);

        var overheadBytes = safeIn * CostConstants.SortOverheadBytesPerRow;
        double cpuPerUnit;
        if (overheadBytes <= CostConstants.HardwareCacheSizeBytes)
        {
            cpuPerUnit = CostConstants.SortBaseCpuPerUnit;
        }
        else if (overheadBytes < CostConstants.HardwareCacheSizeBytes * 2.0)
        {
            var frac = (overheadBytes - CostConstants.HardwareCacheSizeBytes) / CostConstants.HardwareCacheSizeBytes;
            cpuPerUnit = CostConstants.SortBaseCpuPerUnit + CostConstants.SortCacheMissPenaltyPerUnit * frac;
        }
        else
        {
            cpuPerUnit = CostConstants.SortBaseCpuPerUnit + CostConstants.SortCacheMissPenaltyPerUnit;
        }

        var outputRows = opts.OutputRows ?? (opts.IsTopNSort && opts.TopN is > 0 ? Math.Min(safeIn, opts.TopN.Value) : safeIn);
        var effectiveGrantKb = opts.MemoryGrantOverrideKb ?? (ctx.AvailableMemoryBytes / 1024.0);
        var memoryPages = Math.Max(2.0, effectiveGrantKb * 1024.0 / CostConstants.PageSizeBytes);
        var pages = Math.Ceiling((safeIn + outputRows) / 2.0 / SortRowsPerPage(safeBytes));
        var passes = pages >= 1.0 ? Math.Max(0.0, Math.Ceiling(Math.Log(pages) / Math.Log(memoryPages)) - 1.0) : 0.0;
        var spills = passes > 0.0;
        var rowsPerMemoryPage = safeIn / memoryPages;
        var work = safeIn * Math.Log2(spills && rowsPerMemoryPage >= 2.0 ? rowsPerMemoryPage : safeIn);

        var io = (spills ? pages * passes : 1.0) * CostConstants.SortIoPerPage;
        if (opts.BatchMode)
        {
            io /= 3.0;
            cpuPerUnit /= dop > 1 ? CostConstants.BatchModeCpuSpeedup : CostConstants.BatchModeSerialCpuSpeedup;
        }

        io /= dop;
        var spillIo = spills ? io : 0.0;
        var startupCpu = CostConstants.SortStartupCpu / dop;
        var sortWorkCpu = cpuPerUnit * work / dop;
        var rowCopyCpu = safeBytes * 1e-9 / dop;

        var grantRows = opts.IsTopNSort && opts.TopN is > 0 and <= 100 ? Math.Min(safeIn, Math.Max(1.0, opts.TopN.Value)) : safeIn;
        var grant = MemoryGrantCalculator.EstimateSortGrant(grantRows, safeBytes, opts.IsTopNSort, opts.TopN, opts.BatchMode, dop: dop);

        var cpu = startupCpu + sortWorkCpu + rowCopyCpu;
        var lines = childCost.Lines is null
            ? null
            : SortLines(
                childCost.Lines,
                new CpuIo(cpu, io),
                new CpuIo(startupCpu + sortWorkCpu, io),
                outputRows,
                opts.ChildHasUnboundParameters);

        var subtree = childCost.SubtreeCost + cpu + io;
        var subtreeIo = childCost.EffectiveSubtreeIoCost + io;
        var totalGrant = grant.DesiredKb + childCost.MemoryGrantKb;
        return new OperatorCost(io, cpu, subtree, totalGrant, childCost.SpillIoCost + spillIo, grant.DesiredKb, subtreeIo, lines);
    }

    private static double SortRowsPerPage(int rowBytes)
    {
        var recordBytes = rowBytes + (int)CostConstants.SortOverheadBytesPerRow;
        return recordBytes - 1 > 0x1f7a ? 1.0 : Math.Max(1.0, Math.Floor(8060.0 / recordBytes));
    }

    private static OptCostLines SortLines(OptCostLines child, CpuIo initial, CpuIo reread, double card, bool childHasUnboundParameters)
    {
        var childRewind = child.RewindAtGoal(0.0);
        var first = initial.Total + child.InitialAtGoal(0.0);
        var rewind = reread.Total + childRewind;
        var rebind = reread.Total + (childHasUnboundParameters ? child.RebindAtGoal(0.0) : childRewind);
        return OptCostLines.FromTotals(first, first, rewind, rewind, rebind, rebind, card, initial);
    }

    public static OperatorCost CostStreamAggregate(
        OperatorCost childCost,
        double inputRows,
        double outputGroups,
        bool hasAggregateExpressions,
        CostModelContext ctx,
        double rowGoal = 0.0,
        bool childHasUnboundParameters = false)
    {
        ArgumentNullException.ThrowIfNull(childCost);
        ArgumentNullException.ThrowIfNull(ctx);

        var safeIn = Math.Max(1.0, inputRows);
        var safeOut = Math.Min(Math.Max(1.0, outputGroups), safeIn);
        var dop = Math.Max(1, ctx.EffectiveDop);

        var cpu = (safeIn * CostConstants.StreamAggCpuPerInputRow
                   + safeOut * CostConstants.StreamAggCpuPerOutputGroup
                   + (hasAggregateExpressions ? safeIn * CostConstants.AggregateExprCpuPerRow : 0.0)) / dop;

        var rowsPerGroup = safeOut >= 1.0 ? safeIn / safeOut : safeIn;
        var firstCpu = (rowsPerGroup * CostConstants.StreamAggCpuPerInputRow
                        + Math.Min(safeOut, 1.0) * CostConstants.StreamAggCpuPerOutputGroup
                        + (hasAggregateExpressions ? rowsPerGroup * CostConstants.AggregateExprCpuPerRow : 0.0)) / dop;
        var childFirst = childCost.Lines is not null ? childCost.Lines.InitialAtGoal(rowsPerGroup) : childCost.SubtreeCost;
        var childLast = childCost.Lines is not null ? childCost.Lines.InitialAtGoal(0.0) : childCost.SubtreeCost;
        var child = childCost.Lines;
        var rewindFirst = child is null ? 0.0 : firstCpu + child.RewindAtGoal(rowsPerGroup);
        var rewindLast = child is null ? 0.0 : cpu + child.RewindAtGoal(0.0);
        var rebindFirst = child is not null && childHasUnboundParameters ? firstCpu + child.RebindAtGoal(rowsPerGroup) : rewindFirst;
        var rebindLast = child is not null && childHasUnboundParameters ? cpu + child.RebindAtGoal(0.0) : rewindLast;
        var lines = OptCostLines.FromTotals(firstCpu + childFirst, cpu + childLast, rewindFirst, rewindLast, rebindFirst, rebindLast, safeOut, new CpuIo(cpu, 0.0));
        var subtree = rowGoal > 0.0 ? lines.InitialAtGoal(rowGoal) : childCost.SubtreeCost + cpu;

        return new OperatorCost(0.0, cpu, subtree, childCost.MemoryGrantKb, childCost.SpillIoCost, 0.0, childCost.EffectiveSubtreeIoCost, lines);
    }

    public static OperatorCost CostHashAggregate(
        OperatorCost childCost,
        double inputRows,
        double outputGroups,
        CostModelContext ctx,
        HashAggregateOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(childCost);
        ArgumentNullException.ThrowIfNull(ctx);

        var opts = options ?? new HashAggregateOptions();
        var inRows = inputRows;
        var groups = outputGroups;
        var dop = Math.Max(1, ctx.EffectiveDop);

        var width = opts.RecordWidth ?? opts.GroupRowBytes + CostConstants.HashRowHeaderBytes;
        var keyBytes = opts.RecordKeyBytes ?? CostConstants.HashRowHeaderBytes + CostConstants.HashFixedRowBytes;
        var distinct = opts.GroupDistinct ?? groups;
        if (distinct > inRows)
        {
            distinct = inRows;
        }

        if (distinct < 1.0)
        {
            distinct = 1.0;
        }

        var memoryBytes = (opts.MemoryGrantOverrideKb ?? (ctx.AvailableMemoryBytes / 1024.0)) * 1024.0;
        var buckets = HashBucketCount(memoryBytes, width, HashBucketCardKind.Distinct, distinct, distinct, ctx.HighEndMachine);

        var widthSteps = 0.0;
        if (width - keyBytes > 4.0)
        {
            widthSteps = Math.Ceiling(Saturate(Saturate(Saturate(width - 4.0) - keyBytes) / 4.0));
        }

        var extraKeys = opts.GroupKeyColumns > 1 ? opts.GroupKeyColumns - 1.0 : 0.0;

        var chain = Saturate(Saturate(groups / buckets) / dop);
        if (chain < 1.0)
        {
            chain = 1.0;
        }

        var matchRows = Saturate(Saturate(chain * inRows) / dop);
        var inRowsPerThread = Saturate(inRows / dop);
        var groupsPerThread = Saturate(groups / dop);

        var widthCpu = Saturate(Saturate(groupsPerThread * CostConstants.HashExtraWidthCpu) * widthSteps);
        var keyCpu = Saturate(Saturate(groupsPerThread * CostConstants.HashExtraKeyColCpu) * extraKeys);
        var baseCpu = Saturate(groupsPerThread * CostConstants.HashBuildBaseCpuPerRow);
        var buildCpu = Saturate(widthCpu + Saturate(baseCpu + keyCpu));
        var probeCpu = Saturate(inRowsPerThread * CostConstants.HashProbeCpuPerRow);
        var matchCpu = Saturate(matchRows * CostConstants.HashMatchCpuPerRow);
        var outputCpu = Saturate(groups * CostConstants.HashOutputCpuPerRow);
        var rawCpu = Saturate(outputCpu + Saturate(Saturate(probeCpu + buildCpu) + matchCpu));

        if (opts.HasAggregateExpressions)
        {
            var aggregateCpu = Saturate(inRows * CostConstants.AggregateExprCpuPerRow);
            if (ctx.CompatibilityLevel >= 170)
            {
                aggregateCpu = Saturate(aggregateCpu / dop);
            }

            rawCpu = Saturate(rawCpu + aggregateCpu);
        }

        if (!opts.FastHash)
        {
            rawCpu = Saturate(rawCpu * CostConstants.HashSlowKeyCpuFactor);
        }

        var cpu = Saturate(rawCpu + CostConstants.HashStartupCpu);
        var spillIo = HashAggregateSpillIo(inRows, groups, width, dop, memoryBytes);

        var grant = MemoryGrantCalculator.EstimateHashGrant(Math.Max(1.0, groups), opts.GroupRowBytes, isBatchMode: opts.BatchMode, isHashJoin: false, dop: dop);

        if (opts.BatchMode)
        {
            spillIo /= 3.0;
            var speedup = dop > 1 ? CostConstants.BatchModeCpuSpeedup : CostConstants.BatchModeSerialCpuSpeedup;
            cpu /= speedup;
        }

        var childLast = childCost.Lines is not null ? childCost.Lines.InitialAtGoal(0.0) : childCost.SubtreeCost;
        var child = childCost.Lines;
        var rewindLast = child is null ? 0.0 : cpu + spillIo + child.RewindAtGoal(0.0);
        var rebindLast = child is not null && opts.ChildHasUnboundParameters ? cpu + spillIo + child.RebindAtGoal(0.0) : rewindLast;
        OptCostLines lines;
        if (opts.FlowDistinct)
        {
            var firstGroups = Math.Min(groups, 1.0);
            var firstIn = Math.Min(inRows, 1.0);
            var firstProbe = Saturate((firstIn / dop) * CostConstants.HashProbeCpuPerRow);
            var firstBuild = Saturate((firstGroups / dop) * CostConstants.HashBuildBaseCpuPerRow);
            var firstMatch = Saturate((firstIn / dop) * CostConstants.HashMatchCpuPerRow);
            var firstOut = Saturate(firstGroups * CostConstants.HashOutputCpuPerRow);
            var firstRaw = Saturate(firstOut + Saturate(Saturate(firstProbe + firstBuild) + firstMatch));
            if (!opts.FastHash)
            {
                firstRaw = Saturate(firstRaw * CostConstants.HashSlowKeyCpuFactor);
            }
            var firstCpu = Saturate(firstRaw + CostConstants.HashStartupCpu);
            if (opts.BatchMode)
            {
                var speedup = dop > 1 ? CostConstants.BatchModeCpuSpeedup : CostConstants.BatchModeSerialCpuSpeedup;
                firstCpu /= speedup;
            }
            var childFirst = childCost.Lines is not null ? childCost.Lines.InitialAtGoal(firstGroups) : childCost.SubtreeCost;
            var rewindFirst = child is null ? 0.0 : firstCpu + child.RewindAtGoal(firstIn);
            var rebindFirst = child is not null && opts.ChildHasUnboundParameters ? firstCpu + child.RebindAtGoal(firstIn) : rewindFirst;
            lines = OptCostLines.FromTotals(firstCpu + childFirst, cpu + spillIo + childLast, rewindFirst, rewindLast, rebindFirst, rebindLast, Math.Max(1.0, groups), new CpuIo(cpu, spillIo));
        }
        else
        {
            lines = OptCostLines.FromTotals(cpu + spillIo + childLast, cpu + spillIo + childLast, rewindLast, rewindLast, rebindLast, rebindLast, Math.Max(1.0, groups), new CpuIo(cpu, spillIo));
        }

        var subtree = opts.FlowDistinct && opts.RowGoal > 0.0
            ? lines.InitialAtGoal(opts.RowGoal)
            : childCost.SubtreeCost + cpu + spillIo;
        var subtreeIo = childCost.EffectiveSubtreeIoCost + spillIo;
        var totalGrant = grant.DesiredKb + childCost.MemoryGrantKb;
        return new OperatorCost(spillIo, cpu, subtree, totalGrant, childCost.SpillIoCost + spillIo, grant.DesiredKb, subtreeIo, lines);
    }

    private static double HashAggregateSpillIo(double inputRows, double groups, double width, int dop, double memoryBytes)
    {
        var bytesPerThread = Saturate(Saturate(width * groups) / dop);
        if (bytesPerThread < memoryBytes)
        {
            return 0.0;
        }

        var fanOut = HashSpillFanOut(memoryBytes);
        var levels = Math.Ceiling(Saturate(Saturate(Math.Log(Saturate(bytesPerThread / memoryBytes))) / Saturate(Math.Log(fanOut))));
        if (levels <= 0.0)
        {
            return 0.0;
        }

        var spillPerPage = CostConstants.HashSpillIoPerPage;
        double rows;
        if (levels > 1.0)
        {
            rows = Saturate(inputRows * levels);
        }
        else
        {
            var fraction = Saturate(Saturate(bytesPerThread - memoryBytes) / bytesPerThread);
            rows = Saturate(fraction * inputRows);
        }

        var pages = Saturate(Saturate(Saturate(rows * width) / dop) / CostConstants.PageSizeBytes);
        return Saturate(spillPerPage * pages);
    }

    internal static uint HashSpillFanOut(double memoryBytes)
    {
        var pages = Saturate(memoryBytes / CostConstants.PageSizeBytes);
        var pageGroups = pages >= 9.223372036854776e18 ? 0x7fffffffL : (long)pages / 8;
        if (pageGroups > 0x7fffffffL)
        {
            pageGroups = 0x7fffffffL;
        }

        var seed = (uint)((double)(pageGroups & 0xffffffffL) * 0.6);
        return seed < 100u ? Math.Max(2u, seed) : 100u;
    }

    public static OperatorCost CostFilter(
        OperatorCost childCost,
        double inputRows,
        CostModelContext ctx,
        double predicateCostUnits = 3.0,
        double? outputRows = null,
        bool childHasUnboundParameters = false)
    {
        ArgumentNullException.ThrowIfNull(childCost);
        ArgumentNullException.ThrowIfNull(ctx);

        return FilterCostModel.Cost(
            childCost,
            inputRows,
            outputRows ?? inputRows,
            Math.Max(1, ctx.EffectiveDop),
            predicateCostUnits,
            childHasUnboundParameters);
    }

    public static OperatorCost CostTop(
        OperatorCost childCost,
        double outputRows,
        double offsetRows,
        CostModelContext ctx)
    {
        ArgumentNullException.ThrowIfNull(childCost);
        ArgumentNullException.ThrowIfNull(ctx);

        var dop = Math.Max(1, ctx.EffectiveDop);
        var cpu = (Math.Max(0.0, outputRows + offsetRows) * CostConstants.TopCpuPerRow) / dop;
        return new OperatorCost(0.0, cpu, childCost.SubtreeCost + cpu, childCost.MemoryGrantKb, childCost.SpillIoCost, 0.0, childCost.EffectiveSubtreeIoCost);
    }

    public static OperatorCost CostComputeScalar(
        OperatorCost childCost,
        double inputRows,
        CostModelContext ctx,
        double scalarExpressionCost = 0.0,
        bool childHasUnboundParameters = false)
    {
        ArgumentNullException.ThrowIfNull(childCost);
        ArgumentNullException.ThrowIfNull(ctx);

        var safeIn = Math.Max(1.0, inputRows);
        var dop = Math.Max(1, ctx.EffectiveDop);
        var cpu = (safeIn * (CostConstants.ComputeScalarCpuPerRow + Math.Max(0.0, scalarExpressionCost))) / dop;
        var lines = childCost.Lines is null
            ? null
            : ComputeScalarLines(childCost.Lines, cpu / safeIn, cpu, safeIn, childHasUnboundParameters);
        return new OperatorCost(0.0, cpu, childCost.SubtreeCost + cpu, childCost.MemoryGrantKb, childCost.SpillIoCost, 0.0, childCost.EffectiveSubtreeIoCost, lines);
    }

    private static OptCostLines ComputeScalarLines(OptCostLines child, double perRow, double cpu, double card, bool childHasUnboundParameters)
    {
        var firstRows = Math.Min(card, 1.0);
        var firstCpu = perRow * firstRows;
        var rewindFirst = firstCpu + child.RewindAtGoal(firstRows);
        var rewindLast = cpu + child.RewindAtGoal(0.0);
        var rebindFirst = childHasUnboundParameters ? firstCpu + child.RebindAtGoal(firstRows) : rewindFirst;
        var rebindLast = childHasUnboundParameters ? cpu + child.RebindAtGoal(0.0) : rewindLast;
        return OptCostLines.FromTotals(
            firstCpu + child.InitialAtGoal(firstRows),
            cpu + child.InitialAtGoal(0.0),
            rewindFirst,
            rewindLast,
            rebindFirst,
            rebindLast,
            card,
            new CpuIo(cpu, 0.0));
    }

    public static OperatorCost CostConstantScan(double outputRows, CostModelContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var safeRows = Math.Max(1.0, outputRows);
        var dop = Math.Max(1, ctx.EffectiveDop);
        var cpu = (safeRows * CostConstants.ComputeScalarCpuPerRow) / dop;
        return new OperatorCost(0.0, cpu, cpu);
    }

    public static OperatorCost CostWindowAggregate(
        OperatorCost childCost,
        double inputRows,
        CostModelContext ctx,
        bool isBatchMode)
    {
        ArgumentNullException.ThrowIfNull(childCost);
        ArgumentNullException.ThrowIfNull(ctx);

        var baseCost = CostComputeScalar(childCost, inputRows, ctx);
        if (!isBatchMode)
        {
            return baseCost;
        }

        var speedup = ctx.EffectiveDop > 1 ? CostConstants.BatchModeCpuSpeedup : CostConstants.BatchModeSerialCpuSpeedup;
        var cpu = baseCost.CpuCost / speedup;
        return new OperatorCost(0.0, cpu, childCost.SubtreeCost + cpu, childCost.MemoryGrantKb, childCost.SpillIoCost, 0.0, childCost.EffectiveSubtreeIoCost);
    }

    public static OperatorCost CostTableSpool(
        OperatorCost childCost,
        double rows,
        int avgRowBytes,
        int numColumns,
        CostModelContext ctx)
    {
        ArgumentNullException.ThrowIfNull(childCost);
        ArgumentNullException.ThrowIfNull(ctx);

        var safeRows = Math.Max(1.0, rows);
        var dop = Math.Max(1, ctx.EffectiveDop);
        var readPerRow = CostConstants.SpoolReadCpuPerRowLegacy;
        var cpu = (CostConstants.SpoolStartupCpu
                   + safeRows * (CostConstants.SpoolWriteCpuPerRow + readPerRow + Math.Max(1, numColumns) * CostConstants.ComputeScalarCpuPerRow)) / dop;

        var totalPages = Math.Ceiling((safeRows * Math.Max(8, avgRowBytes)) / CostConstants.PageSizeBytes);
        var memPages = ctx.AvailableMemoryBytes / CostConstants.PageSizeBytes;
        var spillPages = Math.Max(0.0, totalPages - memPages);
        var io = CostConstants.RandomWriteIo
            + (spillPages > 0.0
                ? Math.Min(1.0, spillPages) * CostConstants.RandomWriteIo + Math.Max(0.0, spillPages - 1.0) * CostConstants.SequentialWriteIo
                : 0.0);

        return new OperatorCost(io, cpu, childCost.SubtreeCost + io + cpu, childCost.MemoryGrantKb, childCost.SpillIoCost, 0.0, childCost.EffectiveSubtreeIoCost + io);
    }

    public static OperatorCost CostExchange(
        OperatorCost childCost,
        double rows,
        int avgRowBytes,
        int outputColumns,
        int effectiveDop,
        ExchangeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(childCost);

        var opts = options ?? new ExchangeOptions();
        var local = ExchangeCostModel.LocalCost(new ExchangeLocalInput
        {
            Card = rows,
            RowBytes = avgRowBytes,
            OutputColumns = outputColumns,
            HashKeyColumns = opts.HashKeyColumns,
            HashKeyBytes = opts.HashKeyBytes,
            OrderPreserving = opts.IsOrderPreserving,
            Dop = Math.Max(1, effectiveDop),
            CompatibilityLevel = opts.CompatibilityLevel,
            TraceFlag2301 = opts.TraceFlag2301,
        });
        var lines = childCost.Lines is null
            ? null
            : FilterCostModel.AddExchangeCost(childCost.Lines, local) with { InitialLastRow = new CpuIo(local.LastRow, 0.0) };
        return new OperatorCost(0.0, local.LastRow, childCost.SubtreeCost + local.LastRow, childCost.MemoryGrantKb, childCost.SpillIoCost, 0.0, childCost.EffectiveSubtreeIoCost, lines);
    }
}
