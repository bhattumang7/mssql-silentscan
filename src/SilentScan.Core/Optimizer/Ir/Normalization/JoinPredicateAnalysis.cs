namespace SilentScan.Core.Optimizer.Ir.Normalization;

public static class JoinComparisonKinds
{
    public const int Equal = 2;

    public const int NullSafeEqual = 0x42;
}

public sealed class JoinPredicateAnalysis<TExpression>
    where TExpression : class
{
    private readonly IJoinPredicateTerms<TExpression> terms;

    private readonly ColRefSet allInputs;

    private readonly List<EqualityClass> equal = [];

    private readonly List<EqualityClass> nullSafe = [];

    private readonly List<TExpression> kept = [];

    public JoinPredicateAnalysis(IJoinPredicateTerms<TExpression> terms, ColRefSet allInputs)
    {
        ArgumentNullException.ThrowIfNull(terms);
        this.terms = terms;
        this.allInputs = allInputs;
    }

    public void Add(IEnumerable<TExpression> conjuncts)
    {
        ArgumentNullException.ThrowIfNull(conjuncts);
        foreach (var conjunct in conjuncts)
        {
            Classify(conjunct);
        }

        MergeNullSafeClasses();
    }

    public IReadOnlyList<TExpression> Push(ColRefSet target, out JoinPredicateAnalysis<TExpression> remainder)
    {
        var outside = allInputs.Except(target);
        var rest = new JoinPredicateAnalysis<TExpression>(terms, allInputs);
        var pushed = new List<TExpression>();
        PushClasses(JoinComparisonKinds.Equal, equal, rest.equal, target, pushed);
        PushClasses(JoinComparisonKinds.NullSafeEqual, nullSafe, rest.nullSafe, target, pushed);
        foreach (var predicate in kept)
        {
            (terms.UsedColumns(predicate).Overlaps(outside) ? rest.kept : pushed).Add(predicate);
        }

        remainder = pushed.Count == 0 ? this : rest;
        return pushed;
    }

    public IReadOnlyList<TExpression> Residual()
    {
        var output = new List<TExpression>();
        AddResidual(JoinComparisonKinds.Equal, equal, output);
        AddResidual(JoinComparisonKinds.NullSafeEqual, nullSafe, output);
        output.AddRange(kept);
        return output;
    }

    private void Classify(TExpression conjunct)
    {
        if (!terms.TryComparison(conjunct, out var kind, out var left, out var right))
        {
            kept.Add(conjunct);
            return;
        }

        var first = terms.ColumnOf(left);
        var second = terms.ColumnOf(right);
        if (first == second)
        {
            kept.Add(conjunct);
            return;
        }

        var firstMember = first is { } l && allInputs.Contains(l);
        var secondMember = second is { } r && allInputs.Contains(r);
        if (firstMember && secondMember)
        {
            Place(kind, [first!.Value, second!.Value], null, conjunct);
            return;
        }

        if (!firstMember && !secondMember)
        {
            kept.Add(conjunct);
            return;
        }

        var other = firstMember ? right : left;
        if (terms.UsedColumns(other).Overlaps(allInputs) || terms.BlocksComparand(other))
        {
            kept.Add(conjunct);
            return;
        }

        Place(kind, [firstMember ? first!.Value : second!.Value], other, conjunct);
    }

    private void Place(int kind, List<ColRefId> columns, TExpression? comparand, TExpression conjunct)
    {
        var classes = kind == JoinComparisonKinds.Equal ? equal : nullSafe;
        EqualityClass? found = null;
        for (var index = 0; index < classes.Count; index++)
        {
            var current = classes[index];
            var sameComparand = comparand is not null && current.Comparand is not null && terms.Matches(current.Comparand, comparand);
            if (!sameComparand && !columns.Exists(current.Columns.Contains))
            {
                continue;
            }

            if (found is null)
            {
                if (comparand is not null)
                {
                    if (current.Comparand is not null && !sameComparand)
                    {
                        kept.Add(conjunct);
                        return;
                    }

                    current.Comparand = comparand;
                }

                found = current;
            }
            else
            {
                Merge(kind, found, current);
                classes.RemoveAt(index--);
            }

            found.Include(columns);
        }

        if (found is null)
        {
            classes.Add(new EqualityClass(columns, comparand));
        }
    }

    private void Merge(int kind, EqualityClass into, EqualityClass from)
    {
        into.Include(from.Columns);
        if (from.Comparand is null)
        {
            return;
        }

        if (into.Comparand is { } previous && !terms.Matches(previous, from.Comparand))
        {
            kept.Add(terms.Comparison(kind, into.Columns[0], previous));
            into.Comparand = from.Comparand;
        }

        into.Comparand ??= from.Comparand;
    }

    private void MergeNullSafeClasses()
    {
        for (var index = 0; index < nullSafe.Count; index++)
        {
            var source = nullSafe[index];
            EqualityClass? found = null;
            for (var other = 0; other < equal.Count; other++)
            {
                var current = equal[other];
                if (!source.Columns.Exists(current.Columns.Contains))
                {
                    continue;
                }

                if (found is null)
                {
                    found = current;
                    TakeNullSafeComparand(source, current);
                    current.Include(source.Columns);
                }
                else
                {
                    Merge(JoinComparisonKinds.Equal, found, current);
                    equal.RemoveAt(other--);
                }
            }

            if (found is not null)
            {
                nullSafe.RemoveAt(index--);
            }
        }
    }

    private void TakeNullSafeComparand(EqualityClass source, EqualityClass into)
    {
        if (source.Comparand is not { } comparand)
        {
            return;
        }

        if (into.Comparand is null || terms.Matches(into.Comparand, comparand))
        {
            into.Comparand = comparand;
            return;
        }

        kept.Add(terms.Comparison(JoinComparisonKinds.Equal, source.Columns[0], comparand));
    }

    private void PushClasses(int kind, List<EqualityClass> classes, List<EqualityClass> rest, ColRefSet target, List<TExpression> pushed)
    {
        foreach (var members in classes)
        {
            var defined = members.Columns.Where(target.Contains).ToList();
            if (defined.Count == 0)
            {
                rest.Add(members);
                continue;
            }

            ColRefId? best = members.Comparand is null ? defined.Max() : null;
            var comparand = members.Comparand ?? terms.Identifier(best!.Value);
            var remaining = new List<ColRefId>();
            foreach (var column in members.Columns)
            {
                if (column == best || !target.Contains(column))
                {
                    remaining.Add(column);
                }
                else
                {
                    pushed.Add(terms.Comparison(kind, column, comparand));
                }
            }

            if (remaining.Count == members.Columns.Count)
            {
                rest.Add(members);
            }
            else if (remaining.Count > 1 || (remaining.Count == 1 && members.Comparand is not null))
            {
                rest.Add(new EqualityClass(remaining, members.Comparand));
            }
        }
    }

    private void AddResidual(int kind, List<EqualityClass> classes, List<TExpression> output)
    {
        foreach (var members in classes)
        {
            ColRefId? chosen = members.Comparand is null ? members.Columns[0] : null;
            var comparand = members.Comparand ?? terms.Identifier(members.Columns[0]);
            output.AddRange(members.Columns.Where(column => column != chosen).Select(column => terms.Comparison(kind, column, comparand)));
        }
    }

    private sealed class EqualityClass
    {
        public EqualityClass(IEnumerable<ColRefId> columns, TExpression? comparand)
        {
            Columns = [.. columns];
            Comparand = comparand;
        }

        public List<ColRefId> Columns { get; }

        public TExpression? Comparand { get; set; }

        public void Include(IEnumerable<ColRefId> columns)
        {
            foreach (var column in columns)
            {
                if (!Columns.Contains(column))
                {
                    Columns.Add(column);
                }
            }
        }
    }
}
