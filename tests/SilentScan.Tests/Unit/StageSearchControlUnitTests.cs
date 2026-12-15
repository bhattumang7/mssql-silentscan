using SilentScan.Core.Optimizer.Engine;

namespace SilentScan.Tests.Unit;

public sealed class StageSearchControlUnitTests
{
    [Theory]
    [InlineData(0.186653, 229u)]
    [InlineData(0.271372, 333u)]
    [InlineData(0.729778, 896u)]
    [InlineData(1.75308, 2152u)]
    [InlineData(3000.0, 612886u)]
    [InlineData(3000.5, StageSearchControl.DefaultTaskBudget)]
    [InlineData(0.0, StageSearchControl.DefaultTaskBudget)]
    [InlineData(-1.0, StageSearchControl.DefaultTaskBudget)]
    [InlineData(1e-7, 0u)]
    public void TaskBudget_FollowsCostDerivedFormula(double cost, uint expected) =>
        Assert.Equal(expected, StageSearchControl.TaskBudgetForCost(cost));

    [Theory]
    [InlineData(0.1818, EngineStages.Search0, true)]
    [InlineData(0.1819, EngineStages.Search0, false)]
    [InlineData(0.909, EngineStages.Search1, true)]
    [InlineData(0.9092, EngineStages.Search1, false)]
    [InlineData(0.0, EngineStages.Search2, false)]
    public void StopSearch_ComparesCostTimesSlackWithStageThreshold(double cost, EngineStages stage, bool expected)
    {
        var control = new StageSearchControl();
        control.CompleteStage(cost);
        Assert.Equal(expected, control.StopSearch(stage));
    }

    [Fact]
    public void StopSearch_IsFalseBeforeAnyPlanExists()
    {
        var control = new StageSearchControl();
        Assert.False(control.StopSearch(EngineStages.Search0));
        Assert.False(control.StopSearch(EngineStages.Search1));
    }

    [Theory]
    [InlineData(new int[0], 1.1)]
    [InlineData(new[] { 2320 }, 1.05)]
    [InlineData(new[] { 2321 }, 1.01)]
    [InlineData(new[] { 2320, 2321 }, 1.05)]
    public void SlackFactor_FollowsTraceFlags(int[] flags, double expected) =>
        Assert.Equal(expected, StageSearchControl.SlackFactorFor(flags.ToHashSet()));

    [Theory]
    [InlineData(1, new int[0], false)]
    [InlineData(4, new int[0], false)]
    [InlineData(5, new int[0], true)]
    [InlineData(9, new[] { 8670 }, false)]
    [InlineData(2, new[] { 8677 }, true)]
    [InlineData(2, new[] { 8677, 8670 }, false)]
    public void Stage2_RequiresMoreThanFourTablesOrTraceFlag8677(int tableCount, int[] flags, bool expected) =>
        Assert.Equal(expected, StageSearchControl.IsSearch2Applicable(tableCount, flags.ToHashSet()));

    [Fact]
    public void CostBound_UpdatesOnlyWhenAStagePlanIsStrictlyCheaper()
    {
        var control = new StageSearchControl();
        control.CompleteStage(0.5);
        Assert.False(control.StopSearch(EngineStages.Search0));
        control.CompleteStage(0.9);
        Assert.False(control.StopSearch(EngineStages.Search0));
        control.CompleteStage(0.1);
        Assert.True(control.StopSearch(EngineStages.Search0));
        control.CompleteStage(0.15);
        Assert.True(control.StopSearch(EngineStages.Search0));
    }

    [Theory]
    [InlineData(0.189329, 232u)]
    [InlineData(0.23527, 289u)]
    [InlineData(0.325772, 400u)]
    [InlineData(0.386454, 475u)]
    public void TaskBudget_MatchesServerTimeOutAbortTask(double stage0Cost, uint serverAbortTask) =>
        Assert.Equal(serverAbortTask, StageSearchControl.TaskBudgetForCost(stage0Cost));

    [Theory]
    [InlineData(new int[0], 0.189329, 232u)]
    [InlineData(new[] { 8780 }, 0.189329, StageSearchControl.ExtendedTaskBudget)]
    [InlineData(new[] { 8788 }, 0.189329, StageSearchControl.ExtendedTaskBudget)]
    public void TaskBudget_TraceFlags8780And8788RaiseTheBudget(int[] flags, double cost, uint expected) =>
        Assert.Equal(expected, StageSearchControl.TaskBudgetForCost(cost, flags.ToHashSet()));

    [Theory]
    [InlineData(2, new int[0], false)]
    [InlineData(3, new int[0], true)]
    [InlineData(3, new[] { 8750 }, false)]
    [InlineData(2, new[] { 8677 }, false)]
    [InlineData(2, new[] { 8677, 8670 }, true)]
    public void Stage0_NeedsThreeTablesAndNoTraceFlag8750(int tableCount, int[] flags, bool expected) =>
        Assert.Equal(expected, StageSearchControl.IsSearch0Applicable(tableCount, flags.ToHashSet()));

    [Theory]
    [InlineData(new int[0], true)]
    [InlineData(new[] { 8677 }, false)]
    public void Stage1_IsSkippedByTraceFlag8677(int[] flags, bool expected) =>
        Assert.Equal(expected, StageSearchControl.IsSearch1Applicable(flags.ToHashSet()));
}
