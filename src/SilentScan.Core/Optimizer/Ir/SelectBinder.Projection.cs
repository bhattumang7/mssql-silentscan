using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class SelectBinder
{
    internal IEqualityComparer<string> ColumnNames => lookup.CurrentDatabaseNames;

    internal ValueReference BindElement(BoundExpression element, SelectFrame frame)
    {
        var value = ((SelectElementOperator)element.Operator).Value;
        var expression = BindScalar(element.Children[0]!, frame, SelectScalarBinding.NoContext);
        element.Children[0] = expression;
        value.Element = element;
        ((ComputedValueReference)value).Names = ColumnNames;
        if (frame.Grouping is { } grouping)
        {
            CheckGrouping([expression], grouping, SelectClause);
        }
        else
        {
            frame.UngroupedColumn |= ReferencesColumn(expression);
        }

        return value;
    }

    internal QuerySpecificationNameSpace SelectListSpace(ColumnHash columns, IReadOnlyList<ValueReference> values) => new(lookup, columns, values);

    internal BoundExpression GenDistinct(BoundExpression input, IReadOnlyList<ValueReference> columns)
    {
        foreach (var column in columns.Cast<ComputedValueReference>())
        {
            var expression = column.Element!.Children[0]!;
            var type = expression.Operator.Type;
            if (ComparableTypes.IsComparable(type, session.Settings.ComparesVectorsUnderInternalSecurity, _ => true))
            {
                continue;
            }

            var number = TypeComparabilityCheck.IsCharacter(type) ? DistinctCollationError : DistinctTypeError;
            Report(new EngineError(number, ErrorSeverity, 1, column.Name) { Line = expression.Operator.LineNumber });
        }

        var distinct = new GroupByOperator(Arena, BoundClassCode.GroupBy, input.Operator.LineNumber);
        foreach (var column in columns)
        {
            distinct.Grouping.Add(column);
        }

        return new BoundExpression(distinct, input);
    }
}
