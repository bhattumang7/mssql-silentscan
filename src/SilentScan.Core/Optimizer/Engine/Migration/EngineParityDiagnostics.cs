using System.Globalization;
using System.Text;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine.Costing;

namespace SilentScan.Core.Optimizer.Engine.Migration;

public sealed record PlanComparisonEntry(
    string QueryName,
    string BaselineSignature,
    string CandidateSignature,
    double BaselineRows,
    double CandidateRows,
    double BaselineCost,
    double CandidateCost,
    OptimizationStage BaselineStage,
    OptimizationStage CandidateStage,
    double BaselineMemoryGrantKb,
    double CandidateMemoryGrantKb,
    bool OperatorShapeMatches);

public sealed record PlanComparisonReport(
    IReadOnlyList<PlanComparisonEntry> Entries,
    int ShapeMatchCount,
    double MaxRowRatioDelta,
    double MaxCostRatioDelta);

public static class EngineParityDiagnostics
{
    public static PlanComparisonEntry ComparePlans(
        string queryName,
        OptimizationResult baseline,
        OptimizationResult candidate,
        CostModelContext ctx)
    {
        ArgumentNullException.ThrowIfNull(queryName);
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(ctx);

        var basePlan = baseline.Plan;
        var candPlan = candidate.Plan;

        var baseSig = basePlan?.Signature() ?? "<unmodeled>";
        var candSig = candPlan?.Signature() ?? "<unmodeled>";
        var baseRows = basePlan?.EstimatedRows ?? 0.0;
        var candRows = candPlan?.EstimatedRows ?? 0.0;
        var baseCost = basePlan?.Cost.SubtreeCost ?? 0.0;
        var candCost = candPlan?.Cost.SubtreeCost ?? 0.0;
        var baseGrant = basePlan is not null ? EngineCostingPipeline.ComputeCompiledMemoryGrantKb(basePlan, ctx) : 0.0;
        var candGrant = candPlan is not null ? EngineCostingPipeline.ComputeCompiledMemoryGrantKb(candPlan, ctx) : 0.0;

        var shapeMatches = basePlan is not null
            && candPlan is not null
            && AreOperatorTreesEquivalent(basePlan, candPlan);

        return new PlanComparisonEntry(
            queryName,
            baseSig,
            candSig,
            baseRows,
            candRows,
            baseCost,
            candCost,
            baseline.CompletedStage,
            candidate.CompletedStage,
            baseGrant,
            candGrant,
            shapeMatches);
    }

    public static PlanComparisonReport BuildReport(IReadOnlyList<PlanComparisonEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var matchCount = 0;
        var maxRowRatio = 1.0;
        var maxCostRatio = 1.0;

        foreach (var e in entries)
        {
            if (e.OperatorShapeMatches)
            {
                matchCount++;
            }

            if (e.BaselineRows > 0.0 && e.CandidateRows > 0.0)
            {
                var rRatio = Math.Max(e.BaselineRows / e.CandidateRows, e.CandidateRows / e.BaselineRows);
                if (rRatio > maxRowRatio)
                {
                    maxRowRatio = rRatio;
                }
            }

            if (e.BaselineCost > 0.0 && e.CandidateCost > 0.0)
            {
                var cRatio = Math.Max(e.BaselineCost / e.CandidateCost, e.CandidateCost / e.BaselineCost);
                if (cRatio > maxCostRatio)
                {
                    maxCostRatio = cRatio;
                }
            }
        }

        return new PlanComparisonReport(entries, matchCount, maxRowRatio, maxCostRatio);
    }

    public static string RenderSummary(PlanComparisonReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Plan Comparison: {report.ShapeMatchCount}/{report.Entries.Count} shape matches, max row ratio {report.MaxRowRatioDelta:F2}x, max cost ratio {report.MaxCostRatioDelta:F2}x");
        foreach (var e in report.Entries)
        {
            var status = e.OperatorShapeMatches ? "MATCH" : "DIFF";
            sb.AppendLine(CultureInfo.InvariantCulture, $"  [{status}] {e.QueryName}: base={e.BaselineSignature} ({e.BaselineRows:F1} rows, {e.BaselineCost:F4}) | cand={e.CandidateSignature} ({e.CandidateRows:F1} rows, {e.CandidateCost:F4})");
        }

        return sb.ToString();
    }

    private static bool AreOperatorTreesEquivalent(PhysicalPlanNode a, PhysicalPlanNode b)
    {
        if (a.Kind != b.Kind || a.Children.Count != b.Children.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Children.Count; i++)
        {
            if (!AreOperatorTreesEquivalent(a.Children[i], b.Children[i]))
            {
                return false;
            }
        }

        return true;
    }
}
