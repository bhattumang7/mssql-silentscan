namespace SilentScan.Core.Optimizer.Engine;

public sealed class StageSearchControl
{
    public const uint DefaultTaskBudget = 0x96000;
    public const uint ExtendedTaskBudget = 0x2ee000;
    public const double TaskBudgetCostCeiling = 3000.0;
    public const double DefaultCostBoundSlackFactor = 1.1;
    public const double Search0StopThreshold = 0.2;
    public const double Search1StopThreshold = 1.0;

    private readonly double _slackFactor;
    private double _costBound = double.PositiveInfinity;
    private double _bestCost = double.PositiveInfinity;

    public StageSearchControl(IReadOnlySet<int>? traceFlags = null)
    {
        _slackFactor = SlackFactorFor(traceFlags);
    }

    public void CompleteStage(double? stageBestCost)
    {
        if (stageBestCost is not { } cost || !(cost < _bestCost))
        {
            return;
        }

        _bestCost = cost;
        _costBound = double.IsPositiveInfinity(cost) ? cost : cost * _slackFactor;
    }

    public bool StopSearch(EngineStages stage) => stage switch
    {
        EngineStages.Search0 => _costBound <= Search0StopThreshold,
        EngineStages.Search1 => _costBound <= Search1StopThreshold,
        _ => false,
    };

    public static bool IsSearch0Applicable(int tableCount, IReadOnlySet<int> traceFlags) =>
        !traceFlags.Contains(8750) && (tableCount >= 3 || (traceFlags.Contains(8677) && traceFlags.Contains(8670)));

    public static bool IsSearch1Applicable(IReadOnlySet<int> traceFlags) => !traceFlags.Contains(8677);

    public static bool IsSearch2Applicable(int tableCount, IReadOnlySet<int> traceFlags) =>
        !traceFlags.Contains(8670) && (tableCount > 4 || traceFlags.Contains(8677));

    public static double SlackFactorFor(IReadOnlySet<int>? traceFlags)
    {
        if (traceFlags is not null && traceFlags.Contains(2320))
        {
            return 1.05;
        }

        if (traceFlags is not null && traceFlags.Contains(2321))
        {
            return 1.01;
        }

        return DefaultCostBoundSlackFactor;
    }

    public static uint TaskBudgetForCost(double cost, IReadOnlySet<int>? traceFlags = null)
    {
        if (traceFlags is not null && (traceFlags.Contains(8780) || traceFlags.Contains(8788)))
        {
            return ExtendedTaskBudget;
        }

        if (cost > TaskBudgetCostCeiling)
        {
            return DefaultTaskBudget;
        }

        var scaled = (1.0 - Math.Pow(0.998, cost)) * 60.0;
        if (double.IsNaN(scaled) || scaled <= 0.0 || scaled >= 60.0)
        {
            return DefaultTaskBudget;
        }

        var tasks = scaled * 10240.0;
        if (tasks >= 4294967295.0)
        {
            return uint.MaxValue;
        }

        return tasks > 0.0 ? (uint)tasks : 0u;
    }
}
