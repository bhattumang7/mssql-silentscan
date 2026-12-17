using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine;

internal sealed class NAryJoinPredicatePool
{
    private readonly List<JoinColPredicate> _comparisons = [];
    private readonly List<ScalarOp> _residuals = [];
    private readonly List<ColRefId[]> _equivalenceClasses;

    public NAryJoinPredicatePool(IEnumerable<JoinColPredicate> predicates, IEnumerable<ScalarOp> residuals)
    {
        var parent = new Dictionary<ColRefId, ColRefId>();
        foreach (var predicate in predicates)
        {
            if (predicate.Operator == ComparisonOperator.Equal)
            {
                Union(parent, predicate.LeftCol, predicate.RightCol);
            }
            else
            {
                _comparisons.Add(predicate);
            }
        }

        _residuals.AddRange(residuals);
        _equivalenceClasses = [.. parent.Keys
            .GroupBy(col => Find(parent, col))
            .Select(group => group.OrderBy(col => col.Value).ToArray())
            .OrderBy(members => members[0].Value)];
    }

    public IReadOnlyList<ColRefId[]> EquivalenceClasses => _equivalenceClasses;

    public NAryPlacementState NewPlacementState() => new(_comparisons.Count, _residuals.Count);

    public (EquatableList<JoinColPredicate> Predicates, ScalarOp? Residual) Place(
        ColRefSet joined,
        ColRefSet next,
        NAryPlacementState state)
    {
        var combined = joined.Union(next);
        var placed = new List<JoinColPredicate>();
        foreach (var members in _equivalenceClasses)
        {
            var fromJoined = members.Where(joined.Contains).Select(c => (ColRefId?)c).FirstOrDefault();
            var fromNext = members.Where(next.Contains).Select(c => (ColRefId?)c).FirstOrDefault();
            if (fromJoined is { } leftCol && fromNext is { } rightCol)
            {
                placed.Add(new JoinColPredicate(leftCol, rightCol));
            }
        }

        for (var i = 0; i < _comparisons.Count; i++)
        {
            var comparison = _comparisons[i];
            if (state.Comparisons[i] || !SpansNewInput(ColRefSet.From([comparison.LeftCol, comparison.RightCol]), combined, next))
            {
                continue;
            }

            state.Comparisons[i] = true;
            placed.Add(joined.Contains(comparison.LeftCol)
                ? comparison
                : new JoinColPredicate(
                    comparison.RightCol,
                    comparison.LeftCol,
                    ScalarOp.FlipComparison(comparison.Operator),
                    comparison.IsNullSafeEqual));
        }

        var residuals = new List<ScalarOp>();
        for (var i = 0; i < _residuals.Count; i++)
        {
            if (state.Residuals[i] || !SpansNewInput(_residuals[i].UsedColRefs(), combined, next))
            {
                continue;
            }

            state.Residuals[i] = true;
            residuals.Add(_residuals[i]);
        }

        return (EquatableList.From(placed), Combine(residuals));
    }

    private static bool SpansNewInput(ColRefSet used, ColRefSet combined, ColRefSet next) =>
        !used.IsEmpty && used.IsSubsetOf(combined) && used.Overlaps(next);

    private static ScalarOp? Combine(List<ScalarOp> residuals) => residuals.Count switch
    {
        0 => null,
        1 => residuals[0],
        _ => new ScaLogical(LogicalBoolOp.And, EquatableList.From(residuals)),
    };

    private static void Union(Dictionary<ColRefId, ColRefId> parent, ColRefId a, ColRefId b)
    {
        var rootA = Find(parent, a);
        var rootB = Find(parent, b);
        if (rootA != rootB)
        {
            parent[rootB] = rootA;
        }
    }

    private static ColRefId Find(Dictionary<ColRefId, ColRefId> parent, ColRefId col)
    {
        if (!parent.TryGetValue(col, out var current))
        {
            parent[col] = col;
            return col;
        }

        var root = col;
        while (current != root)
        {
            root = current;
            current = parent[root];
        }

        parent[col] = root;
        return root;
    }
}

internal sealed class NAryPlacementState(int comparisonCount, int residualCount)
{
    public bool[] Comparisons { get; } = new bool[comparisonCount];

    public bool[] Residuals { get; } = new bool[residualCount];

    public NAryPlacementState Clone()
    {
        var copy = new NAryPlacementState(Comparisons.Length, Residuals.Length);
        Comparisons.CopyTo(copy.Comparisons, 0);
        Residuals.CopyTo(copy.Residuals, 0);
        return copy;
    }
}
