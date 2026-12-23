using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Costing;

public sealed record BitmapTableValue(ColRefId Table, int First, int Second);

public sealed record BitmapContext(int LocalTotal, int Total, EquatableList<BitmapTableValue> Tables)
{
    public const int DefaultMaximumPercent = 75;

    private const int SharedTableCompatibilityLevel = 150;

    private const double ExponentBase = 10.0;

    public static readonly BitmapContext Empty = new(0, 0, EquatableList<BitmapTableValue>.Empty);

    public EquatableList<ColRefId> ProbeFilterTables { get; init; } = EquatableList<ColRefId>.Empty;

    public double Factor => CorrelatedExecutionModel.PowHandled(ExponentBase, Total);

    public double BuildSideFactor => CorrelatedExecutionModel.PowHandled(ExponentBase, Total - LocalTotal);

    public double Reduce(double rows) => Total == 0 ? rows : Math.Max(1.0, rows * Factor);

    public static double Probability(double probeCard, double semiJoinCard, double factor, int maximumPercent = DefaultMaximumPercent)
    {
        var probe = Math.Max(1.0, probeCard);
        var semiJoin = Math.Max(1.0, semiJoinCard);
        var ratio = probe > semiJoin ? semiJoin / probe : 1.0;
        var threshold = maximumPercent is >= 0 and <= 100 ? maximumPercent / 100.0 : 1.0;
        var result = ratio * factor;
        return result > threshold ? 1.0 : result;
    }

    public static int Exponent(double probability) =>
        (int)Math.Clamp(Math.Floor((Math.Log(probability) / Math.Log(ExponentBase)) + 0.5), int.MinValue, int.MaxValue);

    public static bool CanPush(JoinKind kind, int childIndex, bool innerCanBeParallel, int compatibilityLevel) => kind switch
    {
        JoinKind.LeftOuter or JoinKind.LeftAntiSemi => childIndex == 0,
        JoinKind.RightOuter or JoinKind.RightAntiSemi =>
            childIndex == 1 && (innerCanBeParallel || compatibilityLevel >= SharedTableCompatibilityLevel),
        JoinKind.FullOuter => false,
        _ => childIndex != 1 || innerCanBeParallel || compatibilityLevel >= SharedTableCompatibilityLevel,
    };

    public BitmapContext Inherit(
        IReadOnlyList<ColRefId> tables,
        IReadOnlyCollection<ColRefId> otherTables,
        bool halvingSkipped,
        int compatibilityLevel,
        ColRefId? excludedTable = null)
    {
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(otherTables);

        var localTotal = !halvingSkipped && LocalTotal < 0 ? LocalTotal / 2 : 0;
        var total = localTotal;
        var carried = new List<BitmapTableValue>();
        foreach (var table in tables)
        {
            var value = table == excludedTable ? null : Tables.FirstOrDefault(entry => entry.Table == table);
            if (value is null || (value.First >= 0 && value.Second >= 0))
            {
                continue;
            }

            var sum = value.First + value.Second;
            if (compatibilityLevel >= SharedTableCompatibilityLevel && otherTables.Contains(table))
            {
                if (!halvingSkipped)
                {
                    localTotal += sum / 2;
                    total += sum / 2;
                }

                continue;
            }

            if (!carried.Exists(entry => entry.Table == table))
            {
                carried.Add(value);
            }

            total += sum;
        }

        var inherited = total >= 0 ? Empty : Create(localTotal, total, carried);
        var filtered = ProbeFilterTables.Where(table => table != excludedTable && tables.Contains(table)).ToList();
        return filtered.Count == 0 ? inherited : inherited with { ProbeFilterTables = EquatableList.From(filtered) };
    }

    public BitmapContext WithBitmap(IReadOnlyList<ColRefId?> keyColumnTables, double probability, bool intoSecond, bool stringKey = false)
    {
        ArgumentNullException.ThrowIfNull(keyColumnTables);
        if (!(probability < 1.0))
        {
            return this;
        }

        var table = keyColumnTables.Count > 0 ? keyColumnTables[0] : null;
        var singleTable = table is not null && keyColumnTables.All(other => other == table);
        var filtered = stringKey && singleTable && !ProbeFilterTables.Contains(table!.Value)
            ? EquatableList.From(ProbeFilterTables.Append(table.Value).Order().ToList())
            : ProbeFilterTables;
        var added = AddExponent(keyColumnTables, table, Exponent(probability), intoSecond);
        return filtered.Count == 0 ? added : added with { ProbeFilterTables = filtered };
    }

    private BitmapContext AddExponent(IReadOnlyList<ColRefId?> keyColumnTables, ColRefId? table, int exponent, bool intoSecond)
    {
        if (table is null || keyColumnTables.Any(other => other != table))
        {
            return keyColumnTables.Count > 1
                ? this
                : Create(LocalTotal + exponent, Total + exponent, Tables);
        }

        var held = Tables.FirstOrDefault(entry => entry.Table == table) ?? new BitmapTableValue(table.Value, 0, 0);
        var updated = intoSecond
            ? held with { Second = held.Second + exponent }
            : held with { First = held.First + exponent };
        return Create(LocalTotal, Total + exponent, Tables.Where(entry => entry.Table != table).Append(updated));
    }

    public BitmapContext RemoveLocal()
    {
        var kept = Tables.Where(static entry => entry.First < 0).Select(static entry => entry with { First = 0 }).ToList();
        var total = kept.Sum(static entry => entry.Second);
        var removed = total >= 0 ? Empty : Create(0, total, kept);
        return ProbeFilterTables.Count == 0 ? removed : removed with { ProbeFilterTables = ProbeFilterTables };
    }

    public double PushableSelectivity(
        IReadOnlyList<(bool IsTableGroup, bool CanPush)> children,
        bool singleChildPropagates,
        bool takesWholeTotal,
        Func<int, BitmapContext> pushedInto)
    {
        ArgumentNullException.ThrowIfNull(children);
        ArgumentNullException.ThrowIfNull(pushedInto);

        var looked = Math.Min(2, children.Count);
        var lastPushable = -1;
        var unpushable = 0;
        for (var i = 0; i < looked; i++)
        {
            if (!children[i].IsTableGroup)
            {
                continue;
            }

            if (children[i].CanPush)
            {
                lastPushable = i;
            }
            else
            {
                unpushable++;
            }
        }

        if (!(singleChildPropagates && looked == 1) && unpushable == 0 && lastPushable >= 0)
        {
            return Factor;
        }

        if (lastPushable < 0)
        {
            return takesWholeTotal ? Factor : 1.0;
        }

        return pushedInto(lastPushable).Factor;
    }

    private static BitmapContext Create(int localTotal, int total, IEnumerable<BitmapTableValue> tables)
    {
        var ordered = tables
            .Where(static entry => entry.First != 0 || entry.Second != 0)
            .OrderBy(static entry => entry.Table)
            .ToList();
        return localTotal == 0 && total == 0 && ordered.Count == 0
            ? Empty
            : new BitmapContext(localTotal, total, EquatableList.From(ordered));
    }
}
