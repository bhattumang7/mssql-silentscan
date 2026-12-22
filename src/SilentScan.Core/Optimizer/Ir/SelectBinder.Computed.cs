using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir.Operators;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class SelectBinder
{
    private void ProjectComputedColumns(BoundExpression node, GetOperator operation, TableBinding table, SelectFrame frame)
    {
        if (table.ComputedColumns.Count == 0)
        {
            return;
        }

        var declared = lookup.Declared[table];
        var builder = new QueryTreeBuilder(session, Arena);
        var own = new SelectFrame(null) { NameSpace = frame.NameSpace };
        var elements = new List<BoundExpression>();
        foreach (var ordinal in table.ComputedColumns)
        {
            var column = declared[ordinal];
            var expression = builder.Scalar(ParseDefinition(column.ComputedDefinitionText, column.Name));
            expression = BindScalar(expression, own, SelectScalarBinding.NoContext);
            table.ComputedExpressions.Add(expression);
            lookup.Replace(table, ordinal, new TableColumnValueReference(column.Name, expression.Operator.Type, table, ordinal, ColumnNames));
            var value = new ComputedValueReference(column.Name, 0, false) { Names = ColumnNames };
            var element = new BoundExpression(new SelectElementOperator(Arena, operation.LineNumber, value), expression);
            value.Element = element;
            elements.Add(element);
        }

        node.Replacement = new BoundExpression(
            new ProjectOperator(Arena, BoundClassCode.Project, operation.LineNumber),
            new BoundExpression(operation),
            new BoundExpression(new ElementListOperator(Arena, operation.LineNumber), [.. elements]));
    }

    private static ScalarExpression ParseDefinition(string? text, string column)
    {
        var parsed = text is null ? null : SqlScriptParser.ParseText(column, $"SELECT {text};");
        var statement = parsed is { Errors.Count: 0 }
            ? (parsed.Fragment as TSqlScript)?.Batches.SelectMany(batch => batch.Statements).OfType<SelectStatement>().SingleOrDefault()
            : null;
        return (statement?.QueryExpression as QuerySpecification)?.SelectElements is [SelectScalarExpression element]
            ? element.Expression
            : throw new NotSupportedException($"definition of computed column {column}");
    }
}
