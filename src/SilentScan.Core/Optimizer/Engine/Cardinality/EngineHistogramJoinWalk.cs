using System.Globalization;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal enum HistogramJoinKind
{
    Inner,
    Semi,
    Anti,
}

internal readonly record struct WalkStep(long Key, double Rows, double Distinct, double DistinctUpper);

internal sealed class WalkHistogram
{
    private WalkHistogram(long minKey, double minDensity, double minDistinct, double minDistinctUpper, WalkStep[] steps, double totalRows, double nullRows)
    {
        MinKey = minKey;
        MinDensity = minDensity;
        MinDistinct = minDistinct;
        MinDistinctUpper = minDistinctUpper;
        Steps = steps;
        TotalRows = totalRows;
        NullRows = nullRows;
    }

    public long MinKey { get; }

    public double MinDensity { get; }

    public double MinDistinct { get; }

    public double MinDistinctUpper { get; }

    public WalkStep[] Steps { get; }

    public double TotalRows { get; }

    public double NullRows { get; }

    public static WalkHistogram? BuildForDiscreteKeys(CatalogStatisticsInfo stat)
    {
        ArgumentNullException.ThrowIfNull(stat);
        var nullRows = 0.0;
        var keyed = new List<(long Key, CatalogHistogramStep Step)>();
        foreach (var step in stat.HistogramSteps)
        {
            if (step.RangeHighKey is null)
            {
                nullRows += step.EqualRows;
                continue;
            }

            if (!TryToLong(step.RangeHighKey, out var key))
            {
                return null;
            }

            keyed.Add((key, step));
        }

        if (keyed.Count == 0)
        {
            return null;
        }

        var first = keyed[0];
        var density = first.Step.EqualRows + first.Step.RangeRows;
        var minDistinct = 1.0;
        var minDistinctUpper = 1.0;
        if (density < 1.0)
        {
            minDistinct *= density;
            minDistinctUpper *= density;
            density = 1.0;
        }

        var total = density * minDistinct;
        var steps = new List<WalkStep>();
        var previous = first.Key;
        for (var i = 1; i < keyed.Count; i++)
        {
            var (key, step) = keyed[i];
            if (key <= previous)
            {
                return null;
            }

            var predecessor = key - 1;
            if (predecessor > previous)
            {
                var distinct = 0.0;
                if (step.RangeRows > 0.0)
                {
                    if (step.AverageRangeRows <= 0.0)
                    {
                        return null;
                    }

                    distinct = step.RangeRows / step.AverageRangeRows;
                }

                steps.Add(new WalkStep(predecessor, step.RangeRows, distinct, distinct));
                total += step.RangeRows;
            }

            steps.Add(new WalkStep(key, step.EqualRows, 1.0, 1.0));
            total += step.EqualRows;
            previous = key;
        }

        if (nullRows > 0.0)
        {
            total += nullRows;
        }

        if (steps.Count == 0)
        {
            return null;
        }

        return new WalkHistogram(first.Key, density, minDistinct, minDistinctUpper, steps.ToArray(), total, nullRows);
    }

    private static bool TryToLong(object value, out long result)
    {
        switch (value)
        {
            case byte or short or int or long:
                result = Convert.ToInt64(value, CultureInfo.InvariantCulture);
                return true;
            case decimal d when d == decimal.Truncate(d) && d >= long.MinValue && d <= long.MaxValue:
                result = (long)d;
                return true;
            default:
                result = 0;
                return false;
        }
    }
}

internal sealed class EngineHistogramJoinWalk
{
    private const int LessThan = 1;
    private const int LessThanOrEqual = 3;
    private const int GreaterThan = 4;
    private const int GreaterThanOrEqual = 6;

    private readonly WalkHistogram[] _hist;
    private readonly int _cmp;
    private readonly HistogramJoinKind _kind;
    private readonly double[] _total = new double[2];
    private readonly double[] _walked = new double[2];
    private double _outRows;
    private bool _firstEmitted;

    private EngineHistogramJoinWalk(WalkHistogram left, WalkHistogram right, int cmp, HistogramJoinKind kind)
    {
        _hist = [left, right];
        _cmp = cmp;
        _kind = kind;
        _total[0] = left.TotalRows;
        _total[1] = right.TotalRows;
    }

    private bool Filtering => _kind != HistogramJoinKind.Inner;

    private bool Anti => _kind == HistogramJoinKind.Anti;

    public static int? CmpCode(ComparisonOperator op) => op switch
    {
        ComparisonOperator.LessThan => LessThan,
        ComparisonOperator.LessThanOrEqual => LessThanOrEqual,
        ComparisonOperator.GreaterThan => GreaterThan,
        ComparisonOperator.GreaterThanOrEqual => GreaterThanOrEqual,
        _ => null,
    };

    public static double? EstimateSelectivity(WalkHistogram left, WalkHistogram right, int cmp, HistogramJoinKind kind)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var walk = new EngineHistogramJoinWalk(left, right, cmp, kind);
        if (!walk.Run())
        {
            return null;
        }

        var denominator = kind == HistogramJoinKind.Inner ? left.TotalRows * right.TotalRows : left.TotalRows;
        if (denominator <= 0.0)
        {
            return null;
        }

        var joined = walk._outRows;
        if (kind == HistogramJoinKind.Anti && left.NullRows > 0.0)
        {
            joined += left.NullRows;
        }

        return Math.Min(joined / denominator, 1.0);
    }

    internal static int Commute(int cmp) => cmp switch
    {
        LessThan => GreaterThan,
        GreaterThan => LessThan,
        LessThanOrEqual => GreaterThanOrEqual,
        GreaterThanOrEqual => LessThanOrEqual,
        _ => cmp,
    };

    private bool Run()
    {
        var n0 = _hist[0].Steps.Length;
        var n1 = _hist[1].Steps.Length;
        if (n0 == 0 || n1 == 0)
        {
            return false;
        }

        var minCompare = _hist[0].MinKey.CompareTo(_hist[1].MinKey);
        var startsAtOwnMin = new[] { minCompare >= 0, minCompare <= 0 };
        var startKey = minCompare >= 0 ? _hist[0].MinKey : _hist[1].MinKey;
        var walkers = new Walker[2];
        for (var i = 0; i < 2; i++)
        {
            if (startsAtOwnMin[i])
            {
                walkers[i] = new Walker(_hist[i]) { Idx = 0, Frac = 1.0, AtEnd = true };
                continue;
            }

            var located = LocateExact(_hist[i], startKey, 0);
            if (located < 0)
            {
                return false;
            }

            walkers[i] = new Walker(_hist[i]) { Idx = located + 1, Frac = 1.0, AtEnd = true };
        }

        for (var i = 0; i < 2; i++)
        {
            if (!startsAtOwnMin[i] && FAddUnmatched(true, i))
            {
                DumpHead(walkers[i], i);
            }
        }

        var valueStats = new (double Density, double A, double B)[2];
        for (var i = 0; i < 2; i++)
        {
            valueStats[i] = ValueStatsOf(walkers[i]);
        }

        CombineMinStats(valueStats);

        while (true)
        {
            if (walkers[0].Finished || walkers[1].Finished)
            {
                break;
            }

            var next0 = walkers[0].Hist.Steps[^1].Key;
            var next1 = walkers[1].Hist.Steps[^1].Key;
            var compare = next0.CompareTo(next1);
            var advancesToEnd = new[] { compare <= 0, compare >= 0 };
            var key = compare <= 0 ? next0 : next1;
            var stats = new (double Rows, double A, double B)[2];
            for (var i = 0; i < 2; i++)
            {
                if (!Advance(walkers[i], key, advancesToEnd[i], out stats[i]))
                {
                    return false;
                }
            }

            CombineStepStats(stats);
        }

        for (var i = 0; i < 2; i++)
        {
            var walker = walkers[i];
            if ((walker.Idx < walker.Hist.Steps.Length || !walker.AtEnd) && FAddUnmatched(false, i))
            {
                DumpTail(walker, i);
            }
        }

        return true;
    }

    private static int LocateExact(WalkHistogram hist, long key, int from)
    {
        var steps = hist.Steps;
        var lo = from;
        var hi = steps.Length - 1;
        if (lo > hi || key > steps[hi].Key)
        {
            return -1;
        }

        while (lo < hi)
        {
            var mid = (lo + hi) >> 1;
            if (key <= steps[mid].Key)
            {
                hi = mid;
            }
            else
            {
                lo = mid + 1;
            }
        }

        return steps[lo].Key == key ? lo : -1;
    }

    private bool FAddUnmatched(bool head, int side)
    {
        if (Anti && side == 0)
        {
            return true;
        }

        if (side == 0)
        {
            return head ? (_cmp & 1) != 0 : ((_cmp >> 2) & 1) != 0;
        }

        return head && (_cmp & 5) != 0;
    }

    private void DumpHead(Walker walker, int side)
    {
        if (walker.Idx == 0)
        {
            return;
        }

        AddUnmatchedMinInfo(walker.Hist, side);
        var count = walker.AtEnd ? walker.Idx : walker.Idx - 1;
        count = Math.Min(count, walker.Hist.Steps.Length);
        for (var j = 0; j < count; j++)
        {
            AddUnmatchedStepInfo(walker.Hist.Steps[j], side);
        }

        walker.HeadDumped = true;
    }

    private void DumpTail(Walker walker, int side)
    {
        if (walker.Idx == 0)
        {
            AddUnmatchedMinInfo(walker.Hist, side);
        }

        for (var j = walker.Idx; j < walker.Hist.Steps.Length; j++)
        {
            AddUnmatchedStepInfo(walker.Hist.Steps[j], side);
        }
    }

    private static (double Density, double A, double B) ValueStatsOf(Walker walker)
    {
        if (walker.Idx == 0)
        {
            return (walker.Hist.MinDensity, walker.Hist.MinDistinct, walker.Hist.MinDistinctUpper);
        }

        var step = walker.Hist.Steps[walker.Idx - 1];
        double a;
        double b;
        if (!walker.HeadDumped)
        {
            a = Math.Min(walker.Frac * step.Distinct, 1.0);
            b = Math.Min(walker.Frac * step.DistinctUpper, 1.0);
        }
        else
        {
            a = 0.0;
            b = 0.0;
        }

        var density = step.Distinct > 0.0 ? step.Rows / step.Distinct : 0.0;
        return (density, a, b);
    }

    private static bool Advance(Walker walker, long key, bool toEnd, out (double Rows, double A, double B) stats)
    {
        var steps = walker.Hist.Steps;
        var begin = walker.AtEnd ? walker.Idx + 1 : walker.Idx;
        int targetIdx;
        double targetFrac;
        bool atEnd;
        if (toEnd)
        {
            targetIdx = steps.Length;
            targetFrac = 1.0;
            atEnd = true;
        }
        else
        {
            var located = LocateExact(walker.Hist, key, begin - 1);
            if (located < 0 || located + 1 < begin)
            {
                stats = default;
                return false;
            }

            targetIdx = located + 1;
            targetFrac = 1.0;
            atEnd = true;
        }

        double rows = 0.0, a = 0.0, b = 0.0;
        for (var k = begin; k <= targetIdx; k++)
        {
            var f = k == targetIdx ? targetFrac : 1.0;
            if (k == walker.Idx)
            {
                f = Math.Max(0.0, f - walker.Frac);
            }

            var step = steps[k - 1];
            rows += f * step.Rows;
            a += f * step.Distinct;
            b += f * step.DistinctUpper;
        }

        walker.Idx = targetIdx;
        walker.Frac = targetFrac;
        walker.AtEnd = atEnd;
        stats = (rows, a, b);
        return true;
    }

    private void CombineMinStats((double Density, double A, double B)[] vs)
    {
        var rows = new[] { vs[0].Density * vs[0].A, vs[1].Density * vs[1].A };
        if (!_firstEmitted)
        {
            var a = new[] { vs[0].A, vs[1].A };
            var b = new[] { vs[0].B, vs[1].B };
            var dens = new[] { vs[0].Density, vs[1].Density };
            var (newA, _, density) = ComputeNewValueInfo(0, a, b, dens);
            _outRows += density * newA;
            _firstEmitted = true;
            _walked[0] += rows[0];
            _walked[1] += rows[1];
            return;
        }

        _walked[1] += rows[1];
    }

    private void CombineStepStats((double Rows, double A, double B)[] stats)
    {
        var a = new[] { stats[0].A, stats[1].A };
        var b = new[] { stats[0].B, stats[1].B };
        var r = new[] { stats[0].Rows, stats[1].Rows };
        var dens = new[] { a[0] > 0.0 ? r[0] / a[0] : 0.0, a[1] > 0.0 ? r[1] / a[1] : 0.0 };
        var (_, _, rows) = ComputeNewStepInfo(0, a, b, dens, r);
        _walked[0] += r[0];
        _walked[1] += r[1];
        _outRows += rows;
    }

    private void AddUnmatchedMinInfo(WalkHistogram hist, int side)
    {
        var rows = hist.MinDensity * hist.MinDistinct;
        if (side != 0)
        {
            _walked[1] += rows;
            return;
        }

        var a = new double[2];
        var b = new double[2];
        var dens = new double[2];
        a[side] = hist.MinDistinct;
        b[side] = hist.MinDistinctUpper;
        dens[side] = hist.MinDensity;
        var (newA, _, density) = ComputeNewValueInfo(0, a, b, dens);
        _walked[0] += rows;
        _outRows += density * newA;
        _firstEmitted = true;
    }

    private void AddUnmatchedStepInfo(WalkStep step, int side)
    {
        if (side != 0)
        {
            _walked[1] += step.Rows;
            return;
        }

        var a = new double[2];
        var b = new double[2];
        var dens = new double[2];
        var r = new double[2];
        a[side] = step.Distinct;
        b[side] = step.DistinctUpper;
        dens[side] = step.Distinct > 0.0 ? step.Rows / step.Distinct : 0.0;
        r[side] = step.Rows;
        var (_, _, rows) = ComputeNewStepInfo(0, a, b, dens, r);
        _walked[0] += step.Rows;
        _outRows += rows;
    }

    private (double NewA, double NewB, double Rows) ComputeNewStepInfo(int s, double[] a, double[] b, double[] dens, double[] r)
    {
        var o = 1 - s;
        var cmp = s != 0 ? Commute(_cmp) : _cmp;
        var greater = (cmp & 4) != 0;
        var x = greater ? _walked[o] : _total[o] - _walked[o] - r[o];
        double newA;
        double newB;
        if (x > 0.0)
        {
            newA = a[s];
            newB = b[s];
        }
        else
        {
            newA = a[o] == 0.0 ? 0.0 : greater ? (1.0 - 1.0 / a[o]) * a[s] : a[s];
            newB = b[o] == 0.0 ? 0.0 : greater ? (1.0 - 1.0 / b[o]) * b[s] : b[s];
        }

        var densityOther = 0.5 * r[o] + x;
        if (Filtering)
        {
            densityOther = 1.0;
            if (Anti)
            {
                newA = Math.Max(0.0, a[s] - newA);
                newB = b[s];
            }
        }

        return (newA, newB, newA * dens[s] * densityOther);
    }

    private (double NewA, double NewB, double Density) ComputeNewValueInfo(int s, double[] a, double[] b, double[] dens)
    {
        var o = 1 - s;
        var cmp = s != 0 ? Commute(_cmp) : _cmp;
        var equalBit = (cmp & 2) != 0;
        var greater = (cmp & 4) != 0;
        var x = greater ? _walked[o] : _total[o] - _walked[o] - a[o] * dens[o];
        if (x < 0.0)
        {
            x = 0.0;
        }

        double newA;
        double newB;
        double other;
        if (x > 0.0)
        {
            newA = a[s];
            newB = b[s];
            other = equalBit ? x + a[o] * dens[o] : x;
        }
        else if (equalBit)
        {
            newB = Math.Min(b[0], b[1]);
            var fr0 = b[0] > 0.0 ? a[0] / b[0] : 0.0;
            var fr1 = b[1] > 0.0 ? a[1] / b[1] : 0.0;
            newA = newB > 0.0 ? fr0 * newB * fr1 : 0.0;
            other = x + dens[o];
        }
        else
        {
            newA = 0.0;
            newB = 0.0;
            other = x;
        }

        double density;
        if (Filtering)
        {
            density = 1.0 * dens[s];
            if (Anti)
            {
                newA = Math.Max(0.0, a[s] - newA);
                newB = b[s];
            }
        }
        else
        {
            density = other * dens[s];
        }

        return (newA, newB, density);
    }

    private sealed class Walker
    {
        public Walker(WalkHistogram hist)
        {
            Hist = hist;
        }

        public WalkHistogram Hist { get; }

        public int Idx { get; set; }

        public double Frac { get; set; }

        public bool AtEnd { get; set; }

        public bool HeadDumped { get; set; }

        public bool Finished => Idx >= Hist.Steps.Length && AtEnd;
    }
}
