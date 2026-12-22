using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Ir.Normalization;

public sealed class JoinPredicateAnalysis
{
    private const int EqualKind = 2;

    private const int NullSafeEqualKind = 0x42;

    private const byte ComparisonCoercibility = 5;

    private readonly Normalizer normalizer;

    private readonly object arena;

    private readonly ColRefSet allInputs;

    private readonly List<List<ColRefId>> classes = [];

    private readonly List<BoundExpression> kept = [];

    private JoinPredicateAnalysis(Normalizer normalizer, object arena, ColRefSet allInputs)
    {
        this.normalizer = normalizer;
        this.arena = arena;
        this.allInputs = allInputs;
    }

    public static JoinPredicateAnalysis Of(Normalizer normalizer, BoundExpression join)
    {
        ArgumentNullException.ThrowIfNull(normalizer);
        ArgumentNullException.ThrowIfNull(join);
        var inputs = normalizer.OutputColumns(join.Children[0]!).Union(normalizer.OutputColumns(join.Children[1]!));
        var analysis = new JoinPredicateAnalysis(normalizer, join.Operator.Arena, inputs);
        var conjuncts = new List<BoundExpression>();
        PredicateConjuncts.Collect(join.Children[2] ?? throw new NotSupportedException("a join without a predicate"), conjuncts);
        foreach (var conjunct in conjuncts)
        {
            analysis.Add(conjunct);
        }

        return analysis;
    }

    private void Add(BoundExpression conjunct)
    {
        if (conjunct.Operator is not BoundComparison { Kind: var kind } || (kind != EqualKind && kind != NullSafeEqualKind))
        {
            kept.Add(conjunct);
            return;
        }

        if (kind == NullSafeEqualKind)
        {
            throw new NotSupportedException("classes of null safe equalities");
        }

        var left = ColumnOf(conjunct.Children[0]!);
        var right = ColumnOf(conjunct.Children[1]!);
        if (left == right)
        {
            kept.Add(conjunct);
            return;
        }

        var leftMember = left is { } first && allInputs.Contains(first);
        var rightMember = right is { } second && allInputs.Contains(second);
        if (leftMember && rightMember)
        {
            Join(left!.Value, right!.Value);
            return;
        }

        if (!leftMember && !rightMember)
        {
            kept.Add(conjunct);
            return;
        }

        var other = conjunct.Children[leftMember ? 1 : 0]!;
        if (normalizer.UsedColumns(other).Overlaps(allInputs))
        {
            kept.Add(conjunct);
            return;
        }

        throw new NotSupportedException("classes with a compared expression");
    }

    private ColRefId? ColumnOf(BoundExpression side) =>
        side.Operator is IdentifierOperator identifier && identifier.Value.Kind != ValueReferenceKind.Variable
            ? normalizer.Columns.Of(identifier.Value)
            : null;

    private void Join(ColRefId left, ColRefId right)
    {
        List<ColRefId>? found = null;
        for (var index = 0; index < classes.Count; index++)
        {
            var members = classes[index];
            if (!members.Contains(left) && !members.Contains(right))
            {
                continue;
            }

            if (found is null)
            {
                found = members;
                Include(found, left, right);
                continue;
            }

            found.AddRange(members.Where(column => !found.Contains(column)));
            classes.RemoveAt(index--);
        }

        if (found is null)
        {
            classes.Add([left, right]);
        }
    }

    private static void Include(List<ColRefId> members, params ReadOnlySpan<ColRefId> columns)
    {
        foreach (var column in columns)
        {
            if (!members.Contains(column))
            {
                members.Add(column);
            }
        }
    }

    public BoundExpression? Push(ColRefSet target, out JoinPredicateAnalysis remainder)
    {
        var outside = allInputs.Except(target);
        var rest = new JoinPredicateAnalysis(normalizer, arena, allInputs);
        var pushed = new List<BoundExpression>();
        foreach (var members in classes)
        {
            var defined = members.Where(target.Contains).ToList();
            if (defined.Count == 0)
            {
                rest.classes.Add(members);
                continue;
            }

            var best = defined.Max();
            var remaining = new List<ColRefId>();
            foreach (var column in members)
            {
                if (column == best || !target.Contains(column))
                {
                    remaining.Add(column);
                }
                else
                {
                    pushed.Add(Equality(column, Identifier(best)));
                }
            }

            if (remaining.Count == members.Count || remaining.Count > 1)
            {
                rest.classes.Add(remaining);
            }
        }

        foreach (var predicate in kept)
        {
            (normalizer.UsedColumns(predicate).Overlaps(outside) ? rest.kept : pushed).Add(predicate);
        }

        if (pushed.Count == 0)
        {
            remainder = this;
            return null;
        }

        remainder = rest;
        return Conjunction(pushed);
    }

    public BoundExpression Residual()
    {
        var output = new List<BoundExpression>();
        foreach (var members in classes)
        {
            var comparand = Identifier(members[0]);
            output.AddRange(members.Skip(1).Select(column => Equality(column, comparand)));
        }

        output.AddRange(kept);
        return Conjunction(output);
    }

    private BoundExpression Conjunction(List<BoundExpression> predicates)
    {
        if (predicates.Count > 1)
        {
            throw new NotSupportedException("folding a rebuilt conjunction");
        }

        return predicates.Count == 1
            ? predicates[0]
            : new BoundExpression(new BoundConstant(
                arena,
                TypeInfoConstruction.Create(TdsTypeCode.Bit, false),
                new RuleConstant(false, false, 1),
                ComparisonCoercibility));
    }

    private BoundExpression Identifier(ColRefId column)
    {
        var reference = normalizer.Columns.ReferenceOf(column) as TableColumnValueReference
            ?? throw new NotSupportedException("an identifier of a computed column");
        return new BoundExpression(new IdentifierOperator(arena, reference.Type, 0, reference));
    }

    private BoundExpression Equality(ColRefId column, BoundExpression comparand)
    {
        var comparison = new BoundComparison(arena, EqualKind);
        var identifier = Identifier(column);
        var nullable = ((identifier.Operator.Type.Flags & comparand.Operator.Type.Flags) & 1) == 0;
        comparison.SetType(TypeInfoConstruction.Create(TdsTypeCode.Bit, nullable));
        return new BoundExpression(comparison, identifier, comparand);
    }
}
