using System.Runtime.CompilerServices;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

internal sealed class FakeRemote : IRemoteRowset
{
    public string ProviderName { get; set; } = "BULK";

    public int SourceKind { get; set; }

    public TableBinding? Inner { get; set; }
}

internal sealed class FakeIndex : ICatalogIndex
{
    public int IndexId { get; set; } = 1;

    public IndexDescriptor Descriptor { get; set; }

    public IndexDescriptor Describe() => Descriptor;
}

internal sealed class FakeExpression : IViewDefinitionExpression
{
    public byte PropertyByte0 { get; set; } = 4;
}

internal sealed class FakeRelation : ICatalogRelation
{
    public RelationAttributes Attributes { get; set; }

    public uint ColumnCount { get; set; } = 3;

    public bool IsMassivelyParallel { get; set; }

    public uint HistoryTableId { get; set; } = 11;

    public uint LedgerCurrentTableId { get; set; }

    public uint GeneratedEndColumnId { get; set; } = 12;

    public uint GeneratedStartColumnId { get; set; } = 13;

    public uint InternalTableKind { get; set; }

    public bool IsSnapshotView { get; set; }

    public bool IsRefreshedSnapshotView { get; set; }

    public byte? InsteadOfInsertTriggerFlags { get; set; }

    public List<FakeIndex> Indexes { get; } = [];

    public ICatalogIndex? NextIndex(ICatalogIndex? previous)
    {
        var next = previous is null ? 0 : Indexes.IndexOf((FakeIndex)previous) + 1;
        return next < Indexes.Count ? Indexes[next] : null;
    }

    public List<FakeCatalogColumn> Columns { get; } = [];

    public bool IsTemporalCurrentTable { get; set; }

    public int RowVersionColumnId { get; set; } = -1;

    public ICatalogColumn? IdentityColumn { get; set; }

    public int RowGuidColumnId { get; set; } = -1;

    public int FullTextKeyColumnId { get; set; } = -1;

    public int IndexOfName(string name) => Columns.FindIndex(column => string.Equals(column.Name, name, StringComparison.OrdinalIgnoreCase));

    public ICatalogColumn ColumnAt(int index) => Columns[index];

    public ICatalogColumn? AnyColumn { get; set; }

    public ICatalogColumn? FindColumn(int columnId) => AnyColumn ?? (columnId >= 0 && columnId < Columns.Count ? Columns[columnId] : null);

    public static FakeRelation WithColumns(params string[] names)
    {
        var relation = new FakeRelation();
        relation.Columns.AddRange(names.Select((name, index) => new FakeCatalogColumn(index) { Name = name }));
        return relation;
    }
}

internal sealed class FakeCatalogColumn(int ordinal = 0, bool isComputed = false, byte flags53 = 0, byte flags55 = 0, ushort expansionCode = 0) : ICatalogColumn
{
    public string Name { get; set; } = "c";

    public TypeInfo Declared { get; set; }

    public TypeInfo Type() => Declared;

    public int Ordinal => ordinal;

    public bool IsComputed => isComputed;

    public byte Flags53 => flags53;

    public byte Flags55 => flags55;

    public ushort ExpansionCode => expansionCode;
}

internal sealed class FakeObject : ICatalogObject
{
    public long VersionStamp { get; set; } = 7;

    public uint DatabaseId { get; set; } = 5;

    public uint ObjectId { get; set; } = 100;

    public long OnlineVersion { get; set; } = -1;

    public ObjectAttributeBlock Header { get; set; } = HeaderOf(TableObjectKinds.UserTable);

    public uint SchemaId { get; set; } = 1;

    public ICatalogObject? Parent { get; set; }

    public int PrincipalId { get; set; } = -1;

    public string? Name { get; set; } = "t";

    public ICatalogRelation? Relation { get; set; } = new FakeRelation();

    public IViewDefinitionExpression ViewExpression { get; set; } = new FakeExpression();

    public bool IsNativelyCompiledModule { get; set; }

    public uint SchemaOwnerId(uint schemaId) => schemaId + 1000;

    public IMetadataObject? FindChild(int id) => null;

    public static ObjectAttributeBlock HeaderOf(uint typeCode, byte flags = 0) => new(0, typeCode, flags, 0, 0);

    public static FakeObject Of(uint typeCode, uint databaseId, uint objectId) =>
        new() { Header = HeaderOf(typeCode), DatabaseId = databaseId, ObjectId = objectId };
}

internal sealed class FakeDatabase : ICatalogDatabase
{
    public long VersionStamp { get; set; } = 3;

    public string? Name { get; set; } = "db";

    public string? Schema { get; set; } = "s";

    public FakeObject? Child { get; set; }

    public string? SchemaName(uint schemaId) => Schema;

    public IMetadataObject? FindChild(int id) => Child;
}

internal sealed class FakeAccess : ICatalogAccess
{
    public FakeDatabase Main { get; } = new();

    public FakeDatabase Module { get; } = new() { Name = "module" };

    public object? Snapshot { get; } = new();

    public ICatalogDatabase Database(uint databaseId) => databaseId == 9 ? Module : Main;

    public IMetadataObject? Find(int id) => Main;
}

internal sealed class FakeTableData
{
    public Dictionary<int, ValueReference> Cached { get; } = [];

    public Dictionary<int, ValueReference> Referenced { get; } = [];

    public Dictionary<int, ValueReference> Bases { get; } = [];

    public IndexHint? Hint { get; set; }

    public int HintId { get; set; }

    public int Columnstore { get; set; }
}

internal static class FakeTables
{
    private static readonly ConditionalWeakTable<TableBinding, FakeTableData> Tables = [];

    public static FakeTableData Data(this TableBinding table) => Tables.GetValue(table, _ => new FakeTableData());
}

internal sealed class FakeColumn : ColumnValueReference
{
    public FakeColumn(string name)
        : base(name, 0)
    {
    }

    public override IEqualityComparer<string> NameComparer => StringComparer.OrdinalIgnoreCase;

    public byte Type { get; init; } = 0x38;

    public override byte TypeByte => Type;

    public int Marked { get; private set; }

    public List<int> Modes { get; } = [];

    public FakeColumn? From { get; init; }

    public FakeColumn? Base { get; init; }

    public TableBinding? OwnTable { get; init; }

    public int Id { get; init; }

    public bool Identity { get; init; }

    public bool RowGuid { get; init; }

    public bool FullText { get; init; }

    public bool Notice { get; init; }

    public bool Waived { get; init; }

    public bool First { get; init; }

    public bool Third { get; init; }

    public bool Fourth { get; init; }

    public bool SubstituteOne { get; init; }

    public bool SubstituteTwo { get; init; }

    public bool DeltaOwn { get; init; }

    public override void MarkNullExtended() => Marked++;

    public override void ApplySourceMode(int mode) => Modes.Add(mode);

    public override ValueReference TableColumn() => From ?? this;

    public override ValueReference? BaseColumn() => Base;

    public override TableBinding? OwnerTable => OwnTable;

    public override int ColumnId() => Id;

    public override bool DescribesColumn() => false;

    public override bool IsIdentity => Identity;

    public override bool IsRowGuid => RowGuid;

    public override bool IsFullTextKey => FullText;

    public override bool RequiresReadNotice => Notice;

    public override bool WaivesReadNotice => Waived;

    public override bool HasFirstExtendedTrait => First;

    public override bool HasThirdExtendedTrait => Third;

    public override bool HasFourthExtendedTrait => Fourth;

    public override bool HasFirstSubstitutionTrait => SubstituteOne;

    public override bool HasSecondSubstitutionTrait => SubstituteTwo;

    public override bool IsDeltaOwnColumn => DeltaOwn;
}
