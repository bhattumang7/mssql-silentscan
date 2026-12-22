namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct ColumnTypeDescriptor(byte TypeCode, byte FlagByte);

public sealed record RecursiveColumn(int Id, string Name, int DefaultCollation, int CollationValue, ColumnTypeDescriptor Type, byte ColumnFlags);

public sealed record RecursiveColumnSet(
    IReadOnlyList<ValueReference> Anchor,
    IReadOnlyList<RecursiveColumn> Recursive,
    IReadOnlyList<RecursiveColumn> Working);

public static class RecursiveColumnBinding
{
    public const int UntypedAnchorColumn = 11502;

    public const byte IntTypeCode = 0x38;

    private const byte UnresolvedTypeCode = 0;

    private const byte NullTypeCode = 0x1f;

    private const byte CopiedColumnFlag = 4;

    private const byte ClearedTypeFlag = 1;

    public static RecursiveColumnSet Bind(
        IReadOnlyList<ValueReference> anchorColumns,
        Func<bool> queryHasErrors,
        Func<int> defaultCollation,
        IEngineErrorSink errors,
        ref int columnCounter)
    {
        ArgumentNullException.ThrowIfNull(errors);
        ArgumentNullException.ThrowIfNull(anchorColumns);
        ArgumentNullException.ThrowIfNull(queryHasErrors);
        ArgumentNullException.ThrowIfNull(defaultCollation);
        var anchor = new List<ValueReference>();
        var recursive = new List<RecursiveColumn>();
        var working = new List<RecursiveColumn>();
        foreach (var column in anchorColumns)
        {
            anchor.Add(column);
            if (!queryHasErrors() && column.TypeDescriptor.TypeCode == UnresolvedTypeCode)
            {
                errors.Report(new EngineError(UntypedAnchorColumn, 16, 11));
            }

            if (column.TypeDescriptor.TypeCode == NullTypeCode && column.AcceptsAssignedType)
            {
                column.AssignType(IntTypeCode, false);
            }

            var built = column.BuildType(column.Nullability);
            var type = built with { FlagByte = (byte)(built.FlagByte & ~ClearedTypeFlag) };
            var collation = column.CollationValue;
            recursive.Add(Create(column, type, collation, defaultCollation(), ref columnCounter));
            working.Add(Create(column, type, collation, defaultCollation(), ref columnCounter));
        }

        return new RecursiveColumnSet(anchor, recursive, working);
    }

    private static RecursiveColumn Create(ValueReference column, ColumnTypeDescriptor type, int collation, int defaultCollation, ref int counter)
    {
        counter++;
        return new RecursiveColumn(counter, column.Name, defaultCollation, collation, type, (byte)(column.TypeColumnFlags & CopiedColumnFlag));
    }
}
