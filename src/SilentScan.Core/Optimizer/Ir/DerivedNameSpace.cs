namespace SilentScan.Core.Optimizer.Ir;

public sealed class BoundDerivedTableNameSpace : DerivedTableNameSpace
{
    public const int NoTableToSelectFrom = 263;

    public const int UnnamedColumn = 8155;

    public const int RepeatedColumnName = 8156;

    public const int MoreColumnsThanListed = 8158;

    public const int FewerColumnsThanListed = 8159;

    private const int ErrorSeverity = 16;

    private const int FatalSeverity = 25;

    private const int UnnamedColumnState = 2;

    private const int NoTableState = 3;

    private BoundDerivedTableNameSpace(ColumnLookupSession session, ColumnNameSpace child)
        : base(session, child)
    {
    }

    public bool UnderJoin { get; set; }

    public static BoundDerivedTableNameSpace Create(
        ColumnLookupSession session,
        ColumnNameSpace child,
        string name,
        IReadOnlyList<string>? columnNames,
        uint line,
        IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(errors);
        var count = child.ColumnCount();
        if (count == -1)
        {
            Report(errors, NoTableToSelectFrom, NoTableState, line);
            count = 0;
        }

        ColumnHash? renamed = null;
        if (columnNames is not null)
        {
            renamed = Rename(session, child, count, name, columnNames, line, errors);
        }
        else
        {
            NameColumns(child, count, name, line, errors);
        }

        if ((renamed ?? HashOf(child))?.Duplicate is { } repeated)
        {
            Report(errors, RepeatedColumnName, 1, line, repeated.Name, name);
        }

        return new BoundDerivedTableNameSpace(session, child)
        {
            Alias = new ObjectNameParts(null, null, null, name, 1),
            OwnColumnsFlag = columnNames is null ? (byte)0 : (byte)1,
            Columns = renamed,
            Count = count,
        };
    }

    private static ColumnHash Rename(
        ColumnLookupSession session,
        ColumnNameSpace child,
        int count,
        string name,
        IReadOnlyList<string> columnNames,
        uint line,
        IEngineErrorSink errors)
    {
        if (columnNames.Count != count)
        {
            var number = count < columnNames.Count ? FewerColumnsThanListed : MoreColumnsThanListed;
            Report(errors, number, 1, line, name);
            errors.Report(new EngineError(number, FatalSeverity, 1) { Line = line });
            throw new EngineErrorException(number);
        }

        var columns = new ColumnHash(session.CurrentDatabaseNames);
        child.StartColumns();
        for (var index = 0; index < count; index++)
        {
            var column = Next(child);
            column.Name = columnNames[index];
            columns.Add(column);
        }

        return columns;
    }

    private static void NameColumns(ColumnNameSpace child, int count, string name, uint line, IEngineErrorSink errors)
    {
        child.StartColumns();
        for (var index = 0; index < count; index++)
        {
            var column = Next(child);
            SetTableName(column, name);
            if (column.Name.Length == 0)
            {
                Report(errors, UnnamedColumn, UnnamedColumnState, line, index + 1, name);
            }
        }
    }

    private static ValueReference Next(ColumnNameSpace child) =>
        child.NextColumn() ?? throw new InvalidOperationException("A name space returned no column.");

    private static ColumnHash? HashOf(ColumnNameSpace child) => child switch
    {
        QuerySpecificationNameSpace specification => specification.Columns,
        UnionNameSpace union => union.Columns,
        _ => throw new NotSupportedException($"duplicate columns of {child.GetType().Name}"),
    };

    private static void SetTableName(ValueReference column, string name)
    {
        if (column is ComputedValueReference computed)
        {
            computed.Qualifier = [name];
        }
    }

    private static void Report(IEngineErrorSink errors, int number, int state, uint line, params object[] arguments) =>
        errors.Report(new EngineError(number, ErrorSeverity, state, arguments) { Line = line });
}
