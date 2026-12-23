using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine;

public sealed record RequiredProperties(
    EquatableList<ColRefSortKey> RequiredOrder,
    bool Parallel,
    double RowGoal = 0.0,
    bool PreferBatchMode = false,
    LoopJoinContext? Context = null) : IEquatable<RequiredProperties>
{
    public static readonly RequiredProperties AnySerial = new(EquatableList<ColRefSortKey>.Empty, Parallel: false);

    public static readonly RequiredProperties AnyParallel = new(EquatableList<ColRefSortKey>.Empty, Parallel: true);

    public BitmapContext Bitmaps { get; init; } = BitmapContext.Empty;

    public HalloweenRequirement? Halloween { get; init; }

    public bool Equals(RequiredProperties? other)
    {
        if (other is null)
        {
            return false;
        }

        return Parallel == other.Parallel
            && PreferBatchMode == other.PreferBatchMode
            && Math.Abs(RowGoal - other.RowGoal) < 1e-6
            && RequiredOrder.Equals(other.RequiredOrder)
            && Equals(Context, other.Context)
            && Bitmaps.Equals(other.Bitmaps)
            && ReferenceEquals(Halloween, other.Halloween);
    }

    public override int GetHashCode() =>
        HashCode.Combine(RequiredOrder, Parallel, PreferBatchMode, Math.Round(RowGoal, 4), Context, Bitmaps, Halloween);

    public static bool OrderSatisfies(
        IReadOnlyList<ColRefSortKey> delivered,
        IReadOnlyList<ColRefSortKey> required,
        ColRefSet equalityBound,
        ColRefEquivalenceClasses equivalences,
        bool allowBackwardScan = true)
    {
        if (required.Count == 0)
        {
            return true;
        }

        var effRequired = equalityBound.IsEmpty
            ? required
            : required.Where(k => !equalityBound.Contains(k.ColRef)).ToList();
        if (effRequired.Count == 0)
        {
            return true;
        }

        var effDelivered = equalityBound.IsEmpty
            ? delivered
            : delivered.Where(k => !equalityBound.Contains(k.ColRef)).ToList();
        if (effDelivered.Count < effRequired.Count)
        {
            return false;
        }

        var forwardMatch = true;
        var backwardMatch = allowBackwardScan;
        for (var i = 0; i < effRequired.Count; i++)
        {
            if (!equivalences.AreEquivalent(effDelivered[i].ColRef, effRequired[i].ColRef))
            {
                return false;
            }

            if (effDelivered[i].Descending != effRequired[i].Descending)
            {
                forwardMatch = false;
            }
            else
            {
                backwardMatch = false;
            }

            if (!forwardMatch && !backwardMatch)
            {
                return false;
            }
        }

        return true;
    }
}
