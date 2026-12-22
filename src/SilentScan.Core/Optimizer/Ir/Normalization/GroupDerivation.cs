using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir.Normalization;

public abstract partial class Normalizer
{
    public void Register(BoundExpression expression) => Register(expression, false);

    private void Register(BoundExpression expression, bool nullSupplied)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (nullSupplied
            && expression.Operator is ProjectOperator
            && expression.Children[1]!.Children.Any(element => element!.Children[0]!.Operator is IdentifierOperator))
        {
            throw new NotSupportedException("a plain column of a projection on the null supplied side of a join");
        }

        var join = (expression.Operator as JoinOperator)?.JoinType;
        var inputs = RelationalKinds.RelationalChildren(RelationalKinds.Of(expression));
        for (var i = 0; i < inputs; i++)
        {
            var supplied = join is BoundJoinType.FullOuter
                || (join is BoundJoinType.LeftOuter && i == 1)
                || (join is BoundJoinType.RightOuter && i == 0);
            Register(expression.Children[i]!, nullSupplied || supplied);
        }

        if (expression.Operator is GetOperator)
        {
            OutputColumns(expression);
        }
    }

    public ColRefSet OutputColumns(BoundExpression expression)
    {
        switch (RelationalKinds.Of(expression))
        {
            case RelationalKind.Get:
                var table = ((GetOperator)expression.Operator).Table
                    ?? throw new NotSupportedException("normalization of an unbound table");
                var relation = table.Found?.Relation ?? throw new NotSupportedException($"columns of {table.DisplayName}");
                var columns = ColRefSet.Empty;
                for (var ordinal = 0; ordinal < relation.ColumnCount; ordinal++)
                {
                    columns = columns.Add(Columns.OfTable(table, ordinal));
                }

                return columns;
            case RelationalKind.Project:
                return DefinedElements(expression).Aggregate(
                    OutputColumns(expression.Children[0]!),
                    (set, element) => set.Add(Columns.Of(((SelectElementOperator)element.Operator).Value)));
            case RelationalKind.GroupBy:
                return ColRefSet.From(((GroupByOperator)expression.Operator).Grouping.Select(Columns.Of));
            case RelationalKind.Select:
                return OutputColumns(expression.Children[0]!);
            default:
                return OutputColumns(expression.Children[0]!).Union(OutputColumns(expression.Children[1]!));
        }
    }

    private ColRefSet RootColumns(BoundExpression root) => root.Operator switch
    {
        ProjectOperator => ColRefSet.From(root.Children[1]!.Children.Select(element => Columns.Of(((SelectElementOperator)element!.Operator).Value))),
        GroupByOperator => OutputColumns(root),
        _ => throw new NotSupportedException($"output columns of a query rooted at {root.Operator.GetType().Name}"),
    };

    public static IReadOnlyList<BoundExpression> DefinedElements(BoundExpression project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return [.. project.Children[1]!.Children.Select(element => element!)
            .Where(IsDefined)];
    }

    private static bool IsDefined(BoundExpression element)
    {
        var scalar = element.Children[0]!;
        return scalar.Operator is IdentifierOperator { Value.Kind: ValueReferenceKind.Variable }
            ? throw new NotSupportedException("a project element that is a variable")
            : ProjectElementBinding.SimpleColumn(scalar) is null;
    }

    public ColRefSet UsedColumns(BoundExpression? scalar)
    {
        if (scalar is null)
        {
            throw new NotSupportedException("a join without a predicate");
        }

        if (scalar.Operator is IdentifierOperator identifier)
        {
            return identifier.Value.Kind == ValueReferenceKind.Variable ? ColRefSet.Empty : ColRefSet.Singleton(Columns.Of(identifier.Value));
        }

        if (HasSubquery(scalar))
        {
            throw new NotSupportedException("used columns of a subquery");
        }

        return scalar.Children.Aggregate(ColRefSet.Empty, (set, child) => child is null ? set : set.Union(UsedColumns(child)));
    }

    public static bool HasSubquery(BoundExpression? expression) =>
        expression is not null
        && (expression.Operator.ClassNo is ScalarClassNo.Subquery or ScalarClassNo.SecondSubquery
            || expression.Children.Any(HasSubquery));

    public double MaximumRows(BoundExpression expression) => expression.Operator switch
    {
        GetOperator { Table: { } table } => MaximumRowsOf(table),
        SelectOperator => MaximumRows(expression.Children[0]!),
        _ => throw new NotSupportedException($"maximum rows of {expression.Operator.GetType().Name}"),
    };

    private ContextProperties ChildContext(BoundExpression expression, int child, ContextProperties context)
    {
        var input = expression.Children[child]!;
        var output = OutputColumns(input);
        var kind = RelationalKinds.Of(expression);
        switch (kind)
        {
            case RelationalKind.Project:
                var defined = DefinedElements(expression);
                var used = defined.Aggregate(ColRefSet.Empty, (set, element) => set.Union(UsedColumns(element.Children[0])));
                return new ContextProperties(
                    context.Required.Union(used).Intersect(output),
                    context.DuplicateInsensitive && defined.All(element => IsDeterministic(element.Children[0]!)),
                    () => ProjectNullRejected(context.NullRejected, defined).Intersect(output));
            case RelationalKind.Select:
                var filter = expression.Children[1]!;
                return new ContextProperties(
                    context.Required.Union(UsedColumns(filter)).Intersect(output),
                    context.DuplicateInsensitive,
                    () => context.NullRejected.Union(NullRejectedColumns(filter)).Intersect(output));
            case RelationalKind.Join:
            case RelationalKind.LeftOuterJoin:
            case RelationalKind.RightOuterJoin:
            case RelationalKind.FullOuterJoin:
                var predicate = expression.Children[2];
                return new ContextProperties(
                    context.Required.Union(UsedColumns(predicate)).Intersect(output),
                    context.DuplicateInsensitive,
                    () => JoinNullRejected(((JoinOperator)expression.Operator).JoinType, child, context, predicate!).Intersect(output));
            default:
                throw new NotSupportedException($"required columns below {kind}");
        }
    }

    private ColRefSet ProjectNullRejected(ColRefSet incoming, IReadOnlyList<BoundExpression> defined)
    {
        var result = incoming;
        foreach (var element in defined)
        {
            var column = Columns.Of(((SelectElementOperator)element.Operator).Value);
            if (incoming.Contains(column))
            {
                result = result.Remove(column).Union(NullRejectedColumns(element.Children[0]!));
            }
        }

        return result;
    }

    private ColRefSet JoinNullRejected(BoundJoinType join, int child, ContextProperties context, BoundExpression predicate)
    {
        var (incoming, own) = join switch
        {
            BoundJoinType.Inner => (true, true),
            BoundJoinType.LeftOuter => (child == 0, child == 1),
            BoundJoinType.RightOuter => (child == 1, child == 0),
            _ => (false, false),
        };
        var result = incoming ? context.NullRejected : ColRefSet.Empty;
        return own ? result.Union(NullRejectedColumns(predicate)) : result;
    }
}
