namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct ForcedIndexOptions(ulong Word0, ulong Word8, byte Flag16, byte Flag17, ulong Word24, uint Word32);

public sealed record ForcedIndexEntry(uint TableId, int Scope, uint IndexId, int Kind, ForcedIndexOptions Options);

public sealed class ForcedIndexList(IReadOnlyList<ForcedIndexEntry> entries)
{
    private const int HintedSetKind = 2;

    private const int FlaggedSetKind = 1;

    private const int HintedSet = 2;

    private const int NoSet = 0;

    private const uint AnyIndex = 0xffffffff;

    public bool TryUseIndex(
        uint tableId,
        int scope,
        uint indexId,
        int indexSet,
        bool includeFlagged,
        out ForcedIndexOptions options,
        out ForcedIndexEntry? entry)
    {
        entry = null;
        options = default;
        foreach (var candidate in entries)
        {
            if (candidate.TableId != tableId || !Matches(candidate, scope, indexId, indexSet, includeFlagged))
            {
                continue;
            }

            entry = candidate;
            options = candidate.Options;
            return true;
        }

        return false;
    }

    public bool TryFindBaseIndex(uint tableId, int scope, ref uint indexId, out ForcedIndexOptions options)
    {
        if (!TryUseIndex(tableId, scope, AnyIndex, NoSet, true, out options, out var entry))
        {
            return false;
        }

        indexId = entry!.IndexId;
        return true;
    }

    private static bool Matches(ForcedIndexEntry candidate, int scope, uint indexId, int indexSet, bool includeFlagged)
    {
        if (candidate.Kind == HintedSetKind)
        {
            return indexSet == HintedSet;
        }

        if (candidate.Kind == FlaggedSetKind)
        {
            return indexSet != NoSet && includeFlagged;
        }

        if (candidate.Scope != scope)
        {
            return false;
        }

        if (indexId == AnyIndex && (candidate.Options.Flag17 != 0 || candidate.Options.Flag16 != 0))
        {
            return true;
        }

        return candidate.IndexId == indexId;
    }
}
