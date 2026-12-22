using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct ColumnSourceId(int DatabaseId, int ObjectId);

public abstract class ColumnValueReference : ValueReference
{
    public const byte ColumnKind = 2;

    protected ColumnValueReference(string name, int collationWord)
        : base(name, collationWord)
    {
    }

    public override byte Kind => ColumnKind;

    public ColumnSourceId? Source { get; init; }

    public abstract override int ColumnId();

    public abstract bool DescribesColumn();
}

public sealed class ScannedColumnValueReference : ColumnValueReference
{
    public ScannedColumnValueReference(string name, int collationWord)
        : base(name, collationWord)
    {
    }

    public string? TableName { get; init; }

    public override int ColumnId() => throw new NotSupportedException("column number of a scanned column");

    public override bool DescribesColumn() => false;
}

public readonly record struct ConvertRequest(object Arena, TypeInfo Target, BoundExpression Child, byte Coercibility, uint Flags, int Style, ValueReference? Column);

public interface IConvertBindEnvironment : ILineContextSource
{
    ConvertOperator CreateConvertOperator(object arena, TypeInfo target, uint flags, int style, uint lineNumber);

    ICatalogAccess OpenReadOnlyMetadata();
}

public static class ConvertNodeBinding
{
    private const byte EncryptedFlag = 0x10;

    public static BoundExpression Generate(ConvertRequest request, IConvertBindEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var convert = environment.CreateConvertOperator(request.Arena, request.Target, request.Flags, request.Style, environment.LineContext.Read());
        if (convert.RecordsColumnSource)
        {
            RecordColumnSource(convert, request.Column, environment);
        }

        convert.Coercibility = request.Coercibility;
        return new BoundExpression(convert, request.Child);
    }

    private static void RecordColumnSource(ConvertOperator convert, ValueReference? reference, IConvertBindEnvironment environment)
    {
        if (reference is not { Kind: ColumnValueReference.ColumnKind } || reference is not ColumnValueReference { Source: { } source } column)
        {
            return;
        }

        var columnId = column.ColumnId();
        convert.SourceDatabaseId = source.DatabaseId;
        convert.SourceObjectId = source.ObjectId;
        convert.SourceColumnId = columnId;
        if (!column.DescribesColumn())
        {
            return;
        }

        var found = ColumnNameLookup.Find(
            source.ObjectId,
            column.ColumnId(),
            source.DatabaseId,
            null,
            environment.OpenReadOnlyMetadata,
            true,
            BoundOperator.EmptyType);
        convert.KeepsColumnType = ColumnTypeKept(convert.Type, found);
    }

    private static bool ColumnTypeKept(TypeInfo target, ColumnDescription column)
    {
        var ordinal = target.Ordinal ?? throw new ArgumentOutOfRangeException(nameof(target));
        if (!ConversionTables.IsString(ordinal) && !ConversionTables.IsWideString(ordinal))
        {
            return false;
        }

        if ((target.Flags & EncryptedFlag) != 0 && target.Xvt != TdsTypeCode.UserDefined)
        {
            return false;
        }

        return column.Found && TypeInfoEquality.IsEqual(column.Type, target, false, false, true);
    }
}
