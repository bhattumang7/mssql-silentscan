using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine;

[Flags]
public enum HalloweenState : byte
{
    None = 0,
    Satisfied = 0x01,
    RequiredForm = 0x02,
    Option04 = 0x04,
    ImaginaryTable = 0x08,
    Option10 = 0x10,
    BelowBlocking = 0x20,
    Impossible = 0x40,
    Prefetch = 0x80,
}

public enum HalloweenStatementType
{
    Other = 0,
    Select = 1,
    Insert = 2,
    Update = 3,
    Delete = 4,
    Merge = 5,
}

public sealed class HalloweenProtection
{
    private const int FirstImaginaryObjectId = -5;

    private const int LastImaginaryObjectId = -1;

    private const int OtherImaginaryObjectId = -10;

    private List<HalloweenTableInfo>? tables;

    public HalloweenProtection()
    {
        State = HalloweenState.RequiredForm;
    }

    public HalloweenState State { get; set; }

    public IReadOnlyList<HalloweenTableInfo> Tables => tables is null ? [] : tables;

    public bool HasAny => tables is { Count: > 0 };

    public bool WillBeRewound => Tables.Any(table => (table.State & HalloweenTableState.WillRewind) != 0);

    public bool NeedsPrefetchAnyTable =>
        (State & HalloweenState.Prefetch) != 0 && Tables.Any(table => (table.State & HalloweenTableState.NeedsPrefetch) != 0);

    public void Copy(HalloweenProtection? source)
    {
        if (source is null)
        {
            return;
        }

        State = (source.State & ~HalloweenState.Option04) | (State & HalloweenState.Option04);
        tables = source.tables is null ? null : [.. source.tables.Select(table => new HalloweenTableInfo(table))];
    }

    public void AddTables(HalloweenProtection source, HalloweenStatementType statement)
    {
        ArgumentNullException.ThrowIfNull(source);
        State = (source.State & HalloweenState.RequiredForm) != 0
            ? State | HalloweenState.RequiredForm
            : State & ~HalloweenState.RequiredForm;
        if ((source.State & HalloweenState.Impossible) != 0)
        {
            SetImpossible(statement);
        }

        foreach (var table in source.Tables)
        {
            AddTable(table);
        }
    }

    public void AddTable(HalloweenTableInfo table)
    {
        ArgumentNullException.ThrowIfNull(table);
        (tables ??= []).Add(table);
    }

    public int FindTable(uint databaseId, int objectId, bool withMergeInfoOnly)
    {
        var all = Tables;
        for (var index = 0; index < all.Count; index++)
        {
            var table = all[index];
            if (table.ObjectId == objectId && table.DatabaseId == databaseId && (!withMergeInfoOnly || table.MergeInfo is not null))
            {
                return index;
            }
        }

        return -1;
    }

    public void UseTable(
        uint databaseId,
        int objectId,
        object? table,
        IReadOnlyList<uint>? columnIds = null,
        IReadOnlyDictionary<uint, ConstraintDomain>? constraints = null)
    {
        var read = new HalloweenTableInfo(databaseId, objectId, table, columnIds, null)
        {
            Properties = constraints,
            Ask = HalloweenAsk.Read,
            State = HalloweenTableState.WillRewind | HalloweenTableState.NeedsPrefetch,
        };
        State &= ~HalloweenState.RequiredForm;
        AddTable(read);
    }

    public void AskInsert(uint databaseId, int objectId, bool exclusiveAccess) =>
        Ask(databaseId, objectId, HalloweenAsk.Insert, HalloweenTableState.None, exclusiveAccess);

    public void AskDelete(uint databaseId, int objectId, bool exclusiveAccess) =>
        Ask(databaseId, objectId, HalloweenAsk.Delete, HalloweenTableState.NeedsPrefetch, exclusiveAccess);

    public void AskUpdate(
        uint databaseId,
        int objectId,
        IReadOnlyList<(uint ColumnId, object NewValue)> writes,
        bool exclusiveAccess,
        HalloweenMergeInfo? mergeInfo = null)
    {
        ArgumentNullException.ThrowIfNull(writes);
        if (writes.Count == 0)
        {
            return;
        }

        var table = new HalloweenTableInfo(databaseId, objectId, null, [.. writes.Select(write => write.ColumnId)], [.. writes.Select(write => write.NewValue)])
        {
            Ask = HalloweenAsk.Read,
            State = HalloweenTableState.NeedsPrefetch,
            Properties = mergeInfo is null ? writes : null,
            MergeInfo = mergeInfo,
        };
        if (exclusiveAccess)
        {
            table.State |= HalloweenTableState.Exclusive;
        }

        AddTable(table);
        State &= ~HalloweenState.Satisfied;
    }

    public void AskArbitrary(uint databaseId, int objectId)
    {
        AddTable(new HalloweenTableInfo(databaseId, objectId, null, null, null) { Ask = HalloweenAsk.Arbitrary });
        State = (State & ~HalloweenState.Satisfied) | HalloweenState.RequiredForm;
        if (databaseId == 0 && objectId is >= FirstImaginaryObjectId and <= LastImaginaryObjectId)
        {
            State |= HalloweenState.ImaginaryTable;
        }
    }

    public void SetWillRewindAllTables() => Mark(HalloweenTableState.WillRewind);

    public void SetRewoundBelowAllTables() => Mark(HalloweenTableState.RewoundBelow);

    public void SetComparisonKeysDistinctAllTables() => Mark(HalloweenTableState.Option08);

    public void SetProtectedIfNotRewoundAllTables() => Unmark(HalloweenTableState.WillRewind);

    public void ClearRewoundBelowAllTables() => Unmark(HalloweenTableState.RewoundBelow);

    public void ClearNonPrefetchableRequired() => Unmark(HalloweenTableState.NonPrefetchableRequired);

    public void SetImpossible(HalloweenStatementType statement)
    {
        if (statement is >= HalloweenStatementType.Insert and <= HalloweenStatementType.Merge)
        {
            State |= HalloweenState.Impossible;
        }
    }

    public bool RequiredInSubtree(IReadOnlyList<(uint DatabaseId, int ObjectId)> reads)
    {
        ArgumentNullException.ThrowIfNull(reads);
        return HasAny
            && ((State & HalloweenState.Option10) != 0
                || reads.Any(read => FindTable(read.DatabaseId, read.ObjectId, false) >= 0));
    }

    public bool SatisfiesRequired(HalloweenProtection required)
    {
        ArgumentNullException.ThrowIfNull(required);
        if ((State & required.State & HalloweenState.RequiredForm) == 0)
        {
            return DeliveredSatisfiesRequired(required);
        }

        const HalloweenState compared = HalloweenState.ImaginaryTable | HalloweenState.Option04 | HalloweenState.Option10 | HalloweenState.Impossible;
        if ((State & compared) != (required.State & compared))
        {
            return false;
        }

        return required.Tables.All(wanted => Tables.Any(held => Matches(held, wanted)));
    }

    private static bool Matches(HalloweenTableInfo held, HalloweenTableInfo wanted)
    {
        const HalloweenTableState compared = HalloweenTableState.WillRewind | HalloweenTableState.NeedsPrefetch;
        if (held.ObjectId != wanted.ObjectId
            || held.DatabaseId != wanted.DatabaseId
            || held.Ask != wanted.Ask
            || !ReferenceEquals(held.Table, wanted.Table)
            || (held.State & compared) != (wanted.State & compared))
        {
            return false;
        }

        if (wanted.ColumnIds is null)
        {
            return true;
        }

        return held.ColumnIds is not null && wanted.ColumnIds.All(held.ColumnIds.Contains);
    }

    private bool DeliveredSatisfiesRequired(HalloweenProtection required)
    {
        var held = Tables;
        var wantedTables = required.Tables;
        if (wantedTables.Count > 0 && (required.State & State & HalloweenState.Option10) != 0)
        {
            return false;
        }

        var anyImaginary = held.Count > 0 && wantedTables.Any(wanted => wanted.DatabaseId == 0 && IsImaginary(wanted.ObjectId));
        foreach (var wanted in wantedTables)
        {
            foreach (var table in held)
            {
                var imaginary = anyImaginary
                    || (table.DatabaseId == 0
                        && IsImaginary(table.ObjectId)
                        && !(table.ObjectId != OtherImaginaryObjectId && (wanted.State & HalloweenTableState.Exclusive) != 0));
                if (!imaginary && (wanted.ObjectId != table.ObjectId || wanted.DatabaseId != table.DatabaseId))
                {
                    continue;
                }

                if (!TableAllows(table, wanted, required, imaginary))
                {
                    return false;
                }
            }
        }

        return (required.State & HalloweenState.Option04) == 0 || (State & HalloweenState.Option04) != 0;
    }

    private bool TableAllows(HalloweenTableInfo held, HalloweenTableInfo wanted, HalloweenProtection required, bool imaginary)
    {
        if ((held.State & HalloweenTableState.RewoundBelow) != 0 && (held.State & HalloweenTableState.Option08) == 0)
        {
            return false;
        }

        if ((required.State & HalloweenState.Impossible) != 0)
        {
            return false;
        }

        if (((required.State | State) & HalloweenState.Prefetch) != 0
            && (held.State & HalloweenTableState.NonPrefetchableRequired) != 0
            && wanted.NeedsPrefetch(held.DatabaseId, held.ObjectId))
        {
            return false;
        }

        var conflict = wanted.Ask == HalloweenAsk.Arbitrary || imaginary || wanted.Ask == HalloweenAsk.Insert;
        if (!conflict && wanted.ColumnIds is not null)
        {
            if (wanted.MergeInfo is HalloweenMergeInfo merge)
            {
                conflict = (held.State & HalloweenTableState.SimpleMerge) == 0 && !merge.IsSimpleFor(held.ColumnIds);
            }
            else
            {
                conflict = ReadsWrittenColumn(held, wanted);
            }
        }

        var wantedRewinds = (wanted.State & HalloweenTableState.WillRewind) != 0;
        if (wantedRewinds && (held.State & HalloweenTableState.Option08) == 0)
        {
            return false;
        }

        return !conflict || (held.State & HalloweenTableState.WillRewind) == 0;
    }

    private static bool ReadsWrittenColumn(HalloweenTableInfo held, HalloweenTableInfo wanted)
    {
        if (held.ColumnIds is null || wanted.ColumnIds is null)
        {
            return false;
        }

        var conflict = false;
        foreach (var column in held.ColumnIds)
        {
            var written = 0;
            while (written < wanted.ColumnIds.Count && wanted.ColumnIds[written] != column)
            {
                written++;
            }

            if (written == wanted.ColumnIds.Count)
            {
                continue;
            }

            if (held.Properties is not IReadOnlyDictionary<uint, ConstraintDomain> read
                || wanted.Properties is null
                || wanted.ColumnReferences is null)
            {
                return true;
            }

            if (wanted.ColumnReferences[written] is ConstraintDomain value
                && read.TryGetValue(column, out var constraint)
                && constraint.Intersect(value).IsContradiction)
            {
                return false;
            }

            conflict = true;
        }

        return conflict;
    }

    private static bool IsImaginary(int objectId) =>
        objectId is (>= FirstImaginaryObjectId and <= LastImaginaryObjectId) or OtherImaginaryObjectId;

    private void Ask(uint databaseId, int objectId, HalloweenAsk ask, HalloweenTableState state, bool exclusiveAccess)
    {
        var table = new HalloweenTableInfo(databaseId, objectId, null, null, null) { Ask = ask, State = state };
        if (exclusiveAccess)
        {
            table.State |= HalloweenTableState.Exclusive;
        }

        AddTable(table);
        State = (State & ~HalloweenState.Satisfied) | HalloweenState.RequiredForm;
    }

    private void Mark(HalloweenTableState bit)
    {
        foreach (var table in Tables)
        {
            table.State |= bit;
        }
    }

    private void Unmark(HalloweenTableState bit)
    {
        foreach (var table in Tables)
        {
            table.State &= ~bit;
        }
    }
}
