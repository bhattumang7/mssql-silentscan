using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir.Normalization;

public abstract partial class Normalizer
{
    private const int ChildPassLimit = 2;

    protected Normalizer(BindSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        Session = session;
    }

    public BindSession Session { get; }

    public NormalizationSettings Settings { get; init; } = new();

    public ColumnRegistry Columns { get; } = new();

    public List<int> Applied { get; } = [];

    protected internal abstract bool HoldsConstantOrBound(BoundExpression group, ColRefId column);

    protected internal abstract bool HasConstraintFacts(BoundExpression group);

    protected internal abstract object? SourceMarkOf(BoundExpression group);

    protected internal abstract ColRefSet NullRejectedColumns(BoundExpression predicate);

    protected internal abstract bool IsDeterministic(BoundExpression expression);

    protected internal abstract bool IsEmptyWithoutSideEffects(BoundExpression group);

    protected internal abstract GroupKeys? KeysOf(TableBinding table);

    protected internal abstract double MaximumRowsOf(TableBinding table);

    public BoundExpression Normalize(BoundExpression query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var root = query.Operator is SelectQueryOperator ? query.Children[0]! : query;
        Register(root);
        return Normalize(root, ContextProperties.Root(RootColumns(root)));
    }

    private BoundExpression Normalize(BoundExpression expression, ContextProperties context)
    {
        var current = TransformToFixedPoint(expression, context);
        var passes = 0;
        bool repeat;
        do
        {
            repeat = false;
            var changed = false;
            var children = (BoundExpression?[])current.Children.Clone();
            var inputs = RelationalKinds.RelationalChildren(RelationalKinds.Of(current));
            for (var i = 0; i < inputs; i++)
            {
                var child = current.Children[i]!;
                var normalized = Normalize(child, ChildContext(current, i, context));
                if (!ReferenceEquals(normalized, child))
                {
                    children[i] = normalized;
                    changed = true;
                }
            }

            if (changed)
            {
                var rebuilt = new BoundExpression(current.Operator, children);
                current = TransformToFixedPoint(rebuilt, context);
                repeat = !ReferenceEquals(current, rebuilt);
            }

            passes++;
        }
        while (repeat && passes < ChildPassLimit);

        return current;
    }

    private BoundExpression TransformToFixedPoint(BoundExpression expression, ContextProperties context)
    {
        while (TransformTop(expression, context) is { } substitute)
        {
            expression = substitute;
        }

        return expression;
    }

    private BoundExpression? TransformTop(BoundExpression expression, ContextProperties context)
    {
        var queue = new List<(NormalizationRule Rule, double Promise)>();
        foreach (var rule in NormalizationRules.All)
        {
            if ((rule.ParallelDataWarehouseOnly && !Settings.ParallelDataWarehouse) || !rule.Matches(this, expression))
            {
                continue;
            }

            var promise = rule.Promise(this, expression);
            if (promise != 0.0)
            {
                queue.Add((rule, promise));
            }
        }

        SortByPromise(queue, entry => entry.Rule.RunsFirst, entry => entry.Promise);
        for (var index = 0; index < queue.Count; index++)
        {
            var rule = queue[index].Rule;
            if (rule.Substitute(this, expression, context) is { } substitute)
            {
                RefuseTie(queue, index, expression, context);
                Applied.Add(rule.Number);
                return substitute;
            }
        }

        return null;
    }

    private void RefuseTie(
        List<(NormalizationRule Rule, double Promise)> queue, int chosen, BoundExpression expression, ContextProperties context)
    {
        var (first, promise) = queue[chosen];
        foreach (var (rule, _) in queue.Skip(chosen + 1).Where(entry => entry.Rule.RunsFirst == first.RunsFirst && entry.Promise == promise))
        {
            if (rule.Substitute(this, expression, context) is not null)
            {
                throw new NotSupportedException($"the order of normalization rules {first.Number} and {rule.Number}");
            }
        }
    }

    public static void SortByPromise<T>(IList<T> queue, Func<T, bool> runsFirst, Func<T, double> promise)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(runsFirst);
        ArgumentNullException.ThrowIfNull(promise);
        for (var i = 0; i < queue.Count - 1; i++)
        {
            var best = i;
            for (var j = i + 1; j < queue.Count; j++)
            {
                var candidate = runsFirst(queue[j]);
                var held = runsFirst(queue[best]);
                if ((candidate && !held) || (candidate == held && promise(queue[j]) > promise(queue[best])))
                {
                    best = j;
                }
            }

            if (best != i)
            {
                (queue[i], queue[best]) = (queue[best], queue[i]);
            }
        }
    }
}
