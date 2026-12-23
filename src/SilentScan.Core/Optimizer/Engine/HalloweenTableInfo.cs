namespace SilentScan.Core.Optimizer.Engine;

public enum HalloweenAsk
{
    None = 0,
    Read = 1,
    Arbitrary = 2,
    Delete = 3,
    Insert = 4,
}

[Flags]
public enum HalloweenTableState : byte
{
    None = 0,
    WillRewind = 0x01,
    RewoundBelow = 0x02,
    NonPrefetchableRequired = 0x04,
    Option08 = 0x08,
    SimpleMerge = 0x10,
    Exclusive = 0x20,
    NeedsPrefetch = 0x40,
}

public sealed record HalloweenMergeInfo(IReadOnlyList<uint> UpdatedColumnIds, IReadOnlyList<uint> InsertLocatorColumnIds, bool HasInsert = true)
{
    public bool IsSimpleFor(IReadOnlyList<uint>? readColumnIds) =>
        readColumnIds is null
            ? !HasInsert
            : readColumnIds.All(column => !UpdatedColumnIds.Contains(column) && (!HasInsert || InsertLocatorColumnIds.Contains(column)));
}

public sealed class HalloweenTableInfo
{
    public HalloweenTableInfo(uint databaseId, int objectId, object? table, IReadOnlyList<uint>? columnIds, IReadOnlyList<object>? columnReferences)
    {
        DatabaseId = databaseId;
        ObjectId = objectId;
        Table = table;
        if (columnIds is { Count: > 0 })
        {
            ColumnIds = [.. columnIds];
            ColumnReferences = columnReferences is null ? null : [.. columnReferences];
        }
    }

    public HalloweenTableInfo(HalloweenTableInfo source)
    {
        ArgumentNullException.ThrowIfNull(source);
        DatabaseId = source.DatabaseId;
        ObjectId = source.ObjectId;
        Ask = source.Ask;
        State = source.State;
        Table = source.Table;
        Properties = source.Properties;
        MergeInfo = source.MergeInfo;
        ColumnIds = source.ColumnIds is null ? null : [.. source.ColumnIds];
        ColumnReferences = source.ColumnReferences is null ? null : [.. source.ColumnReferences];
    }

    public uint DatabaseId { get; }

    public int ObjectId { get; }

    public object? Table { get; }

    public IReadOnlyList<uint>? ColumnIds { get; }

    public IReadOnlyList<object>? ColumnReferences { get; }

    public HalloweenAsk Ask { get; set; }

    public HalloweenTableState State { get; set; }

    public object? Properties { get; set; }

    public object? MergeInfo { get; set; }

    public bool NeedsPrefetch(uint databaseId, int objectId) =>
        DatabaseId == databaseId && ObjectId == objectId && (State & HalloweenTableState.NeedsPrefetch) != 0;
}
