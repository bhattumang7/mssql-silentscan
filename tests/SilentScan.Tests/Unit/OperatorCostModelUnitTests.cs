using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine.Costing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class OperatorCostModelUnitTests
{
    [Fact]
    public void RangeSeekAndScan_MatchExactIoAndCpuConstants()
    {
        var serial = CostModelContext.Serial();

        var singleSeek = OperatorCostModel.CostRangeScanOrSeek(1.0, 5000.0, 100.0, isSeek: true, serial);
        Assert.Equal(0.003125, singleSeek.IoCost, 8);
        Assert.Equal(0.0001581, singleSeek.CpuCost, 8);
        Assert.Equal(0.0032831, singleSeek.SubtreeCost, 8);

        var scan100 = OperatorCostModel.CostRangeScanOrSeek(5000.0, 5000.0, 100.0, isSeek: false, serial);
        var expectedIo = 0.003125 + 99.0 / 1350.0;
        var expectedCpu = 0.000157 + 5000.0 * 0.0000011;
        Assert.Equal(expectedIo, scan100.IoCost, 8);
        Assert.Equal(expectedCpu, scan100.CpuCost, 8);
    }

    [Fact]
    public void DopScaling_DividesCpuOnlyNotIo()
    {
        var serial = CostModelContext.Serial();
        var dop4 = serial with { EffectiveDop = 4 };

        var scan1 = OperatorCostModel.CostRangeScanOrSeek(10000.0, 10000.0, 200.0, isSeek: false, serial);
        var scan4 = OperatorCostModel.CostRangeScanOrSeek(10000.0, 10000.0, 200.0, isSeek: false, dop4);

        Assert.Equal(scan1.IoCost, scan4.IoCost, 8);
        Assert.Equal(scan1.CpuCost / 4.0, scan4.CpuCost, 8);
    }

    [Fact]
    public void SortAndHashSpills_TriggerHugeIoPenaltyWhenUnderEstimatedGrantOverflows()
    {
        var serial = CostModelContext.Serial();

        var smallGrant = MemoryGrantCalculator.EstimateSortGrant(1.0, 150);
        var inMemSort = OperatorCostModel.CostSort(OperatorCost.Zero, 50000.0, 150, serial);
        var spilledSort = OperatorCostModel.CostSort(
            OperatorCost.Zero, 50000.0, 150, serial, new SortOptions(MemoryGrantOverrideKb: smallGrant.DesiredKb));

        Assert.Equal(CostConstants.SortIoPerPage, inMemSort.IoCost, 8);
        Assert.True(spilledSort.SpillIoCost > 10.0);
        Assert.True(spilledSort.SubtreeCost > inMemSort.SubtreeCost * 3.0);

        var smallHashGrant = MemoryGrantCalculator.EstimateHashGrant(1.0, 150);
        var inMemHash = OperatorCostModel.CostHashJoin(
            new JoinChildInput(OperatorCost.Zero, 50000.0, 150),
            new JoinChildInput(OperatorCost.Zero, 50000.0, 150),
            50000.0,
            serial);
        var spilledHash = OperatorCostModel.CostHashJoin(
            new JoinChildInput(OperatorCost.Zero, 50000.0, 150),
            new JoinChildInput(OperatorCost.Zero, 50000.0, 150),
            50000.0,
            serial,
            new HashJoinOptions(MemoryGrantOverrideKb: smallHashGrant.DesiredKb));

        Assert.Equal(0.0, inMemHash.SpillIoCost, 8);
        Assert.True(spilledHash.SpillIoCost > 10.0);
        Assert.True(spilledHash.SubtreeCost > inMemHash.SubtreeCost * 3.0);
    }

    [Fact]
    public void MergeJoinAndExchange_ProduceExpectedStartupAndWorktableCosts()
    {
        var serial = CostModelContext.Serial();
        var oneToMany = OperatorCostModel.CostMergeJoin(
            new JoinChildInput(OperatorCost.Zero, 100.0, 100),
            new JoinChildInput(OperatorCost.Zero, 5000.0, 100),
            5000.0,
            serial);
        var manyToMany = OperatorCostModel.CostMergeJoin(
            new JoinChildInput(OperatorCost.Zero, 100.0, 100),
            new JoinChildInput(OperatorCost.Zero, 5000.0, 100),
            10000.0,
            serial,
            new MergeJoinOptions(IsManyToMany: true, DistinctGroups: 100.0));

        Assert.Equal(0.0, oneToMany.IoCost, 8);
        Assert.True(manyToMany.IoCost > 0.0);
        Assert.True(manyToMany.CpuCost > oneToMany.CpuCost);

        var exchange = OperatorCostModel.CostExchange(OperatorCost.Zero, 1000.0, 64, 4, 4);
        Assert.Equal(0.0, exchange.IoCost, 8);
        Assert.True(exchange.CpuCost > CostConstants.ExchangeStartupCpu);
    }

    [Fact]
    public void OptimizationTimeSpill_AndMemoryDivision_ReflectAvailableQueryMemory()
    {
        var tightCtx = new CostModelContext(
            EffectiveDop: 1,
            CostThresholdForParallelism: 5,
            AvailableMemoryBytes: 1024.0 * 1024.0,
            CompatibilityLevel: 160,
            BatchModeEnabled: false);

        var hashSpill = OperatorCostModel.CostHashJoin(
            new JoinChildInput(OperatorCost.Zero, 200_000.0, 128),
            new JoinChildInput(OperatorCost.Zero, 200_000.0, 128),
            200_000.0,
            tightCtx);
        Assert.True(hashSpill.SpillIoCost > 0.0);

        var sortSpill = OperatorCostModel.CostSort(OperatorCost.Zero, 200_000.0, 128, tightCtx);
        Assert.True(sortSpill.SpillIoCost > 0.0);

        var catalog = new SilentScan.Core.Catalog.DatabaseCatalog
        {
            CompatibilityLevel = 160,
            ServerOptimizerConfig = new SilentScan.Core.Catalog.ServerOptimizerConfig(
                CpuCount: 16,
                ServerMaxDegreeOfParallelism: 0,
                CostThresholdForParallelism: 5,
                MaxServerMemoryMb: 16384),
        };
        var ctx = CostModelContext.From(catalog);
        var expectedBytes = (16384.0 * 0.25 * 1024.0 * 1024.0) / (4.0 * 16.0);
        Assert.Equal(expectedBytes, ctx.AvailableMemoryBytes, 1);
    }

    [Fact]
    public void BatchModeCpuSpeedup_UsesTenXHashJoinSpeedup_WithoutInventedIoDivisor()
    {
        var serial = CostModelContext.Serial(160) with { BatchModeEnabled = true };
        var parallel = serial with { EffectiveDop = 4 };
        var build = new JoinChildInput(OperatorCost.Zero, 200_000.0, 64);
        var probe = new JoinChildInput(OperatorCost.Zero, 200_000.0, 64);

        var rowSerial = OperatorCostModel.CostHashJoin(build, probe, 200_000.0, serial, new HashJoinOptions(BatchMode: false));
        var batchSerial = OperatorCostModel.CostHashJoin(build, probe, 200_000.0, serial, new HashJoinOptions(BatchMode: true));
        Assert.Equal(rowSerial.CpuCost / 2.0, batchSerial.CpuCost, 8);

        var rowParallel = OperatorCostModel.CostHashJoin(build, probe, 200_000.0, parallel, new HashJoinOptions(BatchMode: false));
        var batchParallel = OperatorCostModel.CostHashJoin(build, probe, 200_000.0, parallel, new HashJoinOptions(BatchMode: true));
        Assert.Equal(rowParallel.CpuCost / 10.0, batchParallel.CpuCost, 8);
    }

    [Fact]
    public void KeyLookupOnSmallTable_RespectsCacheCapacity_AndSortSpillPassesSubtractedByOne()
    {
        var serial = CostModelContext.Serial();
        var lookup = OperatorCostModel.CostKeyOrRidLookup(100_000.0, 100.0, isOrdered: false, serial);
        Assert.True(lookup.IoCost <= 100.0 * CostConstants.RandomReadIo + 1e-6);

        var spillIo = MemoryGrantCalculator.EstimateSortSpillIo(10_000.0, 100, 100.0 * 8.0);
        var actualPages = Math.Ceiling((10_000.0 * (100.0 + CostConstants.SortOverheadBytesPerRow)) / CostConstants.PageSizeBytes);
        var expectedPasses = Math.Max(1.0, Math.Ceiling(Math.Log(actualPages) / Math.Log(100.0)) - 1.0);
        Assert.Equal(CostConstants.SortIoPerPage * actualPages * expectedPasses, spillIo, 8);
    }

    [Fact]
    public void SortGrantRequires64Pages_BatchGrantDiffers_AndPhysicalIosUseCacheFillSampling()
    {
        var singleSort = MemoryGrantCalculator.EstimateSortGrant(1.0, 100);
        Assert.Equal(64.0 * 8.0, singleSort.RequiredKb, 6);

        var rowSort = MemoryGrantCalculator.EstimateSortGrant(5_000.0, 100, isBatchMode: false);
        var batchSort = MemoryGrantCalculator.EstimateSortGrant(5_000.0, 100, isBatchMode: true);
        Assert.True(batchSort.DesiredKb >= 65_536.0 && batchSort.DesiredKb > rowSort.DesiredKb);

        var physIos = OperatorCostModel.ComputePhysicalIOs(500.0, 200.0, 1000.0, 128.0, isOrdered: false);
        var pMiss = 1.0 - (128.0 / 1000.0);
        var thresholdExecs = Math.Log(pMiss) / Math.Log(1.0 - (1.0 / 1000.0));
        var execsToFill = Math.Max(thresholdExecs, Math.Log(1.0 - thresholdExecs / 200.0) / Math.Log(1.0 - 1.0 / 200.0));
        var cachePages = 1000.0 * (1.0 - Math.Pow(1.0 - 1.0 / 1000.0, thresholdExecs));
        var expected = Math.Min(500.0, Math.Max(1.0, cachePages + Math.Max(0.0, 500.0 - execsToFill) * pMiss));
        Assert.Equal(expected, physIos, 6);
    }

    [Fact]
    public void NestedLoopsJoin_PropagatesNonLeafInnerSubtreeCost()
    {
        var serial = CostModelContext.Serial();
        var scanCost = OperatorCostModel.CostRangeScanOrSeek(10_000.0, 10_000.0, 500.0, isSeek: false, serial);
        var filterCost = OperatorCostModel.CostFilter(scanCost, 10_000.0, serial);

        var nlCost = OperatorCostModel.CostNestedLoopsJoin(
            new JoinChildInput(OperatorCost.Zero, 100.0, 32),
            filterCost,
            serial,
            new NestedLoopsOptions(InnerRebindIoFactor: 0.5, InnerRewindIoFactor: 0.0, IsCorrelated: true, DistinctOuterKeys: 50.0));

        Assert.True(nlCost.SubtreeCost > filterCost.SubtreeCost * 10.0);
        Assert.True(nlCost.SubtreeCost >= scanCost.CpuCost * 100.0 + filterCost.CpuCost * 100.0 + scanCost.IoCost);
    }

    [Fact]
    public void MemoryGrant_TracksOwnGrantSeparately_AndSumsConcurrentGrants()
    {
        var parallel = CostModelContext.Serial(160) with { EffectiveDop = 4 };
        var childSort = OperatorCostModel.CostSort(OperatorCost.Zero, 50_000.0, 64, parallel);
        var hashJoin = OperatorCostModel.CostHashJoin(
            new JoinChildInput(childSort, 10_000.0, 64),
            new JoinChildInput(OperatorCost.Zero, 100_000.0, 64),
            10_000.0,
            parallel);

        var expectedSortOwn = MemoryGrantCalculator.EstimateSortGrant(50_000.0, 64, dop: 4).DesiredKb;
        var expectedHashOwn = MemoryGrantCalculator.EstimateHashGrant(10_000.0, 64, 100_000.0, 64, isHashJoin: true, dop: 4).DesiredKb;

        Assert.Equal(expectedSortOwn, childSort.OwnMemoryGrantKb, 4);
        Assert.Equal(expectedHashOwn, hashJoin.OwnMemoryGrantKb, 4);
        Assert.Equal(expectedHashOwn + childSort.MemoryGrantKb, hashJoin.MemoryGrantKb, 4);
    }

    [Fact]
    public void CorrelatedIoFactors_MatchTotalPhysicalIosWithoutDoubleScaling()
    {
        var serial = CostModelContext.Serial();
        var outerRows = 10_000.0;
        var distinctOuter = 100.0;
        var weightedPages = 500.0;
        var singleSeek = OperatorCostModel.CostRangeScanOrSeek(1.0, 100_000.0, weightedPages, isSeek: true, serial);
        var expectedPhysIos = OperatorCostModel.ComputePhysicalIOs(outerRows, distinctOuter, weightedPages, CostConstants.MaxCachedPages, isOrdered: false);
        var (rebindFactor, rewindFactor) = OperatorCostModel.ComputeCorrelatedIoFactors(outerRows, distinctOuter, weightedPages, isOrdered: false);

        var nlCost = OperatorCostModel.CostNestedLoopsJoin(
            new JoinChildInput(OperatorCost.Zero, outerRows, 32),
            singleSeek,
            serial,
            new NestedLoopsOptions(
                InnerRebindIoFactor: rebindFactor,
                InnerRewindIoFactor: rewindFactor,
                IsCorrelated: true,
                DistinctOuterKeys: distinctOuter,
                InnerRowsPerExecution: 1.0));

        var expectedInnerIo = singleSeek.IoCost * expectedPhysIos;
        var actualInnerIo = nlCost.SubtreeCost - nlCost.CpuCost - singleSeek.CpuCost * outerRows;
        Assert.Equal(expectedInnerIo, actualInnerIo, 6);
    }

    [Fact]
    public void Grant_DoesNotDoubleApplyQuarterCap()
    {
        var ctx = new CostModelContext(EffectiveDop: 1, CostThresholdForParallelism: 5, AvailableMemoryBytes: 100.0 * 1024.0 * 1024.0, CompatibilityLevel: 160);
        var hashNode = new PhysicalPlanNode(
            PhysicalOperatorKind.HashAggregate, "Hash Match", 500_000.0, 64,
            new OperatorCost(0, 0.1, 0.1), []);
        var grant = EngineMemoryGrantModel.ComputeGrantForNode(hashNode, ctx);
        Assert.Equal(100.0 * 1024.0, grant.MaxGrantKb, 4);
    }

    [Fact]
    public void ApplyRowGoal_DoesNotDoubleScaleSeekPages_AndPropagatesThroughStreamingAndHashProbe()
    {
        var ctx = new CostModelContext(EffectiveDop: 1, CostThresholdForParallelism: 5, AvailableMemoryBytes: 256.0 * 1024.0 * 1024.0, CompatibilityLevel: 160);
        var table = new CatalogTable(
            "dbo", "T", CatalogTableKind.Table,
            [new CatalogColumn("Id", new SqlType(SqlTypeCategory.Int), false, false, false, false)],
            [new CatalogIndex("PK_T", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true, PageCount: 1000)],
            "t.sql", 1, RowCount: 10_000, DataPageCount: 1000);
        var seekNode = new PhysicalPlanNode(
            PhysicalOperatorKind.ClusteredIndexSeek, "Seek", 1000.0, 16,
            OperatorCostModel.CostRangeScanOrSeek(1000.0, 10_000.0, 1000.0, isSeek: true, ctx),
            [],
            new PhysicalPlanMetadata(table, table.Indexes[0]) { IsSeek = true });
        var streamAgg = new PhysicalPlanNode(
            PhysicalOperatorKind.StreamAggregate, "Stream Aggregate", 1000.0, 16,
            OperatorCostModel.CostStreamAggregate(seekNode.Cost, 1000.0, 1000.0, hasAggregateExpressions: false, ctx),
            [seekNode]);

        var goaled = EngineCostingPipeline.ApplyRowGoal(streamAgg, 10.0, ctx);
        var expectedSeekCost = OperatorCostModel.CostRangeScanOrSeek(10.0, 10_000.0, 1000.0, isSeek: true, ctx);
        Assert.Equal(expectedSeekCost.IoCost, goaled.Children[0].Cost.IoCost, 6);
        Assert.Equal(10.0, goaled.Children[0].ActiveRowGoal, 4);
    }
}
