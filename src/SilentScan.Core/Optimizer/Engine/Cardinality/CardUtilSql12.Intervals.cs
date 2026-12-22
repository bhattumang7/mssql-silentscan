using SilentScan.Core.Optimizer.Cardinality;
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
        var positions = new int[lists.Count];
        var current = new object?[lists.Count];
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

            current[i] = list[0].Value;
            if ((list[0].Code & 1) != 0)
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
            var minimum = current.Where(v => v is not null).Aggregate((a, b) => HistogramEvaluator.CompareKeys(b, a) < 0 ? b : a)!;
            var atMinimum = Enumerable.Range(0, lists.Count)
                .Where(i => current[i] is { } value && HistogramEvaluator.CompareKeys(value, minimum) == 0)
                .ToList();
            var before = covering;
            var at = covering;
            foreach (var i in atMinimum)
            {
                var list = lists[i]!;
                var code = list[positions[i]].Code;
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
                    current[i] = list[positions[i]].Value;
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
                builder.Enqueue(new EngineHistogramIntervalFilter.Boundary(new WalkKey(minimum, 0), 0, 0.0, kind));
            }
        }

        var boundaries = builder.FinalizeBoundaries();
        if (boundaries is null)
        {
            return isOr ? [] : null;
        }

        return boundaries.ConvertAll(b => new IntervalElement(b.Value.Value, b.Kind));
    }
}
