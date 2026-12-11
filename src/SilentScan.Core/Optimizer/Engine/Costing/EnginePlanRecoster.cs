using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Migration;

namespace SilentScan.Core.Optimizer.Engine.Costing;

public static class EnginePlanRecoster
{
    public static PhysicalPlanNode Recost(
        PhysicalPlanNode plan,
        EmpiricalCardinalityContext empirical,
        CostModelContext ctx) =>
        PlanRegressionAnalyzer.RecostPlan(plan, empirical, ctx);
}
