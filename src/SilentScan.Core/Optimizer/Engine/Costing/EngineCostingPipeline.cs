using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Predicates;

namespace SilentScan.Core.Optimizer.Engine.Costing;

public enum EngineNonParallelReason
{
    None,
    MaxDopOne,
    TableVariableModification,
    NonInlineableScalarUdf,
    NonParallelIntrinsic,
    FastForwardCursor,
    TraceFlag8687,
    CostBelowThreshold,
}

public sealed record PlanResourceSummary(
    double TotalSubtreeCost,
    double TotalIoCost,
    double TotalCpuCost,
    double CompiledMemoryGrantKb,
    double SpillIoCost,
    bool IsParallel,
    EngineNonParallelReason NonParallelReason);

public static class EngineCostingPipeline
{
    public static EngineNonParallelReason EvaluateParallelEligibility(
        RelOp root,
        DatabaseCatalog catalog,
        CostModelContext ctx,
        IReadOnlyList<OptimizerHint>? hints = null,
        bool hasFastForwardCursor = false,
        bool hasTableVarModification = false)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(ctx);

        if (ctx.EffectiveDop <= 1)
        {
            return EngineNonParallelReason.MaxDopOne;
        }

        if (hasTableVarModification)
        {
            return EngineNonParallelReason.TableVariableModification;
        }

        if (hasFastForwardCursor)
        {
            return EngineNonParallelReason.FastForwardCursor;
        }

        var hintList = hints as IList<OptimizerHint> ?? (hints is null ? [] : [.. hints]);
        if (StatementHints.QueryTraceOnFlags(hintList).Contains(8687))
        {
            return EngineNonParallelReason.TraceFlag8687;
        }

        if (MergeAndApplyAlgebrizer.TreeContainsNonInlineableScalarUdf(root, catalog))
        {
            return EngineNonParallelReason.NonInlineableScalarUdf;
        }

        if (TreeContainsNonParallelIntrinsic(root, catalog))
        {
            return EngineNonParallelReason.NonParallelIntrinsic;
        }

        return EngineNonParallelReason.None;
    }

    private static bool TreeContainsNonParallelIntrinsic(RelOp op, DatabaseCatalog? catalog) => op switch
    {
        RelSelect sel => ScalarContainsNonParallelIntrinsic(sel.Predicate, catalog) || TreeContainsNonParallelIntrinsic(sel.Child, catalog),
        RelProject proj => proj.Assignments.Any(a => ScalarContainsNonParallelIntrinsic(a.Expression, catalog)) || TreeContainsNonParallelIntrinsic(proj.Child, catalog),
        RelJoin join => (join.ResidualPredicate is not null && ScalarContainsNonParallelIntrinsic(join.ResidualPredicate, catalog))
            || TreeContainsNonParallelIntrinsic(join.Left, catalog)
            || TreeContainsNonParallelIntrinsic(join.Right, catalog),
        RelGroupBy gb => TreeContainsNonParallelIntrinsic(gb.Child, catalog),
        RelSort sort => TreeContainsNonParallelIntrinsic(sort.Child, catalog),
        RelSequenceProject seq => TreeContainsNonParallelIntrinsic(seq.Child, catalog),
        RelTop top => TreeContainsNonParallelIntrinsic(top.Child, catalog),
        RelSpool sp => TreeContainsNonParallelIntrinsic(sp.Child, catalog),
        RelUnionAll u => TreeContainsNonParallelIntrinsic(u.Left, catalog) || TreeContainsNonParallelIntrinsic(u.Right, catalog),
        _ => false,
    };

    private static bool ScalarContainsNonParallelIntrinsic(ScalarOp expr, DatabaseCatalog? catalog) => expr switch
    {
        ScaIntrinsic fn => IsNonParallelIntrinsic(fn.FunctionName, catalog)
            || fn.Arguments.Any(a => ScalarContainsNonParallelIntrinsic(a, catalog)),
        ScaComp cmp => ScalarContainsNonParallelIntrinsic(cmp.Left, catalog) || ScalarContainsNonParallelIntrinsic(cmp.Right, catalog),
        ScaLogical log => log.Children.Any(c => ScalarContainsNonParallelIntrinsic(c, catalog)),
        ScaArithmetic ar => ScalarContainsNonParallelIntrinsic(ar.Left, catalog) || ScalarContainsNonParallelIntrinsic(ar.Right, catalog),
        ScaConvert cv => ScalarContainsNonParallelIntrinsic(cv.Child, catalog),
        ScaCollate cl => ScalarContainsNonParallelIntrinsic(cl.Child, catalog),
        ScaIsNull isNull => ScalarContainsNonParallelIntrinsic(isNull.Child, catalog),
        ScaInList inList => ScalarContainsNonParallelIntrinsic(inList.Column, catalog)
            || inList.Values.Any(v => ScalarContainsNonParallelIntrinsic(v, catalog)),
        ScaSubquery sub => (sub.LeftExpr is not null && ScalarContainsNonParallelIntrinsic(sub.LeftExpr, catalog))
            || TreeContainsNonParallelIntrinsic(sub.Subquery, catalog),
        ScaCase cs => cs.Branches.Any(b => ScalarContainsNonParallelIntrinsic(b.When, catalog) || ScalarContainsNonParallelIntrinsic(b.Then, catalog))
            || (cs.Else is not null && ScalarContainsNonParallelIntrinsic(cs.Else, catalog)),
        _ => false,
    };

    private static bool IsNonParallelIntrinsic(string functionName, DatabaseCatalog? catalog) =>
        ForcedSerialScanner.NonParallelizableIntrinsicFunctionNames.Contains(functionName)
        || string.Equals(functionName, "@@TRANCOUNT", StringComparison.OrdinalIgnoreCase)
        || (string.Equals(functionName, "SESSION_CONTEXT", StringComparison.OrdinalIgnoreCase)
            && ((catalog?.CompatibilityLevel ?? int.MaxValue) < 150 || (catalog?.EnabledGlobalTraceFlags?.Contains(11042) ?? false)));

    public static PhysicalPlanNode ApplyRowGoal(
        PhysicalPlanNode plan,
        double rootRowGoal,
        CostModelContext ctx)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(ctx);

        if (rootRowGoal <= 0.0 || rootRowGoal >= plan.EstimatedRows)
        {
            return plan;
        }

        return ApplyRowGoalCore(plan, rootRowGoal, ctx);
    }

    public static PlanResourceSummary ComputeResourceSummary(
        PhysicalPlanNode plan,
        CostModelContext ctx,
        EngineNonParallelReason nonParallelReason = EngineNonParallelReason.None)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(ctx);

        var maxGrantKb = ctx.AvailableMemoryBytes / 1024.0;
        var compiledGrant = Math.Min(maxGrantKb, ComputeCompiledMemoryGrantKb(plan, ctx));
        var isParallel = IsAnyNodeParallel(plan);
        var effectiveReason = isParallel
            ? EngineNonParallelReason.None
            : nonParallelReason != EngineNonParallelReason.None
                ? nonParallelReason
                : plan.Cost.SubtreeCost <= ctx.CostThresholdForParallelism
                    ? EngineNonParallelReason.CostBelowThreshold
                    : EngineNonParallelReason.None;

        return new PlanResourceSummary(
            plan.Cost.SubtreeCost,
            plan.Cost.EffectiveSubtreeIoCost,
            plan.Cost.EffectiveSubtreeCpuCost,
            compiledGrant,
            plan.Cost.SpillIoCost,
            isParallel,
            effectiveReason);
    }

    public static double ComputeCompiledMemoryGrantKb(PhysicalPlanNode plan, CostModelContext ctx)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(ctx);

        var localGrant = EstimateLocalOperatorGrantKb(plan, ctx);
        if (plan.Children.Count == 0)
        {
            return localGrant;
        }

        if (plan.Kind is PhysicalOperatorKind.HashJoin or PhysicalOperatorKind.MergeJoin or PhysicalOperatorKind.NestedLoopsJoin)
        {
            var leftGrant = ComputeCompiledMemoryGrantKb(plan.Children[0], ctx);
            var rightGrant = plan.Children.Count > 1 ? ComputeCompiledMemoryGrantKb(plan.Children[1], ctx) : 0.0;
            return localGrant + Math.Max(leftGrant, rightGrant);
        }

        var childMax = 0.0;
        foreach (var child in plan.Children)
        {
            childMax = Math.Max(childMax, ComputeCompiledMemoryGrantKb(child, ctx));
        }

        return localGrant + childMax;
    }

    private static double EstimateLocalOperatorGrantKb(PhysicalPlanNode plan, CostModelContext ctx)
    {
        var dop = plan.IsParallel ? Math.Max(1, ctx.EffectiveDop) : 1;
        return plan.Kind switch
        {
            PhysicalOperatorKind.Sort => MemoryGrantCalculator.EstimateSortGrant(
                plan.Details.IsTopNSort && plan.Details.TopN is > 0 and <= 100
                    ? Math.Min(plan.EstimatedRows, plan.Details.TopN.Value)
                    : plan.EstimatedRows,
                plan.AverageRowBytes,
                plan.Details.IsTopNSort,
                plan.Details.TopN,
                plan.IsBatchMode,
                dop).DesiredKb,

            PhysicalOperatorKind.HashAggregate => MemoryGrantCalculator.EstimateHashGrant(
                plan.EstimatedRows,
                plan.AverageRowBytes,
                isBatchMode: plan.IsBatchMode,
                isHashJoin: false,
                dop: dop).DesiredKb,

            PhysicalOperatorKind.HashJoin when plan.Children.Count >= 2 => MemoryGrantCalculator.EstimateHashGrant(
                plan.Children[0].EstimatedRows,
                plan.Children[0].AverageRowBytes,
                plan.Children[1].EstimatedRows,
                plan.Children[1].AverageRowBytes,
                plan.IsBatchMode,
                isHashJoin: true,
                dop: dop).DesiredKb,

            _ => 0.0,
        };
    }

    private static PhysicalPlanNode ApplyRowGoalCore(
        PhysicalPlanNode node,
        double activeGoal,
        CostModelContext ctx)
    {
        if (activeGoal <= 0.0 || activeGoal >= node.EstimatedRows)
        {
            return node;
        }

        var effCtx = node.IsParallel ? ctx : ctx with { EffectiveDop = 1 };

        switch (node.Kind)
        {
            case PhysicalOperatorKind.TableScan:
            case PhysicalOperatorKind.ClusteredIndexScan:
            case PhysicalOperatorKind.IndexScan:
            case PhysicalOperatorKind.ClusteredIndexSeek:
            case PhysicalOperatorKind.IndexSeek:
            {
                var table = node.Details.Table;
                var totalRows = Math.Max(1.0, table?.RowCount ?? node.EstimatedRows);
                var totalPages = table is not null && table.DataPageCount is > 0
                    ? table.DataPageCount.Value
                    : Math.Max(1.0, Math.Ceiling(totalRows / 100.0));
                if (node.Details.Index is { PageCount: > 0 } idx)
                {
                    totalPages = idx.PageCount.Value;
                }

                var frac = Math.Clamp(activeGoal / Math.Max(1.0, node.EstimatedRows), 0.0, 1.0);
                var scaledRows = Math.Max(1.0, node.EstimatedRows * frac);
                var scaledPages = Math.Max(1.0, Math.Ceiling(totalPages * frac));
                var newCost = OperatorCostModel.CostRangeScanOrSeek(
                    scaledRows,
                    totalRows,
                    scaledPages,
                    node.Details.IsSeek,
                    effCtx);
                return node with
                {
                    EstimatedRows = scaledRows,
                    Cost = newCost,
                    ActiveRowGoal = activeGoal,
                };
            }

            case PhysicalOperatorKind.NestedLoopsJoin when node.Children.Count == 2:
            {
                var outer = node.Children[0];
                var inner = node.Children[1];
                var outerGoal = PhysicalProperties.CalculateChildRowGoal(outer.EstimatedRows, node.EstimatedRows, activeGoal);
                var newOuter = outerGoal > 0.0 ? ApplyRowGoalCore(outer, outerGoal, ctx) : outer;

                var isSemi = node.Details.JoinKind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi;
                var newInner = isSemi ? ApplyRowGoalCore(inner, 1.0, ctx) : inner;

                var innerRowsPerExec = Math.Max(1.0, activeGoal / Math.Max(1.0, newOuter.EstimatedRows));
                var newCost = OperatorCostModel.CostNestedLoopsJoin(
                    new JoinChildInput(newOuter.Cost, newOuter.EstimatedRows, newOuter.AverageRowBytes),
                    newInner.Cost,
                    effCtx,
                    new NestedLoopsOptions(
                        IsCorrelated: true,
                        DistinctOuterKeys: Math.Max(1.0, newOuter.EstimatedRows),
                        InnerRowsPerExecution: innerRowsPerExec));

                return node with
                {
                    EstimatedRows = Math.Min(node.EstimatedRows, activeGoal),
                    Cost = newCost,
                    Children = [newOuter, newInner],
                    ActiveRowGoal = activeGoal,
                };
            }

            case PhysicalOperatorKind.Concatenation when node.Children.Count >= 1:
            {
                var remainingGoal = activeGoal;
                var updatedChildren = new List<PhysicalPlanNode>(node.Children.Count);
                foreach (var child in node.Children)
                {
                    if (remainingGoal > 0.0 && remainingGoal < child.EstimatedRows)
                    {
                        updatedChildren.Add(ApplyRowGoalCore(child, remainingGoal, ctx));
                        remainingGoal = 0.0;
                    }
                    else
                    {
                        updatedChildren.Add(child);
                        remainingGoal = Math.Max(0.0, remainingGoal - child.EstimatedRows);
                    }
                }

                var subCost = updatedChildren.Sum(c => c.Cost.SubtreeCost) + CostConstants.ComputeScalarCpuPerRow;
                var subIo = updatedChildren.Sum(c => c.Cost.EffectiveSubtreeIoCost);
                var newCost = new OperatorCost(0.0, CostConstants.ComputeScalarCpuPerRow, subCost, 0.0, 0.0, 0.0, subIo);
                return node with
                {
                    EstimatedRows = Math.Min(node.EstimatedRows, activeGoal),
                    Cost = newCost,
                    Children = updatedChildren,
                    ActiveRowGoal = activeGoal,
                };
            }

            case PhysicalOperatorKind.Filter when node.Children.Count == 1:
            {
                var child = node.Children[0];
                var childGoal = PhysicalProperties.CalculateChildRowGoal(child.EstimatedRows, node.EstimatedRows, activeGoal);
                var newChild = childGoal > 0.0 ? ApplyRowGoalCore(child, childGoal, ctx) : child;
                var newCost = OperatorCostModel.CostFilter(newChild.Cost, newChild.EstimatedRows, effCtx);
                return node with
                {
                    EstimatedRows = Math.Min(node.EstimatedRows, activeGoal),
                    Cost = newCost,
                    Children = [newChild],
                    ActiveRowGoal = activeGoal,
                };
            }

            case PhysicalOperatorKind.Top when node.Children.Count == 1:
            {
                var child = node.Children[0];
                var topGoal = node.Details.TopN.HasValue ? Math.Min(activeGoal, node.Details.TopN.Value) : activeGoal;
                var newChild = ApplyRowGoalCore(child, topGoal, ctx);
                var newCost = OperatorCostModel.CostTop(newChild.Cost, topGoal, node.Details.Offset ?? 0L, effCtx);
                return node with
                {
                    EstimatedRows = topGoal,
                    Cost = newCost,
                    Children = [newChild],
                    ActiveRowGoal = topGoal,
                };
            }

            default:
                return node with { ActiveRowGoal = activeGoal };
        }
    }

    private static bool IsAnyNodeParallel(PhysicalPlanNode node) =>
        node.IsParallel || node.Children.Any(IsAnyNodeParallel);
}
