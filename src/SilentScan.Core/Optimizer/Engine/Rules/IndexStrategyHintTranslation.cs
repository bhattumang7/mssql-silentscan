namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyHintSource(ulong Flags)
{
    public float SampleValue { get; init; } = 100f;

    public uint Value14 { get; init; }

    public uint SeekColumnCount { get; init; }

    public bool HasBulkImport { get; init; }
}

public sealed record IndexStrategyHintStatement
{
    public bool QueryForcesSeek { get; init; }

    public bool HasQueryHintBlock { get; init; }

    public bool QueryHintBlockField18Set { get; init; }

    public bool QueryHintForcesSeek { get; init; }

    public byte TableByte219 { get; init; }

    public byte TableByte21A { get; init; }

    public byte TableByte6B { get; init; }

    public int TableField10 { get; init; }

    public int TableField40 { get; init; }

    public int ObjectTypeCode { get; init; }

    public int QueryClass { get; init; }

    public bool TableForcesIndexHint { get; init; }

    public int TableField2F0 { get; init; }

    public bool QueryField198Set { get; init; }

    public bool WantsBulkImport { get; init; }
}

public sealed record IndexStrategyHintResult(IndexStrategyTableHints? Hints, bool MarksForceSeek, bool MarksForceScan);

public static class IndexStrategyHintTranslation
{
    private const ulong ParserForceSeek = 0x4000000;
    private const ulong ParserForceScan = 0x40000000;
    private const ulong ParserUpdateLock = 0x20;
    private const ulong ParserNoLock = 0x40;
    private const ulong ParserIgnoreConstraints = 0x200000;
    private const ulong ParserIgnoreTriggers = 0x400000;
    private const ulong ForceSeek = 0x4000000;
    private const ulong ForceScan = 0x10000000;
    private const ulong ExclusiveLock = 0x200;
    private const ulong UpdateLock = 0x400;
    private const ulong SupersededByUpdateLock = 0x38;
    private const ulong IgnoreConstraints = 0x800000;
    private const ulong IgnoreTriggers = 0x1000000;
    private const ulong ForcedCardinality = 0x8000;
    private const ulong ClearedOnStore = 0x100000;
    private const ulong StrippedForTarget = 0xffffffffff7fec00;
    private const ulong StrippedForDerived = 0xffffffffffffeec1;
    private const int InternalTableType = 0x5449;
    private const int SystemTableType = 0x2053;
    private const int UserTableType = 0x2055;
    private const int BulkInsertClass = 0xfc;
    private const int InsertSelectClass = 0xfb;

    private static readonly (ulong Parser, ulong Optimizer)[] Map =
    [
        (0x10, 0x201), (8, 1), (4, 2),
        (1, 4), (0x100, 0x80), (0x200, 0x10),
        (0x800000, 0x20), (2, 0x40), (0x80, 0x10000),
        (0x40, 8), (0x100000, 8), (0x1000, 0x200),
        (0x400, 0x1000), (0x800, 0x2000), (0x2000, 0x4000),
        (0x8000, 0x20000), (0x10000, 0x80000), (0x20000, 0x40000),
        (0x80000, 0x200000), (0x20000000, 0x8000000), (0x1000000000, 0x100000000),
    ];

    public static IndexStrategyHintResult Translate(IndexStrategyHintSource? source, IndexStrategyHintStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);

        var none = new IndexStrategyHintResult(null, false, false);
        if (source is null && !statement.QueryForcesSeek)
        {
            return none;
        }

        var mask = source?.Flags ?? 0;
        var derived = (statement.TableByte219 & 0xc) != 0;
        if (derived || statement.TableField10 == 2)
        {
            mask &= StrippedForTarget;
        }

        if (statement.TableField40 == 4 && statement.ObjectTypeCode != InternalTableType)
        {
            mask &= StrippedForDerived;
        }

        if (statement.ObjectTypeCode is SystemTableType or UserTableType or InternalTableType && (statement.TableByte6B & 4) != 0)
        {
            mask &= ~ParserNoLock;
        }

        if (statement.TableField10 == 2 || (statement.TableByte21A & 6) != 0 || derived)
        {
            return none;
        }

        ulong flags = 0;
        foreach (var (parser, optimizer) in Map)
        {
            if ((mask & parser) != 0)
            {
                flags |= optimizer;
            }
        }

        var forcesSeek = (mask & ParserForceSeek) != 0 && !(statement.HasQueryHintBlock && statement.QueryHintBlockField18Set)
            || statement.QueryForcesSeek
            || statement.HasQueryHintBlock && statement.QueryHintForcesSeek;
        if (forcesSeek)
        {
            flags |= ForceSeek;
        }

        var forcesScan = (mask & ParserForceScan) != 0;
        if (forcesScan)
        {
            flags |= ForceScan;
        }

        if ((mask & ParserUpdateLock) != 0)
        {
            if ((flags & ExclusiveLock) == 0)
            {
                flags |= UpdateLock;
            }

            flags &= ~SupersededByUpdateLock;
        }

        flags |= IgnoreHints(mask, statement);
        if (statement.TableForcesIndexHint || statement.TableField2F0 == 2 && statement.QueryField198Set)
        {
            flags |= ForcedCardinality;
        }

        var seekColumns = source?.SeekColumnCount ?? 0;
        if (flags == 0 && !(statement.WantsBulkImport && source is { HasBulkImport: true }) && seekColumns == 0)
        {
            return new IndexStrategyHintResult(null, forcesSeek, forcesScan);
        }

        var hints = new IndexStrategyTableHints
        {
            Flags = flags & ~ClearedOnStore,
            SampleValue = source?.SampleValue ?? 100f,
            Value1C = source?.Value14 ?? 0,
            Value30 = seekColumns,
            HasValue20 = source is { HasBulkImport: true },
        };
        return new IndexStrategyHintResult(hints, forcesSeek, forcesScan);
    }

    private static ulong IgnoreHints(ulong mask, IndexStrategyHintStatement statement)
    {
        var allowed = statement.QueryClass == BulkInsertClass
            || statement.QueryClass == InsertSelectClass && (statement.TableByte21A & 1) != 0;
        if (!allowed)
        {
            return 0;
        }

        ulong flags = 0;
        if ((mask & ParserIgnoreConstraints) != 0)
        {
            flags |= IgnoreConstraints;
        }

        if ((mask & ParserIgnoreTriggers) != 0)
        {
            flags |= IgnoreTriggers;
        }

        return flags;
    }
}
