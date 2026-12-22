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

    public List<FakeIndex> Indexes { get; } = [];

    public ICatalogIndex? NextIndex(ICatalogIndex? previous)
    {
        var next = previous is null ? 0 : Indexes.IndexOf((FakeIndex)previous) + 1;
        return next < Indexes.Count ? Indexes[next] : null;
    }
}

internal sealed class FakeObject : ICatalogObject
{
    public long VersionStamp { get; set; } = 7;

    public uint DatabaseId { get; set; } = 5;

    public uint ObjectId { get; set; } = 100;

    public long OnlineVersion { get; set; } = -1;

    public CatalogObjectHeader Header { get; set; } = new(TableObjectKinds.UserTable, 0);

    public uint SchemaId { get; set; } = 1;

    public ICatalogObject? Parent { get; set; }

    public int PrincipalId { get; set; } = -1;

    public string? Name { get; set; } = "t";

    public ICatalogRelation? Relation { get; set; } = new FakeRelation();

    public IViewDefinitionExpression ViewExpression { get; set; } = new FakeExpression();

    public uint SchemaOwnerId(uint schemaId) => schemaId + 1000;

    public IMetadataObject? FindChild(int id) => null;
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
