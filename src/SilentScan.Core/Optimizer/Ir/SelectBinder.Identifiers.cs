using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class SelectBinder
{
    internal void BindIdentifier(IdentifierOperator identifier, MultiPartValueReference name, SelectFrame frame)
    {
        var parts = name.Parts;
        if (parts.Count > 3)
        {
            throw new NotSupportedException("column name with a database or property part");
        }

        ObjectNameParts? prefix = parts.Count == 1
            ? null
            : new ObjectNameParts(null, null, parts.Count == 3 ? parts[0] : null, parts[^2], parts.Count - 1);
        var scope = new NameLookupScope { Session = lookup, NameSpace = frame.NameSpace, Parent = frame.Outer };
        var result = new LookupResult();
        switch (scope.LookupColumn(ColumnAttributes.None, new ColumnQualifier(0, 0, prefix, 0, 0, 0, 0), parts[^1], result))
        {
            case ColumnLookupStatus.Found:
                var column = result.RequireColumn() as TableColumnValueReference
                    ?? throw new NotSupportedException("column that is not a table column");
                identifier.Value = column;
                identifier.SetType(column.Type);
                identifier.Coercibility = ImplicitLabel;
                break;
            case ColumnLookupStatus.Missing:
                Fail(InvalidColumn, identifier.LineNumber, parts[^1]);
                break;
            case ColumnLookupStatus.Ambiguous:
                Fail(AmbiguousColumn, identifier.LineNumber, parts[^1]);
                break;
            default:
                throw new NotSupportedException("multi-part name that no table prefix matches");
        }
    }

    private void Fail(int number, uint line, params object[] arguments)
    {
        session.Report(new EngineError(number, ErrorSeverity, 1, arguments) { Line = line });
    }
}
