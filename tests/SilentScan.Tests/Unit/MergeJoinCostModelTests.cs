using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Migration;

namespace SilentScan.Tests.Unit;

public sealed class MergeJoinCostModelTests
{
    private const double Row = 2.1 / 1_000_000.0;

    private const double OutputRate = (2.2 / 1_000_000.0) - (2.1 / 1_000_000.0);

    private const double Startup = 5600.0 / 1_000_000.0;

    private const double Write = 45.0 / 1_000_000.0;

    private const double Read = 0.18 / 1_000_000.0;

    private const double PerGroupIo = 313.0 / 1_000_000.0;

    private static MergeJoinLocalInput Input(
        int joinType,
        bool manyToMany,
        double left,
        double right,
        double output,
        double leftDistinct,
        double rightDistinct) => new()
        {
            EngineJoinType = joinType,
            ManyToMany = manyToMany,
            KeyColumnCount = 1,
            LeftCard = left,
            RightCard = right,
            OutputCard = output,
            LeftDistinct = leftDistinct,
            RightDistinct = rightDistinct,
            RightRowBytes = 100,
            CompatibilityLevel = 160,
            Dop = 1,
        };

    private static void Close(double expected, double actual) => Assert.Equal(expected, actual, 1e-12);

    [Fact]
    public void OneToMany_ChargesRowsAndNoWorktable()
    {
        var local = MergeJoinCostModel.LocalCost(Input(1, false, 100, 5000, 5000, 100, 100));

        Close(Row + (OutputRate * 4999) + Startup, local.First.Cpu);
        Close((5100 * Row) + (5000 * OutputRate) + Startup, local.Last.Cpu);
        Close(0.0, local.Last.Io);
        Close(0.0, local.First.Io);
    }

    [Fact]
    public void ManyToMany_AddsWorktableWritesReadsAndIo()
    {
        var local = MergeJoinCostModel.LocalCost(Input(1, true, 1000, 1000, 10000, 100, 100));

        Close((10000 * Row) + (10000 * OutputRate) + Startup + (1000 * Write) + (10000 * Read), local.Last.Cpu);
        Close(100 * PerGroupIo, local.Last.Io);
        Close(Row + (OutputRate * 9999) + Startup + (10 * Write) + Read, local.First.Cpu);
        Close(0.0, local.First.Io);
    }

    [Fact]
    public void ManyToMany_AtLevel170_ChargesNoIoWhenTheRightKeysDoNotRepeat()
    {
        var gated = MergeJoinCostModel.LocalCost(Input(1, true, 1000, 1000, 1000, 100, 1000) with { CompatibilityLevel = 170 });
        var ungated = MergeJoinCostModel.LocalCost(Input(1, true, 1000, 1000, 1000, 100, 1000));

        Close(0.0, gated.Last.Io);
        Assert.True(ungated.Last.Io > 0.0);
    }

    [Theory]
    [InlineData(160, 0.313)]
    [InlineData(170, 0.0)]
    public void ManyToMany_WithUniqueRightKeys_MatchesTheServerIoAtEachLevel(int compatibilityLevel, double io)
    {
        var local = MergeJoinCostModel.LocalCost(
            Input(1, true, 10000, 1000, 10000, 1000, 1000) with { RightRowBytes = 15, CompatibilityLevel = compatibilityLevel });

        Close(io, local.Last.Io);
        Close(0.0765, local.Last.Cpu);
    }

    [Fact]
    public void GroupLargerThanTheCache_AddsSpillIoPerGroup()
    {
        var local = MergeJoinCostModel.LocalCost(Input(1, true, 100, 30000, 100000, 100, 30) with { RightRowBytes = 8192 });
        var perGroup = (871 / 148.0) + (1 / 100.0) + (1 / 320.0) + (871 / 1350.0);

        Close((30 * PerGroupIo) + (30 * perGroup), local.Last.Io);
    }

    [Fact]
    public void Semi_ProcessesBothInputs_AndSplitsTheFirstRowByRowsPerOutput()
    {
        var local = MergeJoinCostModel.LocalCost(Input(2, false, 1000, 1000, 500, 100, 100));

        Close(2.0, local.LeftRowsPerOutput);
        Close((4 * Row) + (OutputRate * 499) + Startup, local.First.Cpu);
        Close((2000 * Row) + (500 * OutputRate) + Startup, local.Last.Cpu);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void OneRowInput_ProcessesAtMostTwoRows(int joinType)
    {
        var local = MergeJoinCostModel.LocalCost(Input(joinType, false, 1, 1000, 1, 1, 1000));

        Close((2 * Row) + OutputRate + Startup, local.Last.Cpu);
    }

    [Fact]
    public void UnknownJoinType_ProcessesNoRows()
    {
        var local = MergeJoinCostModel.LocalCost(Input(0, false, 100, 100, 100, 100, 100));

        Close((100 * OutputRate) + Startup, local.Last.Cpu);
    }

    [Fact]
    public void OuterResidual_UsesMatchedRowsForGroupsAndResidualCpu()
    {
        var input = Input(6, false, 1000, 1000, 1000, 1000, 1000) with
        {
            HasResidual = true,
            WithoutResidual = new JoinWithoutResidualEstimate(1000, 200, 0),
        };
        var plain = MergeJoinCostModel.LocalCost(input);
        var extended = MergeJoinCostModel.LocalCost(input with { PredicateSupportedByExtendedIndex = true });

        Close((2000 * Row) + (1000 * OutputRate) + (800 / 1_000_000.0) + Startup, plain.Last.Cpu);
        Close(plain.Last.Cpu + (800 / 1_000_000.0 * 9999), extended.Last.Cpu);
    }

    [Fact]
    public void Residual_WithoutTheUnfilteredEstimate_Throws()
    {
        var input = Input(1, false, 100, 100, 100, 100, 100) with { HasResidual = true };

        Assert.Throws<NotSupportedException>(() => MergeJoinCostModel.LocalCost(input));
    }

    [Fact]
    public void RightOuterManyToMany_AddsOneThousandthToRowCpu()
    {
        var inner = MergeJoinCostModel.LocalCost(Input(1, true, 1000, 1000, 10000, 100, 100));
        var right = MergeJoinCostModel.LocalCost(Input(7, true, 1000, 1000, 10000, 100, 100));
        var rowCpu = (10000 * Row) + (10000 * OutputRate);

        Close(inner.Last.Cpu + (rowCpu / 1000.0), right.Last.Cpu);
    }

    [Fact]
    public void Parallel_DividesLeftGroupsAndThenTheWholeCost()
    {
        var local = MergeJoinCostModel.LocalCost(Input(1, false, 100, 5000, 5000, 100, 100) with { Dop = 4 });

        Close(((5100 * Row) + (5000 * OutputRate) + Startup) / 4, local.Last.Cpu);
    }

    [Fact]
    public void FullOuterWithoutKeys_ChargesTheResidualOverEveryPair()
    {
        var local = MergeJoinCostModel.LocalCost(Input(8, true, 1000, 1000, 780600, 1000, 1000) with { KeyColumnCount = 0, HasResidual = true });

        Close((1_000_000 * Row) + (780600 * OutputRate) + 1.0 + Startup + (1000 * Write) + (1000 * Read), local.Last.Cpu);
        Close(1000 * PerGroupIo, local.Last.Io);
    }

    [Fact]
    public void FullOuterWithoutKeys_PairsEveryRow()
    {
        var local = MergeJoinCostModel.LocalCost(Input(8, true, 10, 20, 200, 10, 20) with { KeyColumnCount = 0 });

        Close((200 * Row) + (200 * OutputRate) + Startup + (20 * Write) + (10 * Read), local.Last.Cpu);
        Close(10 * PerGroupIo, local.Last.Io);
    }

    [Theory]
    [InlineData(1, 20, 20)]
    [InlineData(20, 1, 20)]
    public void FullOuterWithoutKeys_WithOneRowOnASide_MatchesTheOtherSide(double left, double right, double matched)
    {
        var input = Input(8, false, left, right, 20, 1, 1) with { KeyColumnCount = 0, HasResidual = true };
        var local = MergeJoinCostModel.LocalCost(input);

        Close((20 * Row) + (20 * OutputRate) + (matched / 1_000_000.0) + Startup, local.Last.Cpu);
    }

    [Fact]
    public void FrequentValue_IsCostedByItselfAndRemovedFromTheRest()
    {
        var input = Input(1, true, 1000, 1000, 20000, 100, 100) with
        {
            FrequentValues = [new MergeFrequentValue(10000, 100, 100), new MergeFrequentValue(5, 0, 5)],
        };
        var local = MergeJoinCostModel.LocalCost(input);
        var duplicates = 900.0 / 99;
        var restPairs = duplicates * duplicates;
        var restRows = 99 * restPairs;
        var rows = 10000 + restRows;
        var writes = 100 + (99 * duplicates);
        var reads = 10000 + (restPairs * 99);

        Close((rows * Row) + (20000 * OutputRate) + Startup + (writes * Write) + (reads * Read), local.Last.Cpu);
        Close(100 * PerGroupIo, local.Last.Io);
    }

    [Fact]
    public void FrequentValues_InParallel_KeepOnlyTheCostliestThread()
    {
        var input = Input(1, true, 1000, 1000, 20100, 100, 100) with
        {
            Dop = 2,
            FrequentValues = [new MergeFrequentValue(100, 10, 10), new MergeFrequentValue(10000, 100, 100)],
        };
        var local = MergeJoinCostModel.LocalCost(input);
        var duplicates = 890.0 / 98;
        var restRows = (49 * duplicates * duplicates) + (2 * (890 - (49 * duplicates)));
        var rows = 10000 + restRows;
        var writes = 100 + (49 * duplicates);
        var reads = 10000 + (duplicates * duplicates * 49);

        Close(((rows * Row) + (20100 * OutputRate) + Startup + (writes * Write) + (reads * Read)) / 2, local.Last.Cpu);
        Close(50 * PerGroupIo / 2, local.Last.Io);
    }

    [Fact]
    public void Combine_AddsChildrenAtRowsPerOutputForTheFirstRowAndInFullForTheLast()
    {
        var left = OptCostLines.FromTotals(1.0, 3.0, 0.1, 0.3, 0.2, 0.4, 1000, CpuIo.Zero);
        var right = OptCostLines.FromTotals(2.0, 6.0, 0.5, 0.7, 0.6, 0.8, 1000, CpuIo.Zero);
        var info = Input(2, false, 1000, 1000, 500, 100, 100);
        var combined = MergeJoinCostModel.Combine(new MergeJoinCombineInput
        {
            Local = info,
            Left = new MergeJoinChild(left, 3.0, true),
            Right = new MergeJoinChild(right, 6.0, false),
        });
        var local = combined.Local;

        Close(local.First.Cpu + left.Initial(2) + right.Initial(2), combined.Lines.InitialAtGoal(1));
        Close(local.Last.Cpu + 3.0 + 6.0, combined.Lines.InitialAtGoal(0));
        Close(local.First.Cpu + left.Rewind(2) + right.Rewind(2), combined.Lines.RewindAtGoal(1));
        Close(local.Last.Cpu + 0.3 + 0.7, combined.Lines.RewindAtGoal(0));
        Close(local.First.Cpu + left.Rebind(2) + right.Rewind(2), combined.Lines.RebindAtGoal(1));
        Close(local.Last.Cpu + 0.4 + 0.7, combined.Lines.RebindAtGoal(0));
        Assert.Equal(local.Last, combined.Lines.InitialLastRow);
    }

    [Theory]
    [InlineData(JoinKind.RightSemi, 4000.0, 0.0, 0.1912)]
    [InlineData(JoinKind.RightAntiSemi, 4000.0, 4000.0, 0.1872)]
    public void RecostPlan_KeepsTheResidualOfAMergeJoin(JoinKind kind, double output, double rightAnti, double serverCpu)
    {
        var outer = new PhysicalPlanNode(PhysicalOperatorKind.ConstantScan, "Constant Scan", 30000, 12, OperatorCost.Zero, []);
        var inner = new PhysicalPlanNode(PhysicalOperatorKind.ConstantScan, "Constant Scan", 4000, 12, OperatorCost.Zero, []);
        var merge = new PhysicalPlanNode(
            PhysicalOperatorKind.MergeJoin,
            "Merge Join",
            4000,
            12,
            OperatorCost.Zero,
            [outer, inner],
            new PhysicalPlanMetadata(JoinKind: kind)
            {
                IsManyToMany = true,
                MergeLeftDistinct = 300,
                MergeRightDistinct = 200,
                HasResidual = true,
                JoinWithoutResidual = new JoinWithoutResidualEstimate(output, 0.0, rightAnti),
            });

        var recosted = PlanRegressionAnalyzer.RecostPlan(merge, EmpiricalCardinalityContext.Empty, CostModelContext.Serial());

        Assert.Equal(serverCpu, recosted.Cost.CpuCost, 8);
        Assert.Equal(0.000626, recosted.Cost.IoCost, 8);
    }

    [Fact]
    public void Combine_RightSemi_AddsThePredicateSubtreeCostScaledDown()
    {
        var info = Input(3, false, 100, 100, 100, 100, 100) with { PredicateSupportedByExtendedIndex = true };
        var child = new MergeJoinChild(null, 1.0, false);
        var combined = MergeJoinCostModel.Combine(new MergeJoinCombineInput
        {
            Local = info,
            Left = child,
            Right = child,
            ScalarSubtreeCost = 5.0,
        });

        Close(combined.Local.Last.Cpu + 2.0 + (10005.0 / 1_000_000.0), combined.Lines.InitialAtGoal(0));
    }

    [Fact]
    public void Combine_Inner_AddsThePredicateToEveryCostLine()
    {
        var info = Input(1, false, 100, 100, 100, 100, 100);
        var child = new MergeJoinChild(null, 1.0, false);
        var combined = MergeJoinCostModel.Combine(new MergeJoinCombineInput
        {
            Local = info,
            Left = child,
            Right = child,
            ScalarSubtreeCost = 3.0,
        });

        Close(combined.Local.Last.Cpu + 2.0 + 0.000003, combined.Lines.InitialAtGoal(0));
        Close(combined.Local.First.Cpu + 2.0 + 0.000003, combined.Lines.InitialAtGoal(1));
        Close(combined.Local.Last.Cpu + 2.0 + 0.000003, combined.Lines.RewindAtGoal(0));
        Close(combined.Local.Last.Cpu + 2.0 + 0.000003, combined.Lines.RebindAtGoal(0));
    }

    [Fact]
    public void CostMergeJoin_LeftAntiSemi_SubtreeIsLocalThenPredicateThenInputs()
    {
        var cost = OperatorCostModel.CostMergeJoin(
            new JoinChildInput(OperatorCost.Zero with { SubtreeCost = 0.0045727408 }, 500, 11),
            new JoinChildInput(OperatorCost.Zero with { SubtreeCost = 0.0035570001 }, 250, 11),
            251,
            CostModelContext.Serial(),
            new MergeJoinOptions(Kind: JoinKind.LeftAntiSemi, PredicateUnits: 3.0));

        Assert.Equal(0.0072001, cost.CpuCost, 7);
        Assert.Equal(0.01533284, cost.SubtreeCost, 8);
    }
}
