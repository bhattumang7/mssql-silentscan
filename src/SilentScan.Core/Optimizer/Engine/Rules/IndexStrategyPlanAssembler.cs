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
                : new IndexStrategyJoinIdx(plan, next, LocatorEqualities(), input.Estimates.ConjunctRows(applied));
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
                if (!defersResidual && plan is IndexStrategyAccess below)
                {
                    plan = CoveredBelowLookup(below, ordinals[0], applied);
                }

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

        return new IndexStrategyPlanAssembly(plan, Implement(plan, ordinals[0]).Node)
        {
            DeferredResidual = deferred,
            NeedsLookup = needsLookup,
            OuterJoinRows = outerRows,
        };
    }

    private IndexStrategyAccess CoveredBelowLookup(IndexStrategyAccess access, int ordinal, SortedSet<int> applied)
    {
        if (Candidate(ordinal).CoveredConjuncts is not { } covered)
        {
            return access;
        }

        var below = Remaining(applied);
        below.IntersectWith(covered);
        if (below.Count == 0)
        {
            return access;
        }

        applied.UnionWith(below);
        var predicate = Predicate(below, seekForm: false, out _);
        return new IndexStrategyAccess(Residual(access.Node, predicate, input.Estimates.ConjunctRows(applied)))
        {
            OrderedByLocator = access.OrderedByLocator,
        };
    }

    private (PhysicalPlanNode Node, bool Ordered) Implement(IndexStrategyLogical expression, int firstOrdinal)
    {
        switch (expression)
        {
            case IndexStrategyAccess access:
                return (access.Node, access.OrderedByLocator);

            case IndexStrategyJoinIdx join:
                return ImplementJoin(join, Implement(join.Left, firstOrdinal), Implement(join.Right, firstOrdinal));

            case IndexStrategyFetch fetch:
                return (Lookup(Implement(fetch.Input, firstOrdinal).Node, firstOrdinal), false);

            case IndexStrategySelect select:
                var (child, ordered) = Implement(select.Input, firstOrdinal);
                return (Filter(child, select.Predicate, select.Rows), ordered);

            default:
                throw new InvalidOperationException("Unknown index strategy expression.");
        }
    }

    private (PhysicalPlanNode Node, bool Ordered) ImplementJoin(
        IndexStrategyJoinIdx join,
        (PhysicalPlanNode Node, bool Ordered) left,
        (PhysicalPlanNode Node, bool Ordered) right)
    {
        var predicates = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, input.ColRefs);
        var hash = JoinNode(
            PhysicalOperatorKind.HashJoin,
            "Hash Match (Inner Join)",
            join.Rows,
            OperatorCostModel.CostHashJoin(
                Child(left.Node),
                Child(right.Node),
                join.Rows,
                Context,
                new HashJoinOptions(HashKeyColumns: join.Predicates.Count, BuildKeysDistinct: true)),
            [left.Node, right.Node],
            predicates);
        var sortedLeft = left.Ordered ? left.Node : Sorted(left.Node);
        var sortedRight = right.Ordered ? right.Node : Sorted(right.Node);
        var merge = JoinNode(
            PhysicalOperatorKind.MergeJoin,
            "Merge Join (Inner Join)",
            join.Rows,
            OperatorCostModel.CostMergeJoin(
                Child(sortedLeft),
                Child(sortedRight),
                join.Rows,
                Context,
                new MergeJoinOptions(KeyColumnCount: join.Predicates.Count)),
            [sortedLeft, sortedRight],
            predicates);
        return merge.Cost.SubtreeCost < hash.Cost.SubtreeCost ? (merge, true) : (hash, false);
    }

    private static JoinChildInput Child(PhysicalPlanNode node) => new(node.Cost, node.EstimatedRows, node.AverageRowBytes);

    private PhysicalPlanNode Sorted(PhysicalPlanNode node) =>
        new(
            PhysicalOperatorKind.Sort,
            "Sort",
            node.EstimatedRows,
            node.AverageRowBytes,
            OperatorCostModel.CostSort(node.Cost, node.EstimatedRows, node.AverageRowBytes, Context),
            [node])
        {
            IsParallel = input.Parallel,
        };

    private PhysicalPlanNode JoinNode(
        PhysicalOperatorKind kind,
        string description,
        double rows,
        OperatorCost cost,
        IReadOnlyList<PhysicalPlanNode> children,
        IReadOnlyList<JoinPredicate> predicates) =>
        new(
            kind,
            description,
            rows,
            input.Estimates.AverageRowBytes,
            cost,
            children,
            new PhysicalPlanMetadata(JoinKind: JoinKind.Inner) { JoinPredicates = predicates, IsIndexIntersection = true })
        {
            IsParallel = input.Parallel,
        };

    private bool OrderedByLocator(int ordinal)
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
        var node = seek is null ? Scan(index) : Seek(index, seek);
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
        all.UnionWith(residual);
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

    private PhysicalPlanNode Scan(IndexStrategyPlanIndex index)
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
            estimates.TableRows,
            estimates.AverageRowBytes,
            Access(estimates.TableRows, pages, isSeek: false),
            [],
            new PhysicalPlanMetadata(input.Table, catalog))
        {
            IsParallel = input.Parallel,
            DeliveredOrder = Order(catalog),
        };
    }

    private PhysicalPlanNode Seek(IndexStrategyPlanIndex index, IReadOnlySet<int> conjuncts)
    {
        var estimates = input.Estimates;
        var catalog = index.Index
            ?? throw new InvalidOperationException("A seek needs an index.");
        var rows = estimates.ConjunctRows(conjuncts);
        var predicate = Predicate(conjuncts, seekForm: true, out _);
        var pages = EngineAccessHelper.EstimateIndexPages(input.Table, catalog, estimates.TablePages);
        return new PhysicalPlanNode(
            catalog.IsClustered ? PhysicalOperatorKind.ClusteredIndexSeek : PhysicalOperatorKind.IndexSeek,
            $"{(catalog.IsClustered ? "Clustered Index Seek" : "Index Seek")} ({catalog.Name ?? input.Table.QualifiedName})",
            rows,
            estimates.AverageRowBytes,
            Access(rows, pages, isSeek: true),
            [],
            new PhysicalPlanMetadata(input.Table, catalog)
            {
                IsSeek = true,
                SeekPredicate = predicate is null ? null : EngineCardinalityBridge.ToFilterPredicate(predicate, input.ColRefs),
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
        var pushed = EngineCardinalityBridge.ToFilterPredicate(inside, input.ColRefs);
        var seeks = access.Kind is PhysicalOperatorKind.IndexSeek or PhysicalOperatorKind.ClusteredIndexSeek;
        var node = access with
        {
            EstimatedRows = rows,
            Cost = WithResidual(access.Cost, inside, rows),
            Metadata = seeks
                ? access.Details with { ResidualPredicate = pushed, ResidualCoveredByIndex = true }
                : access.Details with { Predicate = pushed },
        };
        return pushable.Count == conjuncts.Count
            ? node
            : Filter(node, Conjunction(conjuncts.Except(pushable).ToList()), rows);
    }

    private static ScalarOp Conjunction(List<ScalarOp> parts) =>
        parts.Count == 1 ? parts[0] : new ScaLogical(LogicalBoolOp.And, EquatableList.From(parts));

    private static OperatorCost WithResidual(OperatorCost cost, ScalarOp residual, double rows)
    {
        if (cost.Lines is not { } lines || lines.WithCard(rows) is not { } counted)
        {
            return cost;
        }

        var charged = ScanPredicateCost.TryUnits(residual) is { } units
            ? counted.WithPredicateCpu(ScanPredicateCost.PerExecutionCpu(lines.RowsRead, units))
            : counted;
        return cost with { Lines = charged ?? counted };
    }

    private OperatorCost Access(double rows, double pages, bool isSeek)
    {
        var tableRows = input.Estimates.TableRows;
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
            OperatorCostModel.CostFilter(child.Cost, child.EstimatedRows, Context, outputRows: rows),
            [child],
            new PhysicalPlanMetadata
            {
                Predicate = predicate is null ? null : EngineCardinalityBridge.ToFilterPredicate(predicate, input.ColRefs),
            })
        {
            IsParallel = input.Parallel,
            DeliveredOrder = child.DeliveredOrder,
        };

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
