using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class SelectBinder
{
    private const int TooManyAssignedColumns = 361;

    private const int AssignedColumnLimit = 4096;

    private const int RepeatedAssignedColumn = 264;


    private const int ModifiedColumnRejected = 37501;

    private const byte XmlCode = 0xf1;

    private const int MethodCallClass = 0x58;

    private const int UserDefinedPropertyClass = 0x6b;

    internal IReadOnlyList<TableColumnValueReference> BindAssignedColumns(IReadOnlyList<BoundExpression> assignments, ModificationTarget target)
    {
        var scope = new SelectFrame(null) { NameSpace = target.Space };
        var columns = new List<TableColumnValueReference>();
        foreach (var assignment in assignments)
        {
            var bound = BindScalar(assignment.Children[0]!, scope, SelectScalarBinding.NoContext);
            assignment.Children[0] = bound;
            AbandonAfterErrors();
            var column = (TableColumnValueReference)((IdentifierOperator)bound.Operator).Value;
            if (column.RejectsModification)
            {
                Fail(ModifiedColumnRejected, bound.Operator.LineNumber, column.Name);
            }

            if (session.Settings.InternalColumnAssignment)
            {
                throw new NotSupportedException("the column fix up of an internal assignment after ALTER TABLE");
            }

            columns.Add(column);
        }

        AbandonAfterErrors();
        return columns;
    }

    internal TableBinding ResolveAssignedTable(IReadOnlyList<TableColumnValueReference> columns, bool viewAnchorTarget)
    {
        var table = ModificationTargetChecks.SingleAssignedTable(columns, viewAnchorTarget, session);
        CheckSpecialTarget(table);
        ModificationTargetChecks.CheckResolved(table, session);
        return table;
    }

    internal BoundExpression BindAssignedValues(
        IReadOnlyList<BoundExpression> assignments,
        IReadOnlyList<TableColumnValueReference> columns,
        BoundExpression input,
        SelectFrame frame)
    {
        var elements = new BoundExpression?[assignments.Count];
        for (var index = 0; index < assignments.Count; index++)
        {
            var value = BindScalar(assignments[index].Children[1]!, frame, SelectScalarBinding.NoContext);
            assignments[index].Children[1] = value;
            AbandonAfterErrors();
            var column = columns[index];
            if (column.Type.Xvt is XmlCode or TdsTypeCode.UserDefined || value.Operator.ClassNo is MethodCallClass or UserDefinedPropertyClass)
            {
                throw new NotSupportedException("a partial update of an assigned column");
            }

            var projected = new ComputedValueReference(column.Name, column.CollationWord, false) { Names = ColumnNames, IsMutator = true };
            var element = new BoundExpression(new SelectElementOperator(Arena, value.Operator.LineNumber, projected), value);
            projected.Element = element;
            elements[index] = element;
        }

        var line = input.Operator.LineNumber;
        return new BoundExpression(
            new ProjectOperator(Arena, BoundClassCode.Project, line),
            input,
            new BoundExpression(new ElementListOperator(Arena, line), elements));
    }

    internal void ProcessTargetColumns(BoundExpression projected, IReadOnlyList<TableColumnValueReference> columns, TableBinding table)
    {
        var elements = projected.Children[1]!.Children;
        var assigned = new HashSet<int>();
        for (var index = 0; index < columns.Count; index++)
        {
            var column = columns[index];
            var element = elements[index]!;
            var line = element.Operator.LineNumber;
            if (!assigned.Add(column.Ordinal))
            {
                Fail(RepeatedAssignedColumn, line, column.Name);
            }

            if (table.IsMemoryOptimized)
            {
                throw new NotSupportedException("the column update check of a memory optimized table");
            }

            CheckAssignableColumn(table, column, line);
            if (!HasErrors)
            {
                ConvertToColumn(element, column);
            }
        }

        AbandonAfterErrors();
    }

    private void CheckAssignableColumn(TableBinding table, TableColumnValueReference column, uint line)
    {
        var relation = table.Found?.Relation ?? throw new NotSupportedException("assignment to a column without a relation");
        var identity = relation.IdentityColumn?.Ordinal == column.Ordinal;
        ModificationTargetChecks.CheckAssignable(column, identity, line, session.Settings, session);
    }

    private void ConvertToColumn(BoundExpression element, TableColumnValueReference column)
    {
        var child = element.Children[0]!;
        var source = child.Operator.Type;
        var flags = (byte)((column.Type.Flags & ~NotNullFlag) | (source.Flags & NotNullFlag));
        var target = new CastTarget(column.Type with { Flags = flags }, 0, ImplicitLabel, 0);
        var insertion = ImplicitCastInsertion.Plan(source, child.Operator.Coercibility, target, true, true, false, session);
        if (insertion.ErrorNumber != 0)
        {
            session.Report(ConversionErrorReport.Create(insertion.ErrorNumber, source, target.Type, column.Table.DisplayName, column.Name, child.Operator.LineNumber));
            return;
        }

        switch (insertion.Outcome)
        {
            case CastOutcome.NullRetyped:
                child.Operator.SetType(insertion.Target);
                child.Operator.Coercibility = insertion.Coercibility;
                break;
            case CastOutcome.ConversionAdded:
                var request = new ConvertRequest(Arena, insertion.Target, child, insertion.Coercibility, insertion.ConversionFlags, insertion.Style, null);
                var converted = ConvertNodeBinding.Generate(request, session);
                converted.Operator.TypeDerived = true;
                element.Children[0] = converted;
                break;
        }
    }

    internal void CheckAssignedCount(int count)
    {
        if (count > AssignedColumnLimit)
        {
            Fail(TooManyAssignedColumns, 0, AssignedColumnLimit);
            AbandonAfterErrors();
        }
    }
}
