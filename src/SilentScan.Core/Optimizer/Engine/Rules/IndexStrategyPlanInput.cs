using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyPlanConjunct(ScalarOp? Predicate, ColRefSet UsedColumns)
{
    public ScalarOp? SeekForm { get; init; }
}

public sealed record IndexStrategyPlanIndex(CatalogIndex? Index, ColRefSet IndexColumns)
{
    public double? FilteredRows { get; init; }
}

public sealed record IndexStrategyPlanEstimates(
    double TableRows,
    double TablePages,
    int AverageRowBytes,
    Func<IReadOnlySet<int>, double> ConjunctRows);

public sealed record IndexStrategyPlanInput(
    CatalogTable Table,
    IReadOnlyList<IndexStrategyPlanIndex> Indexes,
    IReadOnlyList<IndexStrategyCoveringCandidate?> Candidates,
    IReadOnlyList<IndexStrategyPlanConjunct> Conjuncts,
    ColRefSet RequiredColumns,
    IReadOnlyList<ColRefId> LocatorColumns,
    ColRefTable ColRefs,
    IndexStrategyPlanEstimates Estimates,
    CostModelContext CostContext)
{
    public bool Parallel { get; init; }

    public ColRefSet? NonNullJoinColumns { get; init; }

    public bool SkipsFirstLocatorColumn { get; init; }

    public ColRefSet ComputedColumns { get; init; }

    public ColRefSet? OutputColumns { get; init; }

    public IReadOnlySet<int>? ConjunctsToApply { get; init; }

    public IReadOnlySet<int>? ConjunctLimit { get; init; }

    public IReadOnlySet<int>? AppliedConjuncts { get; init; }

    public bool HasOuterExpression { get; init; }

    public Func<IndexStrategyJoinIdx, PhysicalPlanNode?>? ImplementJoin { get; init; }

    public Func<ScalarOp?, double>? OuterJoinRows { get; init; }
}

public abstract record IndexStrategyLogical;

public sealed record IndexStrategyAccess(PhysicalPlanNode Node) : IndexStrategyLogical
{
    public bool OrderedByLocator { get; init; }
}

public sealed record IndexStrategyJoinIdx(
    IndexStrategyLogical Left,
    IndexStrategyLogical Right,
    EquatableList<JoinColPredicate> Predicates,
    double Rows) : IndexStrategyLogical
{
    public ColRefSet? BuildColumns { get; init; }
}

public sealed record IndexStrategyFetch(IndexStrategyLogical Input) : IndexStrategyLogical;

public sealed record IndexStrategySelect(IndexStrategyLogical Input, ScalarOp? Predicate, double Rows) : IndexStrategyLogical;

public sealed record IndexStrategyPlanAssembly(IndexStrategyLogical Expression, PhysicalPlanNode? Plan)
{
    public ScalarOp? DeferredResidual { get; init; }

    public bool NeedsLookup { get; init; }

    public double? OuterJoinRows { get; init; }
}
