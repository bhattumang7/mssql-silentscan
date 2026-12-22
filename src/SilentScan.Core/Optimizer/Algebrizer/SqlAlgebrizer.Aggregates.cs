using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Algebrizer;

public static partial class SqlAlgebrizer
{
    private static ScaAggFunc BindAggregateCall(
        FunctionCall call,
        AlgebrizerContext ctx,
        BindScope scope,
        (IList<ScalarExpression>? Partitions, OrderByClause? Order, WindowFrameClause? Frame)? window,
        WindowClause? windowClause = null)
    {
        ScalarOp Bind(ScalarExpression expression) => BindScalar(expression, ctx, scope);

        var star = call.Parameters is [ColumnReferenceExpression { ColumnType: ColumnType.Wildcard }];
        var arguments = new List<ScalarOp>();
        if (!star)
        {
            arguments.AddRange(call.Parameters.Select(Bind));
        }

        foreach (var pair in call.JsonParameters)
        {
            arguments.Add(Bind(pair.JsonKeyName));
            arguments.Add(Bind(pair.JsonValue));
        }

        var within = call.WithinGroupClause?.OrderByClause?.OrderByElements ?? call.JsonOrderByClause?.OrderByElements;
        var shape = window is { } resolved
            ? new WindowShape(
                EquatableList.From((resolved.Partitions ?? []).Select(Bind)),
                EquatableList.From((resolved.Order?.OrderByElements ?? []).Select(element => Bind(element.Expression))),
                call.OverClause.WindowFrameClause is not null,
                call.OverClause.WindowName is not null)
            {
                Named = NamedWindowOf(call.OverClause, windowClause),
            }
            : null;
        var treatment = call.IgnoreRespectNulls is { Count: > 0 } words
            ? string.Equals(words[0].Value, "IGNORE", StringComparison.OrdinalIgnoreCase)
            : (bool?)null;

        return new ScaAggFunc(
            call.FunctionName.Value,
            arguments.Count > 0 ? arguments[0] : null,
            call.UniqueRowFilter == UniqueRowFilter.Distinct)
        {
            Call = new AggregateCall(
                EquatableList.From(arguments),
                star,
                within is null ? null : EquatableList.From(within.Select(element => Bind(element.Expression))),
                within is [{ SortOrder: SortOrder.Descending }],
                shape,
                treatment)
            {
                All = call.UniqueRowFilter == UniqueRowFilter.All,
                ReturnsJson = call.ReturnType is [var returned]
                    && string.Equals(returned.Name?.BaseIdentifier.Value, "json", StringComparison.OrdinalIgnoreCase),
            },
        };
    }

    private static NamedWindow? NamedWindowOf(OverClause over, WindowClause? clause)
    {
        static WindowClauses Clauses(IList<ScalarExpression>? partitions, OrderByClause? order, WindowFrameClause? frame) =>
            new(partitions is { Count: > 0 }, order is not null, frame is not null);

        var (error, resolved) = NamedWindowCheck.Resolve(
            [.. (clause?.WindowDefinition ?? []).Select(definition => new WindowDefinitionShape(
                definition.WindowName.Value,
                definition.RefWindowName?.Value,
                Clauses(definition.Partitions, definition.OrderByClause, definition.WindowFrameClause)))]);
        if (over.WindowName?.Value is not { } name)
        {
            return error is null ? null : new NamedWindow(error, null, Clauses(over.Partitions, over.OrderByClause, over.WindowFrameClause), true);
        }

        return new NamedWindow(
            error,
            resolved.TryGetValue(name, out var found) ? found : null,
            Clauses(over.Partitions, over.OrderByClause, over.WindowFrameClause),
            clause is not null);
    }
}
