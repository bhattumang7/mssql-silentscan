namespace SilentScan.Core.Optimizer.Ir;

public enum ColumnLookupStatus
{
    OtherQualifier = 0,
    Missing = 1,
    MissingFullTextKey = 2,
    Ambiguous = 3,
    Found = 4,
}

public static class ColumnAttributes
{
    public const int None = 0;

    public const int Special4 = 4;

    public const int Special400 = 0x400;

    public const int RowVersion = 0x800;

    public const int Special1000 = 0x1000;

    public const int Identity = 0x2000;

    public const int RowGuid = 0x4000;

    public const int FullTextKey = 0x8000;

    public const int Special10000 = 0x10000;

    public const int Special20000 = 0x20000;

    public const int OutputSourceColumn = 0x40000;

    public const int SystemColumn = 0x80000;

    public const int ColumnstoreIndexColumn = 0x100000;

    public const int Special200000 = 0x200000;

    public const int Special400000 = 0x400000;

    public const int FirstExtended = 0x800000;

    public const int SecondExtended = 0x1000000;

    public const int ThirdExtended = 0x2000000;

    public const int FourthExtended = 0x4000000;

    public static bool IsAttributeColumn(int attribute) =>
        attribute is Identity or RowGuid or RowVersion or FullTextKey or FirstExtended or SecondExtended or ThirdExtended or FourthExtended;
}

public sealed record ObjectNameParts(string? Server, string? Database, string? Schema, string? ObjectName, int Count)
{
    private const char TableVariableSign = '@';

    public string? Part(int index) => index switch
    {
        1 => Schema,
        2 => Database,
        3 => Server,
        _ => ObjectName,
    };

    public int Length(int index) => Part(index)?.Length ?? 0;

    public bool IsTableVariable => Count == 1 && ObjectName is { Length: > 0 } && ObjectName[0] == TableVariableSign;

    public bool IsKeyword(string keyword, IEqualityComparer<string> keywords)
    {
        ArgumentNullException.ThrowIfNull(keywords);
        return Count == 1 && keywords.Equals(ObjectName ?? string.Empty, keyword);
    }

    public static bool AreEqual(ObjectNameParts left, ObjectNameParts? right, IEqualityComparer<string> names)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(names);
        if (right is null || right.Count != left.Count)
        {
            return false;
        }

        for (var index = 0; index < left.Count; index++)
        {
            if (left.Length(index) == 0)
            {
                if (right.Length(index) != 0)
                {
                    return false;
                }

                continue;
            }

            if (right.Length(index) == 0 || !names.Equals(left.Part(index), right.Part(index)))
            {
                return false;
            }
        }

        return true;
    }
}

public readonly record struct ColumnQualifier(uint Flags, uint Word4, ObjectNameParts? Name, uint Word8, uint WordC, uint Word10, uint Word14)
{
    private const uint KindMask = 3;

    private const uint GuardSkipBit = 4;

    public const uint ObjectIdKind = 2;

    public const uint CorrelationKind = 1;

    public uint Kind => Flags & KindMask;

    public bool SkipsReadGuard => (Flags & GuardSkipBit) != 0;

    public bool IsUnqualified => Kind == 0 && Name is null;

    public ColumnQualifier Unqualified() => this with { Flags = 0, Name = null, Word8 = 0, WordC = 0 };

    public ColumnQualifier WithObject(uint databaseId, uint objectId, uint number) =>
        this with { Flags = ObjectIdKind, Name = null, Word8 = databaseId, WordC = objectId, Word10 = number };
}

public readonly record struct LookupError(int Line, int Number, int Severity, int State, string? Argument);

public interface ILookupErrorSink
{
    void Raise(LookupError failure);
}

public sealed class LookupResult
{
    public const byte AmbiguousAttributeTypeBit = 2;

    public const byte NullExtendedBit = 1;

    public ValueReference? Column { get; set; }

    public byte Flags { get; set; }

    public void CopyFrom(LookupResult other)
    {
        ArgumentNullException.ThrowIfNull(other);
        Column = other.Column;
        Flags = other.Flags;
    }

    public ValueReference RequireColumn() =>
        Column ?? throw new InvalidOperationException("A found lookup result carries no column.");
}

public sealed class ColumnHash
{
    private readonly List<LookupResult> entries = [];

    private readonly IEqualityComparer<string> names;

    public ColumnHash(IEqualityComparer<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        this.names = names;
    }

    public ValueReference? Duplicate { get; private set; }

    public ColumnHash? Alternate { get; set; }

    public int Count => entries.Count;

    public void Add(ValueReference column)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (column.Name.Length == 0)
        {
            return;
        }

        var existing = Find(column.Name, column.NameComparer);
        if (existing is null)
        {
            entries.Insert(0, new LookupResult { Column = column });
            return;
        }

        if (!ReferenceEquals(existing.Column, column))
        {
            Duplicate ??= column;
        }
    }

    public LookupResult? Find(string name, IEqualityComparer<string> comparer)
    {
        ArgumentNullException.ThrowIfNull(comparer);
        foreach (var entry in entries)
        {
            if (comparer.Equals(name, entry.RequireColumn().Name))
            {
                return entry;
            }
        }

        return null;
    }

    public ColumnLookupStatus LookupColumn(string name, LookupResult result, bool useAlternate)
    {
        ArgumentNullException.ThrowIfNull(result);
        var table = useAlternate ? Alternate : this;
        var entry = table?.Find(name, names);
        if (entry is null)
        {
            return ColumnLookupStatus.Missing;
        }

        result.CopyFrom(entry);
        return ColumnLookupStatus.Found;
    }
}
