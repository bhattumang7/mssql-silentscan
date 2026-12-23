using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class IndexStrategyPlanAssembler(IndexStrategyPlanInput input)
{
    public IndexStrategyPlanInput Input => input;

    private CostModelContext Context =>
        input.Parallel ? input.CostContext : input.CostContext with { EffectiveDop = 1 };

    public IndexStrategyPlanAssembly Assemble(IReadOnlyList<int> ordinals, bool defersResidual = false, bool defersLookup = false)
    {
        ArgumentNullException.ThrowIfNull(ordinals);

        var missing = input.RequiredColumns;
        var applied = new SortedSet<int>();
        IndexStrategyLogical? plan = null;
        var above = ColumnsAboveJoins(ordinals);
        var joinedColumns = ColRefSet.Empty;
        foreach (var ordinal in ordinals)
        {
            var candidate = Candidate(ordinal);
            var next = new IndexStrategyAccess(IndexPlan(ordinal, missing))
            {
                OrderedByLocator = OrderedByLocator(ordinal),
            };
            missing = missing.Except(candidate.Provides);
            applied.UnionWith(candidate.SeekConjuncts ?? Enumerable.Empty<int>());
            applied.UnionWith(candidate.ResidualConjuncts ?? Enumerable.Empty<int>());
            plan = plan is null
                ? next
                : new IndexStrategyJoinIdx(plan, next, LocatorEqualities(), input.Estimates.ConjunctRows(applied))
                {
                    BuildColumns = above?.Intersect(joinedColumns).Union(ColRefSet.From(input.LocatorColumns)),
                };
            joinedColumns = joinedColumns.Union(candidate.Provides);
        }

        if (plan is null)
        {
            throw new InvalidOperationException("No index to assemble a plan from.");
        }

        var needsLookup = false;
        if (!missing.IsEmpty)
        {
            if (defersLookup)
            {
                needsLookup = true;
            }
            else
            {
                plan = plan is IndexStrategyAccess access
                    ? new IndexStrategyAccess(Lookup(access.Node, ordinals[0]))
                    : new IndexStrategyFetch(plan);
            }
        }

        var remaining = Remaining(applied);
        ScalarOp? deferred = null;
        double? outerRows = null;
        if (remaining.Count > 0)
        {
            if (defersResidual)
            {
                deferred = Predicate(remaining, seekForm: false, out _);
                if (input.HasOuterExpression && deferred is not null)
                {
                    var outer = input.OuterJoinRows
                        ?? throw new NotSupportedException("The cardinality of the join with the outer expression is not available.");
                    outerRows = outer(Predicate(applied, seekForm: false, out _));
                }
            }
            else
            {
                var all = new SortedSet<int>(applied);
                all.UnionWith(remaining);
                var predicate = Predicate(remaining, seekForm: false, out _);
                var rows = input.Estimates.ConjunctRows(all);
                plan = plan is IndexStrategyAccess access
                    ? new IndexStrategyAccess(Residual(access.Node, predicate, rows))
                    : new IndexStrategySelect(plan, predicate, rows);
            }
        }

        return new IndexStrategyPlanAssembly(plan, Implement(plan, ordinals[0]))
        {
            DeferredResidual = deferred,
            NeedsLookup = needsLookup,
            OuterJoinRows = outerRows,
        };
    }

    private ColRefSet? ColumnsAboveJoins(IReadOnlyList<int> ordinals)
    {
        if (input.OutputColumns is not { } output)
        {
            return null;
        }

        var applied = new SortedSet<int>();
        foreach (var candidate in ordinals.Select(Candidate))
        {
            applied.UnionWith(candidate.SeekConjuncts ?? Enumerable.Empty<int>());
            applied.UnionWith(candidate.ResidualConjuncts ?? Enumerable.Empty<int>());
        }

        foreach (var position in Remaining(applied))
        {
            output = output.Union(input.Conjuncts[position].UsedColumns);
        }

        return output;
    }

    public PhysicalPlanNode Complete(
        PhysicalPlanNode union,
        ColRefSet missingColumns,
        IReadOnlySet<int> remaining,
        int baseOrdinal,
        double rows)
    {
        ArgumentNullException.ThrowIfNull(union);
        ArgumentNullException.ThrowIfNull(remaining);

        var predicate = Predicate(remaining, seekForm: false, out var used);
        var needed = missingColumns.Union(used.Except(ColRefSet.From(input.LocatorColumns)));
        var node = needed.IsEmpty ? union : Lookup(union, baseOrdinal);
        return predicate is null ? node : Filter(node, predicate, rows);
    }

    private PhysicalPlanNode? Implement(IndexStrategyLogical expression, int firstOrdinal)
    {
        switch (expression)
        {
            case IndexStrategyAccess access:
                return access.Node;

            case IndexStrategyJoinIdx join:
                var search = input.ImplementJoin
                    ?? throw new NotSupportedException("The memo search of an index join is not available.");
                return search(join);

            case IndexStrategyFetch fetch:
                return Implement(fetch.Input, firstOrdinal) is { } outer ? Lookup(outer, firstOrdinal) : null;

            case IndexStrategySelect select:
                return Implement(select.Input, firstOrdinal) is { } child ? Filter(child, select.Predicate, select.Rows) : null;

            default:
                throw new InvalidOperationException("Unknown index strategy expression.");
        }
    }

    public bool OrderedByLocator(int ordinal)
    {
        if (input.Indexes[ordinal].Index is not { } index || input.LocatorColumns.Count == 0)
        {
            return false;
        }

        var locator = input.LocatorColumns.Select(column => input.ColRefs.Get(column).BaseColumnName).ToList();
        if (index.KeyColumns.Count >= locator.Count
            && locator.Select((name, i) => string.Equals(name, index.KeyColumns[i], StringComparison.OrdinalIgnoreCase)).All(static same => same))
        {
            return true;
        }

        var bound = (Candidate(ordinal).SeekConjuncts ?? Enumerable.Empty<int>())
            .Select(position => input.Conjuncts[position].Predicate)
            .OfType<ScaComp>()
            .Where(static comparison => comparison.Operator == ComparisonOperator.Equal)
            .SelectMany(static comparison => comparison.UsedColRefs().ToList())
            .Select(column => input.ColRefs.Get(column).BaseColumnName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return index.KeyColumns.All(bound.Contains);
    }

    public PhysicalPlanNode IndexPlan(int ordinal, ColRefSet missingColumns)
    {
        var candidate = Candidate(ordinal);
        var index = input.Indexes[ordinal];
        var seek = candidate.SeekConjuncts;
        double? filteredOutput = index.FilteredRows is null ? null : candidate.SeekCardinality;
        var node = seek is null ? Scan(index, filteredOutput) : Seek(index, seek, filteredOutput);
        var needed = missingColumns;

        var residual = candidate.ResidualConjuncts is null ? null : new SortedSet<int>(candidate.ResidualConjuncts);
        var copied = false;
        if (residual is not null && candidate.CoveredConjuncts is { } covered)
        {
            residual.ExceptWith(covered);
            copied = true;
            if (residual.Count == 0)
            {
                residual = null;
            }
        }

        if (input.AppliedConjuncts is { Count: > 0 } done && residual is not null && seek is not null)
        {
            residual.ExceptWith(done);
            if (residual.Count == 0 && !copied)
            {
                residual = null;
            }
        }

        ScalarOp? predicate = null;
        if (residual is not null)
        {
            predicate = Predicate(residual, seekForm: false, out var used);
            needed = needed.Union(used);
        }

        if (needed.ToList().Exists(column => !index.IndexColumns.Contains(column)
            && candidate.Provides.Contains(column)
            && input.ComputedColumns.Contains(column)))
        {
            node = node with { Cost = OperatorCostModel.CostComputeScalar(node.Cost, node.EstimatedRows, Context) };
        }

        if (residual is null)
        {
            return node;
        }

        var all = new SortedSet<int>(seek ?? Enumerable.Empty<int>());
        all.UnionWith(index.FilteredRows is null ? residual : candidate.ResidualConjuncts ?? residual);
        return Residual(node, predicate, input.Estimates.ConjunctRows(all));
    }

    public ScalarOp? Predicate(IReadOnlySet<int> conjuncts, bool seekForm, out ColRefSet usedColumns)
    {
        ArgumentNullException.ThrowIfNull(conjuncts);

        usedColumns = ColRefSet.Empty;
        var parts = new List<ScalarOp>();
        for (var i = 0; i < input.Conjuncts.Count; i++)
        {
            if (!conjuncts.Contains(i))
            {
                continue;
            }

            var conjunct = input.Conjuncts[i];
            var expression = (seekForm ? conjunct.SeekForm : null)
                ?? conjunct.Predicate
                ?? throw new NotSupportedException($"Conjunct {i} has no scalar expression.");
            if (expression is ScaLogical { Operator: LogicalBoolOp.And } and)
            {
                parts.AddRange(and.Children);
            }
            else
            {
                parts.Add(expression);
            }

            usedColumns = usedColumns.Union(conjunct.UsedColumns);
        }

        return parts.Count switch
        {
            0 => null,
            1 => parts[0],
            _ => new ScaLogical(LogicalBoolOp.And, EquatableList.From(parts)),
        };
    }

    private IndexStrategyCoveringCandidate Candidate(int ordinal) =>
        input.Candidates[ordinal]
        ?? throw new InvalidOperationException($"Index {ordinal} has no strategy.");

    private SortedSet<int> Remaining(SortedSet<int> applied)
    {
        var remaining = input.ConjunctsToApply is { Count: > 0 } listed
            ? new SortedSet<int>(listed)
            : new SortedSet<int>(Enumerable.Range(0, input.Conjuncts.Count));
        remaining.ExceptWith(applied);
        if (input.ConjunctLimit is { } limit)
        {
            remaining.IntersectWith(limit);
        }

        return remaining;
    }

    private PhysicalPlanNode Scan(IndexStrategyPlanIndex index, double? filteredOutput)
    {
        var estimates = input.Estimates;
        var catalog = index.Index;
        var pages = catalog is null
            ? estimates.TablePages
            : EngineAccessHelper.EstimateIndexPages(input.Table, catalog, estimates.TablePages);
        var kind = PhysicalOperatorKind.TableScan;
        var label = "Table Scan";
        var name = input.Table.QualifiedName;
        if (catalog is not null)
        {
            kind = catalog.IsClustered ? PhysicalOperatorKind.ClusteredIndexScan : PhysicalOperatorKind.IndexScan;
            label = catalog.IsClustered ? "Clustered Index Scan" : "Index Scan";
            name = catalog.Name ?? name;
        }

        return new PhysicalPlanNode(
            kind,
            $"{label} ({name})",
            filteredOutput ?? estimates.TableRows,
            estimates.AverageRowBytes,
            Access(index.FilteredRows ?? estimates.TableRows, pages, estimates.TableRows, isSeek: index.FilteredRows is not null),
            [],
            new PhysicalPlanMetadata(input.Table, catalog))
        {
            IsParallel = input.Parallel,
            DeliveredOrder = Order(catalog),
        };
    }

    private PhysicalPlanNode Seek(IndexStrategyPlanIndex index, IReadOnlySet<int> conjuncts, double? filteredOutput)
    {
        var estimates = input.Estimates;
        var catalog = index.Index
            ?? throw new InvalidOperationException("A seek needs an index.");
        var rows = filteredOutput ?? estimates.ConjunctRows(conjuncts);
        var predicate = Predicate(conjuncts, seekForm: true, out _);
        var pages = EngineAccessHelper.EstimateIndexPages(input.Table, catalog, estimates.TablePages);
        return new PhysicalPlanNode(
            catalog.IsClustered ? PhysicalOperatorKind.ClusteredIndexSeek : PhysicalOperatorKind.IndexSeek,
            $"{(catalog.IsClustered ? "Clustered Index Seek" : "Index Seek")} ({catalog.Name ?? input.Table.QualifiedName})",
            rows,
            estimates.AverageRowBytes,
            Access(rows, pages, estimates.TableRows, isSeek: true),
            [],
            new PhysicalPlanMetadata(input.Table, catalog)
            {
                IsSeek = true,
                SeekPredicate = predicate is null ? null : EngineCardinalityBridge.ToFilterPredicate(predicate, input.ColRefs, keepExpressions: true),
            })
        {
            IsParallel = input.Parallel,
            DeliveredOrder = Order(catalog),
        };
    }

    private static List<SortKey> Order(CatalogIndex? index) =>
        index is null
            ? []
            : index.KeyColumns
                .Select((name, i) => new SortKey(name, i < index.KeyColumnIsDescending.Count && index.KeyColumnIsDescending[i]))
                .ToList();

    private PhysicalPlanNode Residual(PhysicalPlanNode access, ScalarOp? predicate, double rows)
    {
        if (predicate is null
            || access.Details.Predicate is not null
            || access.Details.ResidualPredicate is not null
            || access.Kind is not (PhysicalOperatorKind.IndexSeek
                or PhysicalOperatorKind.ClusteredIndexSeek
                or PhysicalOperatorKind.IndexScan
                or PhysicalOperatorKind.ClusteredIndexScan
                or PhysicalOperatorKind.TableScan))
        {
            return Filter(access, predicate, rows);
        }

        var conjuncts = ScalarOp.FlattenConjuncts(predicate).ToList();
        var pushable = conjuncts.Where(conjunct => NonSargablePredicatePush.CanPush(conjunct, input.ColRefs)).ToList();
        if (pushable.Count == 0)
        {
            return Filter(access, predicate, rows);
        }

        var inside = Conjunction(pushable);
        var pushed = EngineCardinalityBridge.ToFilterPredicate(inside, input.ColRefs, keepExpressions: true);
        var seeks = access.Kind is PhysicalOperatorKind.IndexSeek or PhysicalOperatorKind.ClusteredIndexSeek;
        var charged = WithResidual(access, inside, rows);
        var details = access.Details with { PushedFilterCost = charged.SubtreeCost - access.Cost.SubtreeCost };
        var node = access with
        {
            EstimatedRows = rows,
            Cost = charged,
            Metadata = seeks
                ? details with { ResidualPredicate = pushed, ResidualCoveredByIndex = true }
                : details with { Predicate = pushed },
        };
        return pushable.Count == conjuncts.Count
            ? node
            : Filter(node, Conjunction(conjuncts.Except(pushable).ToList()), rows);
    }

    private static ScalarOp Conjunction(List<ScalarOp> parts) =>
        parts.Count == 1 ? parts[0] : new ScaLogical(LogicalBoolOp.And, EquatableList.From(parts));

    private OperatorCost WithResidual(PhysicalPlanNode access, ScalarOp residual, double rows)
    {
        var cost = access.Cost;
        if (input.Parallel && cost.Lines is null && ScanPredicateCost.TryUnits(residual) is { } perThread)
        {
            var cpu = ScanPredicateCost.PerExecutionCpu(access.EstimatedRows, perThread) / Math.Max(1, Context.EffectiveDop);
            return cost with { SubtreeCost = cost.SubtreeCost + cpu };
        }

        if (cost.Lines is not { } lines || lines.WithCard(rows) is not { } counted)
        {
            return cost;
        }

        var charged = ScanPredicateCost.TryUnits(residual) is { } units
            ? counted.WithPredicateCpu(ScanPredicateCost.PerExecutionCpu(lines.RowsRead, units))
            : counted;
        if (charged is null)
        {
            return cost with { Lines = counted };
        }

        var filtering = charged.InitialAtGoal(0.0) - charged.Displayed().InitialAtGoal(0.0);
        return cost with { SubtreeCost = cost.SubtreeCost + filtering, Lines = charged };
    }

    private OperatorCost Access(double rows, double pages, double tableRows, bool isSeek)
    {
        var cost = OperatorCostModel.CostRangeScanOrSeek(rows, tableRows, pages, isSeek, Context);
        if (Context.EffectiveDop > 1)
        {
            return cost;
        }

        var vectors = IndexSeekCostModel.Vectors(rows, tableRows, pages, double.MaxValue, Context.EstimatedPagesCached, null, 1.0);
        return HeapScanCostModel.ToOperatorCost(vectors, rows, pages, rows, 0.0);
    }

    private PhysicalPlanNode Filter(PhysicalPlanNode child, ScalarOp? predicate, double rows) =>
        new(
            PhysicalOperatorKind.Filter,
            "Filter",
            rows,
            child.AverageRowBytes,
            FilterCost(child, predicate, rows),
            [child],
            new PhysicalPlanMetadata
            {
                Predicate = predicate is null ? null : EngineCardinalityBridge.ToFilterPredicate(predicate, input.ColRefs, keepExpressions: true),
            })
        {
            IsParallel = input.Parallel,
            DeliveredOrder = child.DeliveredOrder,
        };

    private OperatorCost FilterCost(PhysicalPlanNode child, ScalarOp? predicate, double rows) =>
        predicate is not null && ScanPredicateCost.TryUnits(predicate) is { } units
            ? OperatorCostModel.CostFilter(child.Cost, child.EstimatedRows, Context, units, rows)
            : OperatorCostModel.CostFilter(child.Cost, child.EstimatedRows, Context, outputRows: rows);

    private EquatableList<JoinColPredicate> LocatorEqualities()
    {
        var nonNull = input.NonNullJoinColumns
            ?? throw new NotSupportedException("The nullability of the locator columns is not available.");
        return EquatableList.From(input.LocatorColumns
            .Skip(input.SkipsFirstLocatorColumn ? 1 : 0)
            .Select(column => new JoinColPredicate(column, column, ComparisonOperator.Equal, !nonNull.Contains(column)))
            .ToList());
    }

    private PhysicalPlanNode Lookup(PhysicalPlanNode outer, int ordinal)
    {
        var rows = outer.EstimatedRows;
        var outerCost = outer.Cost.SubtreeCost;
        var outerLines = outer.Cost.Lines
            ?? OptCostLines.FromTotals(outerCost, outerCost, outerCost, outerCost, outerCost, outerCost, rows, CpuIo.Zero);
        var counts = CorrelatedExecutionModel.EstimateRebindsAndRewinds(rows, rows, rows, false, 0.0);
        var info = LoopJoinCostModel.CalcCachedInfo(outerLines.Card, 1.0, JoinKind.Inner, rows, false, counts, 0.0, null, rows)
            ?? throw new NotSupportedException("The lookup join has no cost.");
        var child = LoopJoinChildContext.Inner(new LoopJoinContext(), info, isApply: true);
        var goal = new InnerExecutionGoal(0.0, child.GoalRewinds, child.GoalRebinds, false, child.Executions, child.ExecutionRows);
        var pages = input.Estimates.TablePages;
        var vectors = IndexSeekCostModel.Vectors(
            1.0,
            input.Estimates.TableRows,
            pages,
            double.MaxValue,
            Context.EstimatedPagesCached,
            goal,
            1.0);
        var inner = HeapScanCostModel.ToOperatorCost(vectors, 1.0, pages, 1.0, 0.0);
        var innerLines = inner.Lines
            ?? throw new NotSupportedException("The lookup has no cost lines.");
        var joined = LoopJoinCostModel.Combine(
            outerLines,
            innerLines,
            JoinKind.Inner,
            rows,
            0,
            outer.Cost.MemoryGrantKb,
            inner.MemoryGrantKb,
            outer.Cost.SpillIoCost,
            inner.SpillIoCost,
            outer.Cost.EffectiveSubtreeIoCost,
            inner.EffectiveSubtreeIoCost,
            counts)
            ?? throw new NotSupportedException("The lookup join has no cost.");
        var shown = inner with
        {
            SubtreeCost = innerLines.Displayed().TotalToGoal(info.InnerRowGoal, info.RewindsAtGoal, info.RebindsAtGoal),
        };
        return new PhysicalPlanNode(
            PhysicalOperatorKind.NestedLoopsJoin,
            "Nested Loops (Inner Join)",
            rows,
            outer.AverageRowBytes,
            joined.Cost,
            [outer, EngineAccessHelper.CreateLookupNode(input.Table, rows, outer.AverageRowBytes, shown)],
            new PhysicalPlanMetadata(input.Table, input.Indexes[ordinal].Index, JoinKind.Inner))
        {
            IsParallel = input.Parallel,
            DeliveredOrder = outer.DeliveredOrder,
        };
    }
}
