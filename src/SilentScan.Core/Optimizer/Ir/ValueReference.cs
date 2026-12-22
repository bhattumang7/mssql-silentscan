namespace SilentScan.Core.Optimizer.Ir;

public static class ValueReferenceKind
{
    public const byte RemoteTableColumn = 4;

    public const byte Variable = 0xc;

    public const byte FixedColumn = 0xe;

    public const byte MultiPartColumn = 0xf;
}

public abstract class ValueReference
{
    protected ValueReference(string name, int collationWord)
    {
        Name = name;
        CollationWord = collationWord;
    }

    public abstract byte Kind { get; }

    public uint Number { get; set; }

    public string Name { get; set; }

    public int CollationWord { get; }

    public byte NameFlags { get; set; }

    public NameLookupScope? Owner { get; set; }

    public virtual IEqualityComparer<string> NameComparer => throw Unported(nameof(NameComparer));

    public virtual ColumnTypeDescriptor TypeDescriptor => throw Unported(nameof(TypeDescriptor));

    public virtual byte TypeByte => TypeDescriptor.TypeCode;

    public virtual TableBinding? OwnerTable => throw Unported(nameof(OwnerTable));

    public virtual bool IsIdentity => throw Unported(nameof(IsIdentity));

    public virtual bool IsRowGuid => throw Unported(nameof(IsRowGuid));

    public virtual bool IsFullTextKey => throw Unported(nameof(IsFullTextKey));

    public virtual bool RequiresReadNotice => throw Unported(nameof(RequiresReadNotice));

    public virtual bool WaivesReadNotice => throw Unported(nameof(WaivesReadNotice));

    public virtual bool HasFirstExtendedTrait => throw Unported(nameof(HasFirstExtendedTrait));

    public virtual bool HasThirdExtendedTrait => throw Unported(nameof(HasThirdExtendedTrait));

    public virtual bool HasFourthExtendedTrait => throw Unported(nameof(HasFourthExtendedTrait));

    public virtual bool HasFirstSubstitutionTrait => throw Unported(nameof(HasFirstSubstitutionTrait));

    public virtual bool HasSecondSubstitutionTrait => throw Unported(nameof(HasSecondSubstitutionTrait));

    public virtual bool IsDeltaOwnColumn => throw Unported(nameof(IsDeltaOwnColumn));

    public virtual bool AcceptsAssignedType => throw Unported(nameof(AcceptsAssignedType));

    public virtual bool Nullability => throw Unported(nameof(Nullability));

    public virtual int CollationValue => throw Unported(nameof(CollationValue));

    public virtual byte TypeColumnFlags => throw Unported(nameof(TypeColumnFlags));

    public virtual int ColumnId() => throw Unported(nameof(ColumnId));

    public virtual void MarkNullExtended() => throw Unported(nameof(MarkNullExtended));

    public virtual void ApplySourceMode(int mode) => throw Unported(nameof(ApplySourceMode));

    public virtual ValueReference TableColumn() => throw Unported(nameof(TableColumn));

    public virtual ValueReference? BaseColumn() => throw Unported(nameof(BaseColumn));

    public virtual void AssignType(byte typeCode, bool nullable) => throw Unported(nameof(AssignType));

    public virtual ColumnTypeDescriptor BuildType(bool nullable) => throw Unported(nameof(BuildType));

    private NotSupportedException Unported(string member) => new($"{member} is not ported for {GetType().Name}");

    protected void CopyNameFlags(ValueReference source, byte mask) => NameFlags = (byte)((NameFlags & ~mask) | (source.NameFlags & mask));
}

public sealed class FixedColumnValueReference : ValueReference
{
    private const byte CopiedNameFlags = 4 | 8;

    public FixedColumnValueReference(string name, int collationWord, IReadOnlyList<string>? objectName, int columnWord)
        : base(name, collationWord)
    {
        ObjectName = objectName;
        ColumnWord = columnWord;
    }

    public override byte Kind => ValueReferenceKind.FixedColumn;

    public IReadOnlyList<string>? ObjectName { get; set; }

    public byte ObjectNameDropped { get; set; }

    public int ColumnWord { get; }

    public FixedColumnValueReference Copy()
    {
        var copy = new FixedColumnValueReference(Name, CollationWord, ObjectName is null ? null : [.. ObjectName], ColumnWord);
        copy.CopyNameFlags(this, CopiedNameFlags);
        return copy;
    }
}

public sealed class MultiPartValueReference : ValueReference
{
    private const byte CopiedNameFlags = 2 | 4 | 8;

    public MultiPartValueReference(string name, int collationWord, IReadOnlyList<string> parts)
        : base(name, collationWord) => Parts = parts;

    public override byte Kind => ValueReferenceKind.MultiPartColumn;

    public IReadOnlyList<string> Parts { get; }

    public MultiPartValueReference Copy(ICopyEnvironment environment)
    {
        IReadOnlyList<string> parts = [.. Parts];
        var copy = new MultiPartValueReference(environment.ComposeName(parts), CollationWord, parts);
        copy.CopyNameFlags(this, CopiedNameFlags);
        return copy;
    }
}

public sealed class VariableValueReference : ValueReference
{
    public VariableValueReference(string name, int collationWord)
        : base(name, collationWord)
    {
    }

    public override byte Kind => ValueReferenceKind.Variable;

    public ulong Word80 { get; set; }

    public TypeInfo DeclaredType { get; set; } = TypeInfoConstruction.Init(0);

    public ushort VariableBits { get; set; }

    public uint WordB8 { get; set; }

    public VariableValueReference Copy() => new(Name, CollationWord)
    {
        Word80 = Word80,
        DeclaredType = DeclaredType,
        VariableBits = VariableBits,
        WordB8 = WordB8,
    };
}

public sealed class RemoteTableValueReference : ValueReference
{
    private const byte CopiedSourceBit = 1;

    private const byte CopiedTableFlags = 1 | 2 | 0x10 | 0x20;

    private const byte CopiedNameFlags = 2 | 4 | 8;

    public RemoteTableValueReference(string name, int collationWord, TableMetadata? table, TypeInfo remoteType, uint word138)
        : base(name, collationWord)
    {
        Table = table;
        RemoteType = remoteType;
        Word138 = word138;
    }

    public override byte Kind => ValueReferenceKind.RemoteTableColumn;

    public TableMetadata? Table { get; }

    public TypeInfo RemoteType { get; }

    public uint Word138 { get; }

    public byte TableFlags { get; set; }

    public byte SourceFlags { get; set; }

    public string? DerivedTableName { get; set; }

    public RemoteTableValueReference Copy(ICopyEnvironment environment)
    {
        var copy = new RemoteTableValueReference(Name, CollationWord, Table, RemoteType, Word138);
        environment.InitializeRemoteReference(copy);
        environment.ApplyRemoteColumnType(copy, this);
        copy.TableFlags = (byte)((copy.TableFlags & ~CopiedTableFlags) | (TableFlags & CopiedTableFlags));
        copy.CopyNameFlags(this, CopiedNameFlags);
        copy.SourceFlags = (byte)((copy.SourceFlags & ~CopiedSourceBit) | (SourceFlags & CopiedSourceBit));
        if (DerivedTableName is { } derived)
        {
            environment.SetDerivedTableName(copy, derived);
        }

        copy.CopyNameFlags(this, CopiedNameFlags);
        if (environment.RemoteSourceNeedsExtraStep(this))
        {
            environment.ApplyRemoteExtraStep(copy);
        }

        return copy;
    }
}
