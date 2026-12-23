using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Ir;

public sealed class DefinedColumn
{
    private const byte NotNullFlag = 1;

    private const byte ByteOrderedFlag = 8;

    private const ushort MaxLength = 0xffff;

    private const uint VectorMarker = 0xff;

    public required string Name { get; init; }

    public required int ColumnId { get; init; }

    public required TypeInfo Type { get; set; }

    public required SqlType SqlType { get; init; }

    public bool Computed { get; init; }

    public bool Persisted { get; init; }

    public bool Identity { get; set; }

    public bool NotForReplication { get; set; }

    public bool RowGuid { get; set; }

    public bool HasDefault { get; set; }

    public bool DeclaredNull { get; init; }

    public bool DeclaredNotNull { get; private set; }

    public bool NullabilityUnknown { get; set; }

    public uint PropertyFlags { get; init; }

    public bool NotNullable => (Type.Flags & NotNullFlag) != 0;

    public bool IsLargeObject => IsLargeObjectType(Type);

    public bool IsInvalidKeyType =>
        IsLargeObject
        || (Type.Xvt == TdsTypeCode.UserDefined && (Type.Flags & ByteOrderedFlag) == 0)
        || (Type.Xvt == TdsTypeCode.VarBinary && Type.Dword4 == VectorMarker);

    public DefinedColumn AsExisting() => new()
    {
        Name = Name,
        ColumnId = ColumnId,
        Type = Type,
        SqlType = SqlType,
        Computed = Computed,
        Persisted = Persisted,
        Identity = Identity,
        NotForReplication = NotForReplication,
        RowGuid = RowGuid,
        HasDefault = HasDefault,
        DeclaredNull = !NotNullable,
        DeclaredNotNull = NotNullable,
        NullabilityUnknown = NullabilityUnknown,
        PropertyFlags = PropertyFlags,
    };

    public void ForceNotNull()
    {
        DeclaredNotNull = true;
        NullabilityUnknown = false;
        Type = Type with { Flags = (byte)(Type.Flags | NotNullFlag) };
    }

    public NotSupportedException UnknownNullability() => new($"The nullability of column {Name} has no known value.");

    private static bool IsLargeObjectType(TypeInfo type) =>
        type.Xvt is TdsTypeCode.Xml or TdsTypeCode.Text or TdsTypeCode.NText or TdsTypeCode.Image or TdsTypeCode.Json
        || type.Length == MaxLength;
}
