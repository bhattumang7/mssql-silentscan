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
            var next = new IndexStrategyAccess(IndexPlan(ordinal, missing));
            var candidate = Candidate(ordinal);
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
                    ? new IndexStrategyAccess(Filter(access.Node, predicate, rows))
                    : new IndexStrategySelect(plan, predicate, rows);
            }
        }

        return new IndexStrategyPlanAssembly(plan)
        {
            DeferredResidual = deferred,
            NeedsLookup = needsLookup,
            OuterJoinRows = outerRows,
        };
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
            && input.ComputedExpressions.ContainsKey(column)))
        {
            node = node with { Cost = OperatorCostModel.CostComputeScalar(node.Cost, node.EstimatedRows, Context) };
        }

        if (residual is null)
        {
            return node;
        }

        var all = new SortedSet<int>(seek ?? Enumerable.Empty<int>());
        all.UnionWith(residual);
        return Filter(node, predicate, input.Estimates.ConjunctRows(all));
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
            OperatorCostModel.CostRangeScanOrSeek(estimates.TableRows, estimates.TableRows, pages, isSeek: false, Context),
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
            OperatorCostModel.CostRangeScanOrSeek(rows, estimates.TableRows, pages, isSeek: true, Context),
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
        var lookupCost = OperatorCostModel.CostKeyOrRidLookup(rows, input.Estimates.TablePages, isOrdered: false, Context);
        var cost = OperatorCostModel.CostNestedLoopsJoin(
            new JoinChildInput(outer.Cost, rows, outer.AverageRowBytes),
            lookupCost,
            Context);
        return new PhysicalPlanNode(
            PhysicalOperatorKind.NestedLoopsJoin,
            "Nested Loops (Inner Join)",
            rows,
            outer.AverageRowBytes,
            cost,
            [outer, EngineAccessHelper.CreateLookupNode(input.Table, rows, outer.AverageRowBytes, lookupCost)],
            new PhysicalPlanMetadata(input.Table, input.Indexes[ordinal].Index, JoinKind.Inner))
        {
            IsParallel = input.Parallel,
            DeliveredOrder = outer.DeliveredOrder,
        };
    }
}
