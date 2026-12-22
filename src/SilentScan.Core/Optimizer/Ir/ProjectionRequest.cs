namespace SilentScan.Core.Optimizer.Ir;

public interface IProjectionEnvironment
{
    ValueReference? CreateReferenceColumn(QueryOperatorState query, ValueReference? column);

    BoundExpression BuildProjectElement(QueryOperatorState query, ValueReference? column);

    ValueReference? ElementColumn(BoundExpression element);

    BoundOperator CreateProjectList(object arena);

    BoundExpression BuildProject(object arena, BoundExpression input, BoundExpression projectList, bool flag);
}

public static class ProjectionRequest
{
    private const int ProjectClassNo = 0xce;

    public static BoundExpression Request(
        BoundExpression input,
        IList<ValueReference?> columns,
        QueryOperatorState query,
        bool flag,
        IProjectionEnvironment environment) =>
        input.Operator.ClassNo == ProjectClassNo ? input : Add(input, columns, query, flag, environment);

    private static BoundExpression Add(
        BoundExpression input,
        IList<ValueReference?> columns,
        QueryOperatorState query,
        bool flag,
        IProjectionEnvironment environment)
    {
        var arena = query.Arena;
        var count = columns.Count;
        var list = new BoundExpression(environment.CreateProjectList(arena), new BoundExpression?[count]);
        for (var index = 0; index < count; index++)
        {
            var column = (uint)index < (uint)columns.Count ? columns[index] : null;
            var reference = environment.CreateReferenceColumn(query, column);
            var element = environment.BuildProjectElement(query, reference);
            list.Children[index] = element;
            columns[index] = environment.ElementColumn(element);
        }

        return environment.BuildProject(arena, input, list, flag);
    }
}
