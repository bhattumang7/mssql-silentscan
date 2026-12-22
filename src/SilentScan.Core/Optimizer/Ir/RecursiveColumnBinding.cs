namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct ColumnTypeDescriptor(byte TypeCode, byte FlagByte);

public interface IAnchorColumn
{
    string Name { get; }

    ColumnTypeDescriptor Type { get; }

    bool AcceptsAssignedType { get; }

    bool Nullability { get; }

    int CollationValue { get; }

    byte ColumnFlags { get; }

    void AssignType(byte typeCode, bool nullable);

    ColumnTypeDescriptor BuildType(bool nullable);
}

public sealed record RecursiveColumn(int Id, string Name, int DefaultCollation, int CollationValue, ColumnTypeDescriptor Type, byte ColumnFlags);

public sealed record RecursiveColumnSet(
    IReadOnlyList<IAnchorColumn> Anchor,
    IReadOnlyList<RecursiveColumn> Recursive,
    IReadOnlyList<RecursiveColumn> Working,
    IReadOnlyList<TableBindError> Errors);

public static class RecursiveColumnBinding
{
    public const int UntypedAnchorColumn = 11502;

    public const byte IntTypeCode = 0x38;

    private const byte UnresolvedTypeCode = 0;

    private const byte NullTypeCode = 0x1f;

    private const byte CopiedColumnFlag = 4;

    private const byte ClearedTypeFlag = 1;

    public static RecursiveColumnSet Bind(
        IReadOnlyList<IAnchorColumn> anchorColumns,
        Func<bool> queryHasErrors,
        Func<int> defaultCollation,
        ref int columnCounter)
    {
        ArgumentNullException.ThrowIfNull(anchorColumns);
        ArgumentNullException.ThrowIfNull(queryHasErrors);
        ArgumentNullException.ThrowIfNull(defaultCollation);
        var anchor = new List<IAnchorColumn>();
        var recursive = new List<RecursiveColumn>();
        var working = new List<RecursiveColumn>();
        var errors = new List<TableBindError>();
        foreach (var column in anchorColumns)
        {
            anchor.Add(column);
            if (!queryHasErrors() && column.Type.TypeCode == UnresolvedTypeCode)
            {
                errors.Add(new TableBindError(UntypedAnchorColumn, 16, 11));
            }

            if (column.Type.TypeCode == NullTypeCode && column.AcceptsAssignedType)
            {
                column.AssignType(IntTypeCode, false);
            }

            var built = column.BuildType(column.Nullability);
            var type = built with { FlagByte = (byte)(built.FlagByte & ~ClearedTypeFlag) };
            var collation = column.CollationValue;
            recursive.Add(Create(column, type, collation, defaultCollation(), ref columnCounter));
            working.Add(Create(column, type, collation, defaultCollation(), ref columnCounter));
        }

        return new RecursiveColumnSet(anchor, recursive, working, errors);
    }

    private static RecursiveColumn Create(IAnchorColumn column, ColumnTypeDescriptor type, int collation, int defaultCollation, ref int counter)
    {
        counter++;
        return new RecursiveColumn(counter, column.Name, defaultCollation, collation, type, (byte)(column.ColumnFlags & CopiedColumnFlag));
    }
}
