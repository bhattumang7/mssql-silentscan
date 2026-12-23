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
    ClrScalarUdfWithDataAccess,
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
        var traceFlags = StatementHints.QueryTraceOnFlags(hintList);
        if (traceFlags.Contains(8687) || (catalog.EnabledGlobalTraceFlags?.Contains(8687) ?? false))
        {
            return EngineNonParallelReason.TraceFlag8687;
        }

        if (MergeAndApplyAlgebrizer.TreeContainsNonInlineableScalarUdf(root, catalog))
        {
            return EngineNonParallelReason.NonInlineableScalarUdf;
        }

        if (MergeAndApplyAlgebrizer.TreeContainsClrScalarUdfWithDataAccess(root, catalog))
        {
            return EngineNonParallelReason.ClrScalarUdfWithDataAccess;
        }

        var effectiveCompatLevel = StatementHints.CompatibilityLevelOverride(hintList, catalog.EngineMajorVersion) ?? ctx.CompatibilityLevel;
        var hasTf11042 = traceFlags.Contains(11042) || (catalog.EnabledGlobalTraceFlags?.Contains(11042) ?? false);
        if (TreeContainsNonParallelIntrinsic(root, catalog, effectiveCompatLevel, hasTf11042))
        {
            return EngineNonParallelReason.NonParallelIntrinsic;
        }

        return EngineNonParallelReason.None;
    }

    private static bool TreeContainsNonParallelIntrinsic(RelOp op, DatabaseCatalog? catalog, int effectiveCompatLevel, bool hasTf11042) => op switch
    {
        RelSelect sel => ScalarContainsNonParallelIntrinsic(sel.Predicate, catalog, effectiveCompatLevel, hasTf11042)
            || TreeContainsNonParallelIntrinsic(sel.Child, catalog, effectiveCompatLevel, hasTf11042),
        RelProject proj => proj.Assignments.Any(a => ScalarContainsNonParallelIntrinsic(a.Expression, catalog, effectiveCompatLevel, hasTf11042))
            || TreeContainsNonParallelIntrinsic(proj.Child, catalog, effectiveCompatLevel, hasTf11042),
        RelJoin join => (join.ResidualPredicate is not null && ScalarContainsNonParallelIntrinsic(join.ResidualPredicate, catalog, effectiveCompatLevel, hasTf11042))
            || TreeContainsNonParallelIntrinsic(join.Left, catalog, effectiveCompatLevel, hasTf11042)
            || TreeContainsNonParallelIntrinsic(join.Right, catalog, effectiveCompatLevel, hasTf11042),
        RelGroupBy gb => TreeContainsNonParallelIntrinsic(gb.Child, catalog, effectiveCompatLevel, hasTf11042),
        RelSort sort => TreeContainsNonParallelIntrinsic(sort.Child, catalog, effectiveCompatLevel, hasTf11042),
        RelSequenceProject seq => TreeContainsNonParallelIntrinsic(seq.Child, catalog, effectiveCompatLevel, hasTf11042),
        RelTop top => TreeContainsNonParallelIntrinsic(top.Child, catalog, effectiveCompatLevel, hasTf11042),
        RelSpool sp => TreeContainsNonParallelIntrinsic(sp.Child, catalog, effectiveCompatLevel, hasTf11042),
        RelUnionAll u => TreeContainsNonParallelIntrinsic(u.Left, catalog, effectiveCompatLevel, hasTf11042)
            || TreeContainsNonParallelIntrinsic(u.Right, catalog, effectiveCompatLevel, hasTf11042),
        _ => false,
    };

    private static bool ScalarContainsNonParallelIntrinsic(ScalarOp expr, DatabaseCatalog? catalog, int effectiveCompatLevel, bool hasTf11042) => expr switch
    {
        ScaIntrinsic fn => IsNonParallelIntrinsic(fn.FunctionName, effectiveCompatLevel, hasTf11042)
            || fn.Arguments.Any(a => ScalarContainsNonParallelIntrinsic(a, catalog, effectiveCompatLevel, hasTf11042)),
        ScaComp cmp => ScalarContainsNonParallelIntrinsic(cmp.Left, catalog, effectiveCompatLevel, hasTf11042)
            || ScalarContainsNonParallelIntrinsic(cmp.Right, catalog, effectiveCompatLevel, hasTf11042),
        ScaLogical log => log.Children.Any(c => ScalarContainsNonParallelIntrinsic(c, catalog, effectiveCompatLevel, hasTf11042)),
        ScaArithmetic ar => ScalarContainsNonParallelIntrinsic(ar.Left, catalog, effectiveCompatLevel, hasTf11042)
            || ScalarContainsNonParallelIntrinsic(ar.Right, catalog, effectiveCompatLevel, hasTf11042),
        ScaConvert cv => ScalarContainsNonParallelIntrinsic(cv.Child, catalog, effectiveCompatLevel, hasTf11042),
        ScaCollate cl => ScalarContainsNonParallelIntrinsic(cl.Child, catalog, effectiveCompatLevel, hasTf11042),
        ScaIsNull isNull => ScalarContainsNonParallelIntrinsic(isNull.Child, catalog, effectiveCompatLevel, hasTf11042),
        ScaAggFunc agg => agg.Argument is not null && ScalarContainsNonParallelIntrinsic(agg.Argument, catalog, effectiveCompatLevel, hasTf11042),
        ScaLike like => ScalarContainsNonParallelIntrinsic(like.Column, catalog, effectiveCompatLevel, hasTf11042)
            || ScalarContainsNonParallelIntrinsic(like.Pattern, catalog, effectiveCompatLevel, hasTf11042),
        ScaBetween btw => ScalarContainsNonParallelIntrinsic(btw.Column, catalog, effectiveCompatLevel, hasTf11042)
            || ScalarContainsNonParallelIntrinsic(btw.Low, catalog, effectiveCompatLevel, hasTf11042)
            || ScalarContainsNonParallelIntrinsic(btw.High, catalog, effectiveCompatLevel, hasTf11042),
        ScaInList inList => ScalarContainsNonParallelIntrinsic(inList.Column, catalog, effectiveCompatLevel, hasTf11042)
            || inList.Values.Any(v => ScalarContainsNonParallelIntrinsic(v, catalog, effectiveCompatLevel, hasTf11042)),
        ScaSubquery sub => (sub.LeftExpr is not null && ScalarContainsNonParallelIntrinsic(sub.LeftExpr, catalog, effectiveCompatLevel, hasTf11042))
            || TreeContainsNonParallelIntrinsic(sub.Subquery, catalog, effectiveCompatLevel, hasTf11042),
        ScaCase cs => cs.Branches.Any(b => ScalarContainsNonParallelIntrinsic(b.When, catalog, effectiveCompatLevel, hasTf11042)
                || ScalarContainsNonParallelIntrinsic(b.Then, catalog, effectiveCompatLevel, hasTf11042))
            || (cs.Else is not null && ScalarContainsNonParallelIntrinsic(cs.Else, catalog, effectiveCompatLevel, hasTf11042)),
        _ => false,
    };

    private static bool IsNonParallelIntrinsic(string functionName, int effectiveCompatLevel, bool hasTf11042) =>
        ForcedSerialScanner.NonParallelizableIntrinsicFunctionNames.Contains(functionName)
        || string.Equals(functionName, "@@TRANCOUNT", StringComparison.OrdinalIgnoreCase)
        || (string.Equals(functionName, "SESSION_CONTEXT", StringComparison.OrdinalIgnoreCase)
            && (effectiveCompatLevel < 150 || hasTf11042));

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
        var costReason = plan.Cost.SubtreeCost <= ctx.CostThresholdForParallelism
            ? EngineNonParallelReason.CostBelowThreshold
            : EngineNonParallelReason.None;
        var serialReason = nonParallelReason != EngineNonParallelReason.None ? nonParallelReason : costReason;
        var effectiveReason = isParallel ? EngineNonParallelReason.None : serialReason;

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

        return EngineMemoryGrantModel.ComputeTreeGrant(plan, ctx).DesiredMemoryKb;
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
                var pagesForCost = node.Details.IsSeek ? totalPages : Math.Max(1.0, Math.Ceiling(totalPages * frac));
                var newCost = OperatorCostModel.CostRangeScanOrSeek(
                    scaledRows,
                    totalRows,
                    pagesForCost,
                    node.Details.IsSeek,
                    effCtx);
                return node with
                {
                    EstimatedRows = scaledRows,
                    Cost = newCost,
                    ActiveRowGoal = activeGoal,
                };
            }

            case PhysicalOperatorKind.StreamAggregate when node.Children.Count == 1:
            {
                var child = node.Children[0];
                var childGoal = PhysicalProperties.CalculateChildRowGoal(child.EstimatedRows, node.EstimatedRows, activeGoal);
                var newChild = childGoal > 0.0 ? ApplyRowGoalCore(child, childGoal, ctx) : child;
                var outRows = Math.Min(node.EstimatedRows, activeGoal);
                var newCost = OperatorCostModel.CostStreamAggregate(
                    newChild.Cost,
                    newChild.EstimatedRows,
                    outRows,
                    node.Details.HasAggregateExpressions,
                    effCtx);
                return node with
                {
                    EstimatedRows = outRows,
                    Cost = newCost,
                    Children = [newChild],
                    ActiveRowGoal = activeGoal,
                };
            }

            case PhysicalOperatorKind.ParallelExchange when node.Children.Count == 1:
            {
                var child = node.Children[0];
                var childGoal = PhysicalProperties.CalculateChildRowGoal(child.EstimatedRows, node.EstimatedRows, activeGoal);
                var newChild = childGoal > 0.0 ? ApplyRowGoalCore(child, childGoal, ctx) : child;
                var outRows = Math.Min(node.EstimatedRows, activeGoal);
                var newCost = OperatorCostModel.CostExchange(
                    newChild.Cost,
                    outRows,
                    node.AverageRowBytes,
                    node.Details.ExchangeOutputColumns,
                    Math.Max(2, ctx.EffectiveDop),
                    new ExchangeOptions(
                        IsOrderPreserving: node.DeliveredOrder.Count > 0,
                        HashKeyColumns: node.Details.ExchangeHashKeyColumns,
                        HashKeyBytes: node.Details.ExchangeHashKeyBytes,
                        CompatibilityLevel: ctx.CompatibilityLevel));
                return node with
                {
                    EstimatedRows = outRows,
                    Cost = newCost,
                    Children = [newChild],
                    ActiveRowGoal = activeGoal,
                };
            }

            case PhysicalOperatorKind.HashJoin when node.Children.Count == 2:
            {
                var build = node.Children[0];
                var probe = node.Children[1];
                var joinKind = node.Details.JoinKind ?? JoinKind.Inner;
                var probeGoal = Rules.EngineAccessHelper.ResolveHashJoinProbeRowGoal(
                    joinKind,
                    probe.EstimatedRows,
                    node.EstimatedRows,
                    activeGoal,
                    node.Details.JoinWithoutResidual,
                    node.Details.OutputBitmapExponent);
                var newProbe = probeGoal > 0.0 ? ApplyRowGoalCore(probe, probeGoal, ctx) : probe;
                var outRows = Math.Min(node.EstimatedRows, activeGoal);
                var newCost = OperatorCostModel.CostHashJoin(
                    new JoinChildInput(build.Cost, build.EstimatedRows, build.AverageRowBytes),
                    new JoinChildInput(newProbe.Cost, probe.EstimatedRows, newProbe.AverageRowBytes),
                    node.EstimatedRows,
                    effCtx,
                    new HashJoinOptions(
                        HashKeyColumns: Math.Max(1, node.Details.JoinPredicates?.Count ?? node.Details.KeyColumnCount),
                        Kind: joinKind,
                        BatchMode: node.IsBatchMode,
                        PredicateUnits: node.Details.JoinPredicateUnits,
                        WithoutResidual: node.Details.JoinWithoutResidual,
                        BitmapExponent: node.Details.OutputBitmapExponent,
                        RowGoal: Rules.EngineAccessHelper.ResolveHashJoinRowGoal(
                            joinKind,
                            probe.EstimatedRows,
                            node.EstimatedRows,
                            activeGoal,
                            node.Details.JoinWithoutResidual,
                            node.Details.OutputBitmapExponent)));
                return node with
                {
                    EstimatedRows = outRows,
                    Cost = newCost,
                    Children = [build, newProbe],
                    ActiveRowGoal = activeGoal,
                };
            }

            case PhysicalOperatorKind.MergeJoin when node.Children.Count == 2:
            {
                var left = node.Children[0];
                var right = node.Children[1];
                var leftGoal = PhysicalProperties.CalculateChildRowGoal(left.EstimatedRows, node.EstimatedRows, activeGoal);
                var rightGoal = PhysicalProperties.CalculateChildRowGoal(right.EstimatedRows, node.EstimatedRows, activeGoal);
                var newLeft = leftGoal > 0.0 ? ApplyRowGoalCore(left, leftGoal, ctx) : left;
                var newRight = rightGoal > 0.0 ? ApplyRowGoalCore(right, rightGoal, ctx) : right;
                var outRows = Math.Min(node.EstimatedRows, activeGoal);
                var newCost = OperatorCostModel.CostMergeJoin(
                    new JoinChildInput(newLeft.Cost, newLeft.EstimatedRows, newLeft.AverageRowBytes),
                    new JoinChildInput(newRight.Cost, newRight.EstimatedRows, newRight.AverageRowBytes),
                    outRows,
                    effCtx,
                    new MergeJoinOptions(
                        Kind: node.Details.JoinKind ?? JoinKind.Inner,
                        IsManyToMany: node.Details.IsManyToMany,
                        LeftDistinct: node.Details.MergeLeftDistinct ?? newLeft.EstimatedRows,
                        RightDistinct: node.Details.MergeRightDistinct ?? newRight.EstimatedRows,
                        KeyColumnCount: node.Details.KeyColumnCount,
                        HasResidual: node.Details.HasResidual,
                        WithoutResidual: node.Details.JoinWithoutResidual,
                        PredicateUnits: node.Details.JoinPredicateUnits));
                return node with
                {
                    EstimatedRows = outRows,
                    Cost = newCost,
                    Children = [newLeft, newRight],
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
                var newInner = isSemi && inner.EstimatedRows > 1.0 ? ApplyRowGoalCore(inner, 1.0, ctx) : inner;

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
            case PhysicalOperatorKind.WindowAggregate when node.Children.Count == 1:
            {
                var child = node.Children[0];
                var childGoal = PhysicalProperties.CalculateChildRowGoal(child.EstimatedRows, node.EstimatedRows, activeGoal);
                var newChild = childGoal > 0.0 ? ApplyRowGoalCore(child, childGoal, ctx) : child;
                var newCost = OperatorCostModel.CostFilter(newChild.Cost, newChild.EstimatedRows, effCtx, outputRows: node.EstimatedRows);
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
                var offset = node.Details.Offset ?? 0L;
                var topGoal = node.Details.TopN.HasValue ? Math.Min(activeGoal, node.Details.TopN.Value) : activeGoal;
                var childGoal = topGoal > long.MaxValue - offset ? long.MaxValue : topGoal + offset;
                var newChild = ApplyRowGoalCore(child, childGoal, ctx);
                var newCost = OperatorCostModel.CostTop(newChild.Cost, topGoal, offset, effCtx);
                return node with
                {
                    EstimatedRows = topGoal,
                    Cost = newCost,
                    Children = [newChild],
                    ActiveRowGoal = topGoal,
                };
            }

            case PhysicalOperatorKind.Sort:
            case PhysicalOperatorKind.HashAggregate:
            case PhysicalOperatorKind.TableSpool:
                return node with
                {
                    EstimatedRows = Math.Min(node.EstimatedRows, activeGoal),
                    ActiveRowGoal = activeGoal,
                };

            default:
                return node with { ActiveRowGoal = activeGoal };
        }
    }

    private static bool IsAnyNodeParallel(PhysicalPlanNode node) =>
        node.IsParallel || node.Children.Any(IsAnyNodeParallel);
}
