using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal readonly record struct ParsedFilter(int Code, ColRefId Column, IntervalForCE? Interval);

internal static partial class CardUtilSql12
{
    public const int ParsedInterval = 1;

    public const int ParsedSingleValueColumn = 2;

    public const int ParsedConsumed = 3;

    public const int ParsedConsumedAlternate = 4;

    public const int ParsedContradiction = 5;

    public static IntervalCollectionForCE? IntervalsForExpression(
        ScalarOp predicate,
        Func<ScalarOp, ParsedFilter> parse,
        Func<ColRefId, IntervalForCE?> inputInterval,
        ISet<ColRefId>? singleValueColumns,
        List<ScalarOp> unhandled,
        Func<ScalarOp, bool> ignoredForAncestors,
        bool dropIgnored,
        bool wantsContradiction,
        out bool contradiction)
    {
        var result = new IntervalCollectionForCE();
        contradiction = false;
        foreach (var conjunct in ScalarOp.FlattenConjuncts(predicate))
        {
            var parsed = parse(conjunct);
            if (parsed.Code == ParsedInterval)
            {
                var interval = parsed.Interval!;
                if (inputInterval(parsed.Column) is { } existing)
                {
                    interval = interval.Intersect(existing);
                }

                result.Add(parsed.Column, interval);
            }
            else if (singleValueColumns is not null && parsed.Code == ParsedSingleValueColumn)
            {
                singleValueColumns.Add(parsed.Column);
            }
            else if (parsed.Code is ParsedConsumed or ParsedConsumedAlternate)
            {
                continue;
            }
            else if (wantsContradiction && parsed.Code == ParsedContradiction)
            {
                contradiction = true;
                return null;
            }
            else if (!ignoredForAncestors(conjunct) || !dropIgnored)
            {
                unhandled.Add(conjunct);
            }
        }

        if (singleValueColumns is not null)
        {
            foreach (var (column, interval) in result.Columns)
            {
                var single = interval.IsNullable
                    ? interval.Bounds is null
                    : interval.Bounds is [{ Code: EngineHistogramIntervalFilter.Equal }];
                if (single)
                {
                    singleValueColumns.Add(column);
                }
            }
        }

        contradiction = wantsContradiction && result.IsContradiction;
        return result;
    }

    public static List<IntervalElement>? CombineBounds(IReadOnlyList<IReadOnlyList<IntervalElement>?> lists, bool isOr)
    {
        var boundaries = lists
            .Select(static list => list?.Select(static element => new EngineHistogramIntervalFilter.Boundary(new WalkKey(element.Value, 0), 0, 0.0, element.Code)).ToList())
            .ToList();
        return CombineBoundaries(boundaries, isOr)?.ConvertAll(static b => new IntervalElement(b.Value.Value, b.Kind));
    }

    public static List<EngineHistogramIntervalFilter.Boundary>? CombineBoundaries(IReadOnlyList<List<EngineHistogramIntervalFilter.Boundary>?> lists, bool isOr)
    {
        var positions = new int[lists.Count];
        var current = new EngineHistogramIntervalFilter.Boundary?[lists.Count];
        var active = 0;
        var covering = 0;
        for (var i = 0; i < lists.Count; i++)
        {
            var list = lists[i];
            if (list is null || list.Count == 0)
            {
                if (!isOr)
                {
                    if (list is null)
                    {
                        return null;
                    }

                    covering++;
                }
                else if (list is not null)
                {
                    return [];
                }

                continue;
            }

            current[i] = list[0];
            if ((list[0].Kind & 1) != 0)
            {
                covering++;
            }

            active++;
        }

        if (active == 0)
        {
            return isOr ? null : [];
        }

        var builder = new EngineHistogramIntervalFilter.IntervalBuilder();
        var exhausted = false;
        while (active > 0 && !exhausted)
        {
            var minimum = current.OfType<EngineHistogramIntervalFilter.Boundary>().Aggregate(static (a, b) => ComparePositions(b, a) <= 0 ? b : a);
            var atMinimum = Enumerable.Range(0, lists.Count)
                .Where(i => current[i] is { } value && ComparePositions(value, minimum) == 0)
                .ToList();
            var before = covering;
            var at = covering;
            foreach (var i in atMinimum)
            {
                var list = lists[i]!;
                var code = list[positions[i]].Kind;
                var below = code & 1;
                var above = (code & 4) != 0 ? 1 : 0;
                at += ((code >> 1) & 1) - below;
                covering += above - below;
                positions[i]++;
                if (positions[i] >= list.Count)
                {
                    current[i] = null;
                    active--;
                    exhausted |= isOr ? above != 0 : above == 0;
                }
                else
                {
                    current[i] = list[positions[i]];
                }
            }

            var kind = 0;
            if (isOr && before != 0 || before == lists.Count)
            {
                kind = 1;
            }

            if (isOr && at != 0 || at == lists.Count)
            {
                kind |= 2;
            }

            if (isOr && covering != 0 || covering == lists.Count)
            {
                kind |= 4;
            }

            if (kind is not (0 or 7))
            {
                builder.Enqueue(new EngineHistogramIntervalFilter.Boundary(minimum.Value, minimum.Index, minimum.Fraction, kind));
            }
        }

        return builder.FinalizeBoundaries() ?? (isOr ? [] : null);
    }

    private static int ComparePositions(EngineHistogramIntervalFilter.Boundary left, EngineHistogramIntervalFilter.Boundary right) =>
        left.Index != right.Index ? left.Index.CompareTo(right.Index) : left.Value.CompareTo(right.Value);
}
