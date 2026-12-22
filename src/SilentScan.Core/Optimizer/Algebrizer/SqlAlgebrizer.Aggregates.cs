using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Algebrizer;

public static partial class SqlAlgebrizer
{
    private static ScaAggFunc BindAggregateCall(
        FunctionCall call,
        AlgebrizerContext ctx,
        BindScope scope,
        (IList<ScalarExpression>? Partitions, OrderByClause? Order, WindowFrameClause? Frame)? window)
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

        var within = call.WithinGroupClause?.OrderByClause?.OrderByElements;
        var shape = window is { } resolved
            ? new WindowShape(
                EquatableList.From((resolved.Partitions ?? []).Select(Bind)),
                EquatableList.From((resolved.Order?.OrderByElements ?? []).Select(element => Bind(element.Expression))),
                resolved.Frame is not null,
                call.OverClause.WindowName is not null)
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
                treatment),
        };
    }
}
