using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Optimizer.Ir.Normalization;
using JoinHint = Microsoft.SqlServer.TransactSql.ScriptDom.JoinHint;

namespace SilentScan.Core.Optimizer.Engine;

internal static class JoinClusterSort
{
    private const int MinimumInputs = 3;

    private const double FilterScale = 10;

    private const double CrossJoinPenalty = 120;

    private const double SeveralTablesPenalty = 20;

    private const double BothRestrictedPenalty = 40;

    private const double OneRestrictedPenalty = 60;

    private const double UnrestrictedPenalty = 80;

    private readonly record struct Input(RelOp Op, int GroupId);

    private sealed record Candidate(RelJoin Join, int Position, double Rank, JoinPredicateAnalysis<ScalarOp> Remainder);

    public static bool TrySort(EngineMemo memo, RelJoin root, CardinalityModelOptions ceOptions, out int groupId)
    {
        groupId = -1;
        if (memo.ColRefs.JoinOrderForced)
        {
            return false;
        }

        var (leaves, joins) = Flatten(root);
        if (leaves.Count < MinimumInputs || joins.Exists(join => join.Hint != JoinHint.None))
        {
            return false;
        }

        foreach (var join in joins)
        {
            memo.LoadStatistics(join);
        }

        var inputs = leaves.ConvertAll(leaf => new Input(leaf, memo.InsertRelOp(leaf, ceOptions)));
        var conjuncts = joins.ConvertAll(Conjuncts);
        if (conjuncts.Exists(list => list.Exists(conjunct => ReadsOneInputOnly(memo, inputs, conjunct))))
        {
            return false;
        }

        var allCols = inputs.Aggregate(ColRefSet.Empty, (cols, input) => cols.Union(Columns(memo, input)));
        var pool = new JoinPredicateAnalysis<ScalarOp>(ScalarJoinPredicateTerms.Instance, allCols);
        foreach (var list in conjuncts)
        {
            pool.Add(list);
        }

        try
        {
            groupId = Sort(memo, inputs, pool, ceOptions);
        }
        catch (UnmodeledEstimateException)
        {
            return false;
        }

        if (memo.ExpandNAryJoins)
        {
            NAryJoinExpansion.AddAlternatives(memo, inputs.ConvertAll(input => (input.Op, input.GroupId)), joins, groupId, ceOptions);
        }

        return true;
    }

    private static int Sort(EngineMemo memo, List<Input> inputs, JoinPredicateAnalysis<ScalarOp> pool, CardinalityModelOptions ceOptions)
    {
        Candidate? best = null;
        var bestFirst = 0;
        for (var i = 0; i < inputs.Count - 1; i++)
        {
            for (var j = i + 1; j < inputs.Count; j++)
            {
                var pushed = pool.Push(Columns(memo, inputs[i]).Union(Columns(memo, inputs[j])), out var remainder);
                var candidate = Rank(memo, inputs[i], inputs[j], j, pushed, remainder, firstPair: true, ceOptions);
                if (best is null || candidate.Rank < best.Rank)
                {
                    best = candidate;
                    bestFirst = i;
                }
            }
        }

        Swap(inputs, 0, bestFirst);
        Swap(inputs, 1, best!.Position);
        var current = new Input(best.Join, memo.CreateOrGetJoinGroup(inputs[0].GroupId, inputs[1].GroupId, best.Join, ceOptions));
        var currentCols = Columns(memo, inputs[0]).Union(Columns(memo, inputs[1]));
        var analysis = best.Remainder;
        for (var position = 2; position < inputs.Count; position++)
        {
            best = null;
            for (var j = position; j < inputs.Count; j++)
            {
                var remainder = analysis;
                var pushed = inputs.Count - position == 1
                    ? analysis.Residual()
                    : analysis.Push(currentCols.Union(Columns(memo, inputs[j])), out remainder);
                var candidate = Rank(memo, current, inputs[j], j, pushed, remainder, firstPair: false, ceOptions);
                if (best is null || candidate.Rank < best.Rank)
                {
                    best = candidate;
                }
            }

            Swap(inputs, position, best!.Position);
            current = new Input(best.Join, memo.CreateOrGetJoinGroup(current.GroupId, inputs[position].GroupId, best.Join, ceOptions));
            currentCols = currentCols.Union(Columns(memo, inputs[position]));
            analysis = best.Remainder;
        }

        return current.GroupId;
    }

    private static Candidate Rank(
        EngineMemo memo,
        Input left,
        Input right,
        int position,
        IReadOnlyList<ScalarOp> pushed,
        JoinPredicateAnalysis<ScalarOp> remainder,
        bool firstPair,
        CardinalityModelOptions ceOptions)
    {
        var join = Build(left, right, Columns(memo, left), Columns(memo, right), pushed);
        var leftGroup = memo.GetGroup(left.GroupId);
        var rightGroup = memo.GetGroup(right.GroupId);
        var rows = memo.EstimateJoinGroup(leftGroup, rightGroup, join, ceOptions).EstimatedRows;
        var cross = pushed.Count == 0;
        var product = leftGroup.EstimatedRows * rightGroup.EstimatedRows;
        var value = 0.0;
        if (product > 0)
        {
            value = Math.Min(rows, product);
            if (!cross)
            {
                value /= product;
            }
        }

        var filtered = firstPair ? Math.Min(FilterRank(memo, leftGroup), FilterRank(memo, rightGroup)) : 0;
        var penalty = UnrestrictedPenalty;
        if (cross)
        {
            penalty = CrossJoinPenalty;
        }
        else if (firstPair)
        {
            penalty = PairPenalty(left.Op, right.Op);
        }

        return new Candidate(join, position, filtered + penalty + value, remainder);
    }

    private static double PairPenalty(RelOp left, RelOp right)
    {
        if (Tables(left) > 1 || Tables(right) > 1)
        {
            return SeveralTablesPenalty;
        }

        return (Restricted(left), Restricted(right)) switch
        {
            (true, true) => BothRestrictedPenalty,
            (false, false) => UnrestrictedPenalty,
            _ => OneRestrictedPenalty,
        };
    }

    private static double FilterRank(EngineMemo memo, EngineGroup group)
    {
        if (group.Expressions[0] is not { Op: RelSelect, ChildGroupIds.Count: 1 } select || group.EstimatedRows < 1)
        {
            return FilterScale;
        }

        var child = memo.GetGroup(select.ChildGroupIds[0]);
        while (child.Expressions[0] is { Op: RelSelect, ChildGroupIds.Count: 1 } inner)
        {
            child = memo.GetGroup(inner.ChildGroupIds[0]);
        }

        return child.EstimatedRows > 0 ? Math.Min(FilterScale, FilterScale * group.EstimatedRows / child.EstimatedRows) : FilterScale;
    }

    private static int Tables(RelOp op) => op switch
    {
        RelGet => 1,
        RelJoin { Kind: JoinKind.LeftSemi or JoinKind.LeftAntiSemi } semi => Tables(semi.Left),
        RelJoin { Kind: JoinKind.RightSemi or JoinKind.RightAntiSemi } semi => Tables(semi.Right),
        RelJoin join => Tables(join.Left) + Tables(join.Right),
        RelSelect select => Tables(select.Child),
        RelProject project => Tables(project.Child),
        RelSort sort => Tables(sort.Child),
        RelSequenceProject sequence => Tables(sequence.Child),
        RelTop top => Tables(top.Child),
        RelSpool spool => Tables(spool.Child),
        _ => 0,
    };

    private static bool Restricted(RelOp op) => op switch
    {
        RelSelect or RelGroupBy or RelTop or RelSpool or RelConstTableGet => true,
        RelJoin join => Restricted(join.Left) || Restricted(join.Right),
        RelUnionAll union => Restricted(union.Left) || Restricted(union.Right),
        RelProject project => Restricted(project.Child),
        RelSort sort => Restricted(sort.Child),
        RelSequenceProject sequence => Restricted(sequence.Child),
        _ => false,
    };

    private static RelJoin Build(Input left, Input right, ColRefSet leftCols, ColRefSet rightCols, IReadOnlyList<ScalarOp> conjuncts)
    {
        var predicates = new List<JoinColPredicate>();
        var residual = new List<ScalarOp>();
        foreach (var conjunct in conjuncts)
        {
            if (conjunct is ScaComp { Left: ScaColRef first, Right: ScaColRef second } comparison)
            {
                if (leftCols.Contains(first.ColRef) && rightCols.Contains(second.ColRef))
                {
                    predicates.Add(new JoinColPredicate(first.ColRef, second.ColRef, comparison.Operator, comparison.IsNullSafe));
                    continue;
                }

                if (leftCols.Contains(second.ColRef) && rightCols.Contains(first.ColRef))
                {
                    predicates.Add(new JoinColPredicate(second.ColRef, first.ColRef, ScalarOp.FlipComparison(comparison.Operator), comparison.IsNullSafe));
                    continue;
                }
            }

            residual.Add(conjunct);
        }

        ScalarOp? combined = residual.Count switch
        {
            0 => null,
            1 => residual[0],
            _ => new ScaLogical(LogicalBoolOp.And, EquatableList.From(residual)),
        };
        return new RelJoin(left.Op, right.Op, JoinKind.Inner, EquatableList.From(predicates), combined);
    }

    private static (List<RelOp> Leaves, List<RelJoin> Joins) Flatten(RelJoin root)
    {
        var leaves = new List<RelOp> { root };
        var joins = new List<RelJoin>();
        var index = 0;
        while (index < leaves.Count)
        {
            if (leaves[index] is RelJoin { Kind: JoinKind.Inner, IsApply: false, IsNullAware: false } join)
            {
                joins.Add(join);
                leaves[index] = join.Left;
                leaves.Add(join.Right);
                continue;
            }

            index++;
        }

        return (leaves, joins);
    }

    private static List<ScalarOp> Conjuncts(RelJoin join)
    {
        var conjuncts = join.Predicates
            .Select(p => (ScalarOp)new ScaComp(p.Operator, new ScaColRef(p.LeftCol), new ScaColRef(p.RightCol), p.IsNullSafeEqual))
            .ToList();
        if (join.ResidualPredicate is { } residual)
        {
            ScalarOp.CollectConjuncts(residual, conjuncts);
        }

        return conjuncts;
    }

    private static bool ReadsOneInputOnly(EngineMemo memo, List<Input> inputs, ScalarOp conjunct)
    {
        var used = conjunct.UsedColRefs();
        return !used.IsEmpty && inputs.Exists(input => used.IsSubsetOf(Columns(memo, input)));
    }

    private static ColRefSet Columns(EngineMemo memo, Input input) => memo.GetGroup(input.GroupId).Properties.OutputCols;

    private static void Swap(List<Input> inputs, int first, int second) =>
        (inputs[first], inputs[second]) = (inputs[second], inputs[first]);
}
