namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct ColumnDescription(bool Found, string Name, int NameByteLength, TypeInfo Type);

public interface IColumnMetadataSource
{
    IColumnMetadataDatabase? FindDatabase(int databaseId);
}

public interface IColumnMetadataDatabase
{
    IColumnMetadataObject? FindObject(int objectId);
}

public interface IColumnMetadataObject
{
    IColumnMetadataColumns? Columns();
}

public interface IColumnMetadataColumns
{
    IColumnMetadataColumn? FindColumn(int columnId);
}

public interface IColumnMetadataColumn
{
    string Name { get; }

    TypeInfo Type();
}

public static class ColumnNameLookup
{
    public const int NameBufferBytes = 0x100;

    public static ColumnDescription Find(
        int objectId,
        int columnId,
        int databaseId,
        IColumnMetadataSource? source,
        Func<IColumnMetadataSource> openReadOnlySource,
        bool wantType,
        TypeInfo untouchedType = default)
    {
        ArgumentNullException.ThrowIfNull(openReadOnlySource);
        var metadata = source ?? openReadOnlySource();
        var column = metadata.FindDatabase(databaseId)?.FindObject(objectId)?.Columns()?.FindColumn(columnId);
        if (column is null)
        {
            return new ColumnDescription(false, string.Empty, 0, untouchedType);
        }

        var name = column.Name;
        var bytes = name.Length * sizeof(char);
        if (bytes > NameBufferBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(columnId));
        }

        return new ColumnDescription(true, name, bytes, wantType ? column.Type() : untouchedType);
    }
}
