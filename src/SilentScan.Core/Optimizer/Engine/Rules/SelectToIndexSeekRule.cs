using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class SelectToIndexSeekRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "SelectToIndexSeek";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.TrivialPlan | EngineStages.AllSearch;

    public Action<IndexStrategyState>? StrategyBuilt { get; set; }

    public Action<IndexStrategyDriverResult>? PlansBuilt { get; set; }

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is not RelSelect select || !EngineImplementationPromise.ContainsSubquery(select.Predicate)
            ? EngineImplementationPromise.IndexStrategy
            : EngineImplementationPromise.SelectToFilter(expr, context);

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelSelect && expr.ChildGroupIds.Count == 1;

    public static IndexStrategyDriverResult? BuildPlans(EngineGroupExpr expr, EngineRuleContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (StrategyInput(expr, context) is not { } input)
        {
            return null;
        }

        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };
        return IndexStrategyDriver.Run(new IndexStrategyDriverInput(input, ctx, context.Group.AverageRowBytes)
        {
            Parallel = parallel,
            ImplementJoin = new IndexStrategyJoinSearch(context, expr.ChildGroupIds[0]).Implement,
            OutputColumns = context.Memo.ColumnsRequiredFrom(context.Group.GroupId),
            Union = new IndexStrategyUnionSearch(context, expr.ChildGroupIds[0]),
        });
    }

    public static IEnumerable<EngineSubstitute> ForcedIntersectionSubstitutes(EngineGroupExpr expr, EngineRuleContext context)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(context);
        var get = (RelGet)expr.Op;
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        try
        {
            var input = IndexStrategyInputFactory.TryCreate(new IndexStrategyFactoryRequest(
                context.Group,
                context.Memo.ColRefs,
                [],
                get.OutputCols,
                IndexStrategyInputFactory.Context(context.CeOptions, context.Memo.Catalog))
            {
                CeOptions = context.CeOptions,
                Selectivity = context.Group.EstimatedRows,
                OutputColumns = context.Memo.ColumnsRequiredFrom(context.Group.GroupId),
            });
            if (input is null)
            {
                context.Memo.ColRefs.SearchDeclined = true;
                return [];
            }

            var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };
            var driver = IndexStrategyDriver.Run(new IndexStrategyDriverInput(input, ctx, context.Group.AverageRowBytes)
            {
                Parallel = parallel,
                ImplementJoin = new IndexStrategyJoinSearch(context, context.Group.GroupId).Implement,
                OutputColumns = context.Memo.ColumnsRequiredFrom(context.Group.GroupId),
            });
            return [.. DriverSubstitutes(driver, ColRefSet.Empty, get, context, parallel)];
        }
        catch (Exception exception) when (exception is NotSupportedException or UnmodeledEstimateException)
        {
            context.Memo.ColRefs.SearchDeclined = true;
            return [];
        }
    }

    public static bool DriverCovers(EngineGroupExpr expr, EngineRuleContext context) =>
        TryBuildPlans(expr, context) is { Unsupported: null };

    private static IndexStrategyDriverResult? TryBuildPlans(EngineGroupExpr expr, EngineRuleContext context)
    {
        try
        {
            return BuildPlans(expr, context);
        }
        catch (Exception exception) when (exception is NotSupportedException or UnmodeledEstimateException)
        {
            context.Memo.ColRefs.SearchDeclined = true;
            return new IndexStrategyDriverResult(null, [], exception.Message);
        }
    }

    public static IndexStrategyState? BuildStrategy(EngineGroupExpr expr, EngineRuleContext context) =>
        StrategyInput(expr, context) is { } input ? IndexStrategyConstructor.Construct(input) : null;

    private static IndexStrategyConstructorInput? StrategyInput(EngineGroupExpr expr, EngineRuleContext context)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(context);

        var sel = (RelSelect)expr.Op;
        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        if (childGroup.Expressions.Select(static child => child.Op).OfType<RelGet>().FirstOrDefault() is not { } get)
        {
            return null;
        }

        var input = IndexStrategyInputFactory.TryCreate(new IndexStrategyFactoryRequest(
            childGroup,
            context.Memo.ColRefs,
            [sel.Predicate],
            get.OutputCols,
            IndexStrategyInputFactory.Context(context.CeOptions, context.Memo.Catalog))
        {
            CeOptions = context.CeOptions,
            Selectivity = context.Group.EstimatedRows,
            OutputColumns = context.Memo.ColumnsRequiredFrom(context.Group.GroupId),
        });
        context.Memo.ColRefs.SearchDeclined |= input is null || SeeksThroughUnportedComputedMatch(sel.Predicate, get, context);
        return input;
    }

    private static bool SeeksThroughUnportedComputedMatch(ScalarOp predicate, RelGet get, EngineRuleContext context)
    {
        if (get.TableHints is not { } hints || (!hints.ForceSeek && hints.ForcedIndexes is not { Count: > 0 }))
        {
            return false;
        }

        var keys = get.Table.Indexes.SelectMany(static index => index.KeyColumns).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var columns = get.ColumnBindings.ToDictionary(
            static binding => binding.ColumnName,
            static binding => binding.ColRef,
            StringComparer.OrdinalIgnoreCase);
        List<ScalarOp>? nodes = null;
        foreach (var column in get.Table.Columns.Where(column => column.IsComputed && keys.Contains(column.Name)))
        {
            if (BindDefinition(column.ComputedDefinitionText, columns, context.Memo.ColRefs) is not { } definition)
            {
                return true;
            }

            nodes ??= [.. Nodes(predicate)];
            if (nodes.Contains(definition.Expression)
                && (context.Memo.ColRefs.CompiledInModule || !definition.HasLiteral))
            {
                return true;
            }
        }

        return false;
    }

    private static (ScalarOp Expression, bool HasLiteral)? BindDefinition(
        string? definition,
        Dictionary<string, ColRefId> columns,
        ColRefTable colRefs)
    {
        if (definition is null
            || SqlScriptParser.ParseText("computed column", $"SELECT 1 WHERE ({definition}) = 0;") is not { Errors.Count: 0, Fragment: TSqlScript script }
            || script.Batches[0].Statements[0] is not SelectStatement { QueryExpression: QuerySpecification { WhereClause.SearchCondition: { } condition } })
        {
            return null;
        }

        if (SqlAlgebrizer.BindStandaloneFilter(condition, columns, colRefs) is not ScaComp comparison)
        {
            return null;
        }

        var expression = comparison.Left;
        while (expression is ScaConvert { IsImplicit: true } convert)
        {
            expression = convert.Child;
        }

        return (expression, Nodes(expression).OfType<ScaConst>().Any());
    }

    private static IEnumerable<ScalarOp> Nodes(ScalarOp node)
    {
        yield return node;
        foreach (var child in Operands(node).SelectMany(Nodes))
        {
            yield return child;
        }
    }

    private static IEnumerable<ScalarOp> Operands(ScalarOp node) => node switch
    {
        ScaConvert c => [c.Child],
        ScaComp c => [c.Left, c.Right],
        ScaIsNull n => [n.Child],
        ScaLogical l => l.Children,
        ScaArithmetic a => [a.Left, a.Right],
        ScaIntrinsic i => i.Arguments,
        ScaCase c => c.Branches.SelectMany(static b => new[] { b.When, b.Then }).Concat(c.Else is null ? [] : [c.Else]),
        ScaCollate c => [c.Child],
        ScaInList l => new[] { l.Column }.Concat(l.Values),
        ScaLike l => [l.Column, l.Pattern],
        ScaBetween b => [b.Column, b.Low, b.High],
        _ => [],
    };

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (StrategyBuilt is { } built && BuildStrategy(expr, context) is { } strategy)
        {
            built(strategy);
        }

        var driver = TryBuildPlans(expr, context);
        if (driver is not null)
        {
            PlansBuilt?.Invoke(driver);
        }

        var supported = driver is { Unsupported: null } or { Solutions.Count: > 0 };

        var sel = (RelSelect)expr.Op;
        var childId = expr.ChildGroupIds[0];
        var childGroup = context.Memo.GetGroup(childId);
        var group = context.Group;
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };

        var getExpr = childGroup.Expressions.FirstOrDefault(e => e.Op is RelGet);
        var forceSeek = (getExpr?.Op as RelGet)?.TableHints?.ForceSeek == true;
        var intersects = (getExpr?.Op as RelGet)?.TableHints?.Resolved is { Indexes.Count: > 1 } && driver is { Solutions.Count: > 0 };

        if (!forceSeek && !intersects)
        {
            var childGoal = context.RequiredProperties.RowGoal > 0.0
                ? PhysicalProperties.CalculateChildRowGoal(childGroup.EstimatedRows, group.EstimatedRows, context.RequiredProperties.RowGoal)
                : 0.0;
            var unbound = !childGroup.Properties.OuterRefs.IsEmpty;
            var childPlan = context.OptimizeChild(
                childId,
                context.PassBitmaps(context.ForInput(new RequiredProperties(
                    context.RequiredProperties.RequiredOrder,
                    parallel,
                    childGoal,
                    PreferBatchMode: context.RequiredProperties.PreferBatchMode,
                    Context: LoopJoinChildContext.Rebind(context.RequiredProperties.Context, unbound)), PhysicalOperatorKind.Filter)));
            if (childPlan is not null)
            {
                var filterInRows = childGoal > 0.0 && childGoal < childGroup.EstimatedRows
                    ? childGoal
                    : childGroup.EstimatedRows;
                var pushable = !supported || NonSargablePredicatePush.CanPush(sel.Predicate, context.Memo.ColRefs);
                var foldsIntoScan = childPlan.Node.Kind is PhysicalOperatorKind.ClusteredIndexScan
                    or PhysicalOperatorKind.TableScan
                    or PhysicalOperatorKind.IndexScan
                    && childPlan.Node.Details.Predicate is null
                    && pushable;
                var units = ScanPredicateCost.TryUnits(sel.Predicate);
                var predicateUnits = foldsIntoScan && childGoal <= 0.0 ? units : null;
                var baseLines = childPlan.Node.Cost.Lines
                    ?? (supported && predicateUnits is not null && !parallel ? ScanLines(childPlan.Node, childGroup, ctx) : null);
                var foldedLines = predicateUnits is { } folded && baseLines is not null
                    ? baseLines.WithCard(group.EstimatedRows)?.WithPredicateCpu(ScanPredicateCost.PerExecutionCpu(baseLines.RowsRead, folded))
                    : null;
                var filterCost = foldedLines is not null
                    ? childPlan.Node.Cost with { SubtreeCost = foldedLines.InitialAtGoal(0.0), Lines = foldedLines }
                    : FilterCost(childPlan.Node.Cost, units, (filterInRows, group.EstimatedRows), ctx, unbound);
                var pushedCost = foldedLines is not null
                    ? filterCost.SubtreeCost - foldedLines.Displayed().InitialAtGoal(0.0)
                    : filterCost.SubtreeCost - childPlan.Node.Cost.SubtreeCost;
                var filterPred = EngineCardinalityBridge.ToFilterPredicate(sel.Predicate, context.Memo.ColRefs);
                var selEqBound = EngineAccessHelper.ExtractEqualityBoundColumns(sel.Predicate, childGroup.Properties.OutputCols);
                var mergedEqBound = childPlan.EqualityBound.Union(selEqBound);
                HashSet<string>? mergedEqNames = null;
                if (childPlan.Node.EqualityBoundColumns is not null || !mergedEqBound.IsEmpty)
                {
                    mergedEqNames = new HashSet<string>(
                        childPlan.Node.EqualityBoundColumns ?? Enumerable.Empty<string>(),
                        StringComparer.OrdinalIgnoreCase);
                    foreach (var id in selEqBound.ToList())
                    {
                        mergedEqNames.Add(context.Memo.ColRefs.Get(id).BaseColumnName ?? context.Memo.ColRefs.Get(id).DebugName);
                    }
                }

                var filterNode = childPlan.Node.Kind is PhysicalOperatorKind.ClusteredIndexScan
                    or PhysicalOperatorKind.TableScan
                    or PhysicalOperatorKind.IndexScan
                    && childPlan.Node.Details.Predicate is null
                    && pushable
                    ? new PhysicalPlanNode(
                        childPlan.Node.Kind,
                        childPlan.Node.Description,
                        group.EstimatedRows,
                        childPlan.Node.AverageRowBytes,
                        filterCost,
                        childPlan.Node.Children,
                        childPlan.Node.Details with
                        {
                            Predicate = filterPred,
                            PushedFilterCost = pushedCost,
                            HeapScanAlternate = foldedLines is not null ? WithFoldedCard(childPlan.Node.Details.HeapScanAlternate, group.EstimatedRows, predicateUnits!.Value) : childPlan.Node.Details.HeapScanAlternate,
                        })
                    {
                        IsParallel = childPlan.Node.IsParallel,
                        IsBatchMode = childPlan.Node.IsBatchMode,
                        ActiveRowGoal = childPlan.Node.ActiveRowGoal,
                        DeliveredOrder = childPlan.Node.DeliveredOrder,
                        EqualityBoundColumns = mergedEqNames,
                    }
                    : new PhysicalPlanNode(
                        PhysicalOperatorKind.Filter,
                        "Filter",
                        group.EstimatedRows,
                        group.AverageRowBytes,
                        filterCost,
                        [childPlan.Node],
                        new PhysicalPlanMetadata() { Predicate = filterPred })
                    {
                        IsParallel = parallel,
                        EqualityBoundColumns = mergedEqNames,
                    };
                yield return EngineSubstitute.FromPhysical(
                    childPlan with { Node = filterNode, EqualityBound = mergedEqBound });
            }
        }

        if (supported && driver is not null)
        {
            var driverGet = childGroup.Expressions.Select(static child => child.Op).OfType<RelGet>().First();
            var equalityBound = EngineAccessHelper.ExtractEqualityBoundColumns(sel.Predicate, childGroup.Properties.OutputCols);
            foreach (var substitute in DriverSubstitutes(driver, equalityBound, driverGet, context, parallel))
            {
                yield return substitute;
            }

            yield break;
        }

        if (!EngineAccessHelper.TryBuildSeekRuleContext(expr, context, out var seekCtx))
        {
            yield break;
        }

        var get = seekCtx.Get;
        foreach (var index in get.Table.Indexes)
        {
            if (index.IsFiltered
                || !EngineAccessHelper.IsBTreeIndex(index)
                || index.KeyColumns.Count == 0
                || !EngineAccessHelper.IsIndexAllowedByHints(index, get.TableHints))
            {
                continue;
            }

            if (EngineAccessHelper.TryBuildIndexSeekDeliveredPlan(index, seekCtx, get.OutputCols, context) is { } delivered)
            {
                yield return EngineSubstitute.FromPhysical(
                    delivered with { Node = UnderRowGoal(delivered.Node, context.RequiredProperties.RowGoal) });
            }
        }
    }

    private static IEnumerable<EngineSubstitute> DriverSubstitutes(
        IndexStrategyDriverResult driver,
        ColRefSet equalityBound,
        RelGet get,
        EngineRuleContext context,
        bool parallel)
    {
        foreach (var solution in driver.Solutions.Select(static solution => solution.Plan).OfType<PhysicalPlanNode>())
        {
            var plan = UnderRowGoal(WithTableScanShape(solution, context.CostContext.EstimatedPagesCached), context.RequiredProperties.RowGoal);
            var index = AccessIndex(plan);
            var order = index is null
                ? EquatableList<ColRefSortKey>.Empty
                : EngineAccessHelper.GetIndexOrder(index, get.ColumnBindings);
            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(plan, order, equalityBound, parallel, IsBatchMode: false));
        }
    }

    internal static PhysicalPlanNode UnderRowGoal(PhysicalPlanNode plan, double rowGoal)
    {
        if (rowGoal <= 0.0 || rowGoal >= plan.EstimatedRows || plan.Cost.Lines is not { } lines)
        {
            return plan;
        }

        var saved = lines.InitialAtGoal(0.0) - lines.InitialAtGoal(rowGoal);
        return plan with
        {
            Cost = plan.Cost with { SubtreeCost = plan.Cost.SubtreeCost - saved },
            ActiveRowGoal = rowGoal,
        };
    }

    private static OperatorCost FilterCost(
        OperatorCost child,
        double? units,
        (double Input, double Output) rows,
        CostModelContext ctx,
        bool unbound) =>
        units is { } filtering
            ? OperatorCostModel.CostFilter(child, rows.Input, ctx, filtering, rows.Output, unbound)
            : OperatorCostModel.CostFilter(child, rows.Input, ctx, outputRows: rows.Output, childHasUnboundParameters: unbound);

    private static PhysicalPlanNode WithTableScanShape(PhysicalPlanNode plan, double cachedPages)
    {
        if (plan.Kind != PhysicalOperatorKind.TableScan || plan.IsParallel || plan.Cost.Lines is not { } range)
        {
            return plan;
        }

        var vectors = HeapScanCostModel.TableScanVectors(range.RowsRead, range.Pages, cachedPages);
        var shaped = HeapScanCostModel.ToOperatorCost(vectors, range.RowsRead, range.Pages, range.Card, 0.0);
        var lines = shaped.Lines!.WithPredicateCpu(range.PredicateCpu) ?? shaped.Lines!;
        var alternate = plan with
        {
            Cost = shaped with { SubtreeCost = lines.InitialAtGoal(0.0), Lines = lines },
            Metadata = plan.Details with { PushedFilterCost = lines.InitialAtGoal(0.0) - lines.Displayed().InitialAtGoal(0.0) },
        };
        return plan with { Metadata = plan.Details with { HeapScanAlternate = alternate } };
    }

    private static CatalogIndex? AccessIndex(PhysicalPlanNode node) =>
        node.Kind is PhysicalOperatorKind.HashJoin
            or PhysicalOperatorKind.MergeJoin
            or PhysicalOperatorKind.Concatenation
            or PhysicalOperatorKind.StreamAggregate
            or PhysicalOperatorKind.HashAggregate
            or PhysicalOperatorKind.Sort
            ? null
            : node.Children.Count == 0 ? node.Details.Index : AccessIndex(node.Children[0]);

    private static OptCostLines? ScanLines(PhysicalPlanNode scan, EngineGroup tableGroup, CostModelContext ctx)
    {
        if (scan.Details is not { Table: { } table, Index: { } index })
        {
            return null;
        }

        var rows = Math.Max(1.0, tableGroup.BaseRows);
        var pages = Math.Max(1.0, EngineAccessHelper.EstimateIndexPages(table, index, EngineAccessHelper.EstimateTablePages(table, rows)));
        var vectors = IndexSeekCostModel.Vectors(rows, rows, pages, double.MaxValue, ctx.EstimatedPagesCached, null, 1.0);
        return HeapScanCostModel.ToOperatorCost(vectors, rows, pages, rows, 0.0).Lines;
    }

    private static PhysicalPlanNode? WithFoldedCard(PhysicalPlanNode? alternate, double rows, double predicateUnits)
    {
        if (alternate?.Cost.Lines is not { } baseLines)
        {
            return alternate;
        }

        var lines = baseLines.WithCard(rows)?.WithPredicateCpu(ScanPredicateCost.PerExecutionCpu(baseLines.RowsRead, predicateUnits));
        if (lines is null)
        {
            return alternate;
        }

        return alternate with
        {
            EstimatedRows = rows,
            Cost = alternate.Cost with { SubtreeCost = lines.InitialAtGoal(0.0), Lines = lines },
            Metadata = alternate.Details with { PushedFilterCost = lines.InitialAtGoal(0.0) - lines.Displayed().InitialAtGoal(0.0) },
        };
    }
}
