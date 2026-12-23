using System.Globalization;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal enum HistogramWalkerKind
{
    Coarse,
    Linear,
    ContainmentBased,
}

internal enum HistogramJoinKind
{
    Inner,
    Semi,
    Anti,
}

internal readonly record struct WalkKey(object Value, int Epsilon) : IComparable<WalkKey>
{
    public int CompareTo(WalkKey other)
    {
        var byValue = HistogramEvaluator.CompareKeys(Value, other.Value);
        return byValue != 0 ? Math.Sign(byValue) : Epsilon.CompareTo(other.Epsilon);
    }
}

internal readonly record struct WalkStep(WalkKey Key, double Rows, double Distinct, double DistinctUpper);

internal enum WalkKeyKind
{
    Unsupported,
    Numeric,
    SortOrderString,
}

internal sealed partial class WalkHistogram
{
    internal WalkHistogram(
        WalkKey minKey,
        double minDensity,
        double minDistinct,
        double minDistinctUpper,
        WalkStep[] steps,
        double nullDensity,
        double nullDistinct,
        double nullDistinctUpper,
        WalkKeyKind kind,
        bool discrete = true)
    {
        Discrete = discrete;
        MinKey = minKey;
        MinDensity = minDensity;
        MinDistinct = minDistinct;
        MinDistinctUpper = minDistinctUpper;
        Steps = steps;
        NullDensity = nullDensity;
        NullDistinct = nullDistinct;
        NullDistinctUpper = nullDistinctUpper;
        NullRows = EngineHistogramJoinWalk.Clamp(nullDensity * nullDistinct);
        Kind = kind;
        TotalRows = NullRows + EngineHistogramJoinWalk.Clamp(minDensity * minDistinct);
        TotalRows = EngineHistogramJoinWalk.Clamp(TotalRows);
        TotalDistinct = EngineHistogramJoinWalk.Clamp(NullDistinct + minDistinct);
        TotalDistinctUpper = EngineHistogramJoinWalk.Clamp(NullDistinctUpper + minDistinctUpper);
        foreach (var step in steps)
        {
            TotalRows = EngineHistogramJoinWalk.Clamp(TotalRows + step.Rows);
            TotalDistinct = EngineHistogramJoinWalk.Clamp(TotalDistinct + step.Distinct);
            TotalDistinctUpper = EngineHistogramJoinWalk.Clamp(TotalDistinctUpper + step.DistinctUpper);
        }
    }

    public WalkKey MinKey { get; }

    public double MinDensity { get; }

    public double MinDistinct { get; }

    public double MinDistinctUpper { get; }

    public WalkStep[] Steps { get; }

    public double NullDensity { get; }

    public double NullRows { get; }

    public double NullDistinct { get; }

    public double NullDistinctUpper { get; }

    public WalkKeyKind Kind { get; }

    public bool Discrete { get; }

    public double TotalRows { get; }

    public double TotalDistinct { get; }

    public double TotalDistinctUpper { get; }

    public WalkHistogram WithoutNulls() =>
        NullRows > 0.0
            ? new WalkHistogram(MinKey, MinDensity, MinDistinct, MinDistinctUpper, Steps, 0.0, 0.0, 0.0, Kind, Discrete)
            : this;

    public WalkHistogram ExtendedForOuterJoin(double nonNullRows, double nullRows)
    {
        if (nonNullRows <= 0.0)
        {
            return WithNullValue([], 0.0, 0.0, 0.0, nullRows, 1.0);
        }

        if (nullRows <= 0.0)
        {
            return this;
        }

        var scaled = EngineHistogramJoinWalk.Clamp(EngineHistogramJoinWalk.Clamp(nullRows / nonNullRows) * TotalRows);
        var total = EngineHistogramJoinWalk.Clamp(scaled + EngineHistogramJoinWalk.Clamp(NullDensity * NullDistinct));
        var fraction = Math.Min(nullRows, 1.0);
        var distinct = EngineHistogramJoinWalk.Clamp(1.0 - EngineHistogramJoinWalk.Clamp((1.0 - fraction) * (1.0 - NullDistinct)));
        return distinct <= 0.0
            ? this
            : WithNullValue(Steps, MinDensity, MinDistinct, MinDistinctUpper, EngineHistogramJoinWalk.Clamp(total / distinct), distinct);
    }

    private WalkHistogram WithNullValue(WalkStep[] steps, double minDensity, double minDistinct, double minDistinctUpper, double density, double distinct)
    {
        var upper = distinct;
        if (density < 1.0)
        {
            distinct = EngineHistogramJoinWalk.Clamp(density * distinct);
            upper = EngineHistogramJoinWalk.Clamp(upper * density);
            density = 1.0;
        }

        return new WalkHistogram(MinKey, minDensity, minDistinct, minDistinctUpper, steps, density, distinct, upper, Kind, Discrete);
    }

    public WalkHistogram? Munged(double probability)
    {
        if (probability >= 1.0)
        {
            return this;
        }

        var hasNull = NullRows > 0.0;

        var sampleRows = EngineHistogramJoinWalk.Clamp(TotalRows * probability);
        var (nullDensity, nullDistinct, nullDistinctUpper) = hasNull
            ? MungeValueStats(TotalRows, probability, NullDensity, NullDistinct, NullDistinctUpper)
            : (0.0, 0.0, 0.0);
        var (minDensity, minDistinct, minDistinctUpper) = MungeValueStats(TotalRows, probability, MinDensity, MinDistinct, MinDistinctUpper);
        var munged = new WalkStep[Steps.Length];
        var totalDistinct = 0.0;
        for (var i = 0; i < Steps.Length; i++)
        {
            var step = Steps[i];
            var distinct = step.Distinct;
            var density = distinct > 0.0 ? EngineHistogramJoinWalk.Clamp(step.Rows / distinct) : 0.0;
            var sampled = GroupByAndTopCardinalityEstimator.ProbSampleWithoutReplacement(TotalRows, density, sampleRows);
            var newDistinct = EngineHistogramJoinWalk.Clamp(distinct * sampled);
            var newRows = newDistinct > 0.0 ? EngineHistogramJoinWalk.Clamp(step.Rows * probability) : 0.0;
            var newUpper = step.DistinctUpper > 0.0 ? step.DistinctUpper : newDistinct;
            munged[i] = new WalkStep(step.Key, newRows, newDistinct, newUpper);
            totalDistinct += newDistinct;
        }

        if (nullDistinct + minDistinct + totalDistinct <= 0.0)
        {
            return null;
        }

        return new WalkHistogram(MinKey, minDensity, minDistinct, minDistinctUpper, munged, nullDensity, nullDistinct, nullDistinctUpper, Kind, Discrete);
    }

    private static (double Density, double Distinct, double DistinctUpper) MungeValueStats(
        double populationRows,
        double probability,
        double density,
        double distinct,
        double distinctUpper)
    {
        var sampleRows = EngineHistogramJoinWalk.Clamp(populationRows * probability);
        var sampled = GroupByAndTopCardinalityEstimator.ProbSampleWithoutReplacement(populationRows, density, sampleRows);
        var newDistinct = EngineHistogramJoinWalk.Clamp(distinct * sampled);
        var newDensity = sampled > 0.0 ? EngineHistogramJoinWalk.Clamp(EngineHistogramJoinWalk.Clamp(density * probability) / sampled) : 0.0;
        var newUpper = distinctUpper;
        if (newDensity < 1.0)
        {
            newDistinct = EngineHistogramJoinWalk.Clamp(newDensity * newDistinct);
            newUpper = EngineHistogramJoinWalk.Clamp(newUpper * newDensity);
            newDensity = 1.0;
        }

        return (newDensity, newDistinct, newUpper);
    }

    public WalkKey LastKey => Steps.Length == 0 ? MinKey : Steps[^1].Key;

    public WalkKey Boundary(int index) => index == 0 ? MinKey : Steps[index - 1].Key;

    public static bool IsSupportedKeyType(SqlType? type) => type is not null && type.Category is not (
        SqlTypeCategory.Xml
        or SqlTypeCategory.SqlVariant
        or SqlTypeCategory.UserDefined
        or SqlTypeCategory.Json
        or SqlTypeCategory.HierarchyId
        or SqlTypeCategory.Geometry
        or SqlTypeCategory.Geography
        or SqlTypeCategory.Vector
        or SqlTypeCategory.Text
        or SqlTypeCategory.NText
        or SqlTypeCategory.Image
        or SqlTypeCategory.Bit
        or SqlTypeCategory.Timestamp);

    public static WalkHistogram? Build(CatalogStatisticsInfo stat, SqlType? type, bool wideBinaryKeys = false)
    {
        ArgumentNullException.ThrowIfNull(stat);
        if (!IsSupportedKeyType(type))
        {
            return null;
        }

        var nullRows = 0.0;
        var keyed = new List<(object Key, CatalogHistogramStep Step)>();
        foreach (var step in stat.HistogramSteps)
        {
            if (step.RangeHighKey is null)
            {
                nullRows += step.EqualRows;
                continue;
            }

            keyed.Add((step.RangeHighKey, step));
        }

        if (keyed.Count == 0)
        {
            return null;
        }

        if (!TryClassifyKeys(keyed, type!, wideBinaryKeys, out var kind))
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

        var steps = new List<WalkStep>();
        var previous = new WalkKey(first.Key, 0);
        for (var i = 1; i < keyed.Count; i++)
        {
            var (rawKey, step) = keyed[i];
            var key = new WalkKey(rawKey, 0);
            if (key.CompareTo(previous) <= 0)
            {
                return null;
            }

            if (!TryPredecessor(rawKey, type!, out var predecessor))
            {
                return null;
            }

            if (predecessor.CompareTo(previous) > 0)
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
            }

            steps.Add(new WalkStep(key, step.EqualRows, 1.0, 1.0));
            previous = key;
        }

        if (stat.UniqueColumnRebuild && keyed.Count == 2)
        {
            var bucket = keyed[1].Step.RangeRows + keyed[1].Step.EqualRows;
            steps = [new WalkStep(previous, bucket, bucket, bucket)];
        }

        return new WalkHistogram(
            new WalkKey(first.Key, 0),
            density,
            minDistinct,
            minDistinctUpper,
            steps.ToArray(),
            nullRows,
            nullRows > 0.0 ? 1.0 : 0.0,
            nullRows > 0.0 ? 1.0 : 0.0,
            kind,
            IsDiscreteType(type!));
    }

    internal static bool IsDiscreteType(SqlType type) =>
        type.Category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt
            or SqlTypeCategory.Date or SqlTypeCategory.Bit
        || (type.Category == SqlTypeCategory.Decimal && (type.Scale ?? 0) == 0);

    private static bool IsNumericKey(object value) =>
        value is byte or short or int or long or decimal or double or float or DateTime or TimeSpan;

    private static bool TryClassifyKeys(
        List<(object Key, CatalogHistogramStep Step)> keyed,
        SqlType type,
        bool wideBinaryKeys,
        out WalkKeyKind kind)
    {
        kind = WalkKeyKind.Unsupported;
        if (keyed[0].Key is not string)
        {
            if (IsNumericKey(keyed[0].Key))
            {
                kind = WalkKeyKind.Numeric;
            }

            return true;
        }

        if (keyed.Any(entry => entry.Key is not string))
        {
            return false;
        }

        var texts = keyed.Select(entry => (string)entry.Key).ToList();
        if (wideBinaryKeys
            && EngineSqlSortOrder.WideBinarySortIdOf(type) is { } wideId
            && !texts.Any(static text => text.Any(char.IsSurrogate)))
        {
            for (var i = 0; i < keyed.Count; i++)
            {
                keyed[i] = (new SqlSortString(texts[i], wideId), keyed[i].Step);
            }

            kind = WalkKeyKind.SortOrderString;
            return true;
        }

        var sortId = type.Category is SqlTypeCategory.Char or SqlTypeCategory.VarChar ? EngineSqlSortOrder.SortKeyIdOf(type.Collation) : null;
        if (sortId is { } id
            && EngineSqlSortOrder.IsModelledKeyOrder(id)
            && texts.All(text => text.Length <= EngineSqlSortOrder.MaxComparedBytes && EngineSqlSortOrder.TryRawBytes(text, false, out _)))
        {
            for (var i = 0; i < keyed.Count; i++)
            {
                keyed[i] = (new SqlSortString(texts[i], id), keyed[i].Step);
            }

            kind = WalkKeyKind.SortOrderString;
            return true;
        }

        throw new UnmodeledEstimateException("A string column whose collation has no modelled sort order is not modelled in the histogram walk.");
    }

    private static bool TryPredecessor(object value, SqlType type, out WalkKey predecessor)
    {
        switch (type.Category)
        {
            case SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt:
                return TryIntegerPredecessor(value, out predecessor);
            case SqlTypeCategory.Decimal when (type.Scale ?? 0) == 0:
                return TryIntegerPredecessor(value, out predecessor);
            case SqlTypeCategory.Date when value is DateTime date:
                predecessor = new WalkKey(date.AddDays(-1), 0);
                return date > DateTime.MinValue.AddDays(1);
            case SqlTypeCategory.Date:
                predecessor = default;
                return false;
            default:
                predecessor = new WalkKey(value, -1);
                return true;
        }
    }

    private static bool TryIntegerPredecessor(object value, out WalkKey predecessor)
    {
        switch (value)
        {
            case byte or short or int or long:
                var asLong = Convert.ToInt64(value, CultureInfo.InvariantCulture);
                if (asLong == long.MinValue)
                {
                    predecessor = default;
                    return false;
                }

                predecessor = new WalkKey(asLong - 1, 0);
                return true;
            case decimal d when d == decimal.Truncate(d):
                predecessor = new WalkKey(d - 1m, 0);
                return true;
            default:
                predecessor = default;
                return false;
        }
    }
}

internal sealed class EngineHistogramJoinWalk
{
    private const int Equal = 2;
    private const int NullSafeEqual = 0x42;
    private const int LessThan = 1;
    private const int LessThanOrEqual = 3;
    private const int GreaterThan = 4;
    private const int NotEqual = 5;
    private const int GreaterThanOrEqual = 6;
    private const double OdblEpsilon = 2.220446049250313e-16;

    private readonly WalkHistogram[] _hist;
    private readonly int _cmp;
    private readonly HistogramJoinKind _kind;
    private readonly bool _simpleContainment;
    private readonly HistogramWalkerKind _walker;
    private readonly List<WalkStep> _outSteps = [];
    private (WalkKey Key, double Density, double Distinct, double Upper)? _outMin;
    private (double Density, double Distinct)? _outNulls;
    private readonly double[] _total = new double[2];
    private readonly double[] _walked = new double[2];
    private double _outRows;
    private bool _firstEmitted;
    private readonly bool _preserveOwn;
    private readonly bool _preserveOther;
    private double _nullRows;

    private EngineHistogramJoinWalk(WalkHistogram left, WalkHistogram right, int cmp, HistogramJoinKind kind, bool simpleContainment, HistogramWalkerKind walker, bool preserveOwn = false, bool preserveOther = false)
    {
        _preserveOwn = preserveOwn;
        _preserveOther = preserveOther;
        _walker = walker == HistogramWalkerKind.ContainmentBased && !IsEquals(cmp) ? HistogramWalkerKind.Linear : walker;
        _hist = [left, right];
        _cmp = cmp;
        _kind = kind;
        _simpleContainment = simpleContainment;
        _total[0] = left.TotalRows;
        _total[1] = right.TotalRows;
    }

    private bool Filtering => _kind != HistogramJoinKind.Inner;

    private bool Anti => _kind == HistogramJoinKind.Anti;

    public static int? CmpCode(ComparisonOperator op) => op switch
    {
        ComparisonOperator.Equal => Equal,
        ComparisonOperator.LessThan => LessThan,
        ComparisonOperator.LessThanOrEqual => LessThanOrEqual,
        ComparisonOperator.GreaterThan => GreaterThan,
        ComparisonOperator.GreaterThanOrEqual => GreaterThanOrEqual,
        ComparisonOperator.NotEqual => NotEqual,
        _ => null,
    };

    public static double? EstimateSelectivity(WalkHistogram left, WalkHistogram right, int cmp, HistogramJoinKind kind, bool simpleContainment = false, HistogramWalkerKind walker = HistogramWalkerKind.Coarse)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var walk = new EngineHistogramJoinWalk(left, right, cmp, kind, simpleContainment, walker);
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
        if (kind == HistogramJoinKind.Anti && cmp != NullSafeEqual && left.NullRows > 0.0)
        {
            joined += left.NullRows;
        }

        return Math.Min(joined / denominator, 1.0);
    }

    internal static WalkHistogram? JoinOutput(
        WalkHistogram left,
        WalkHistogram right,
        int cmp,
        bool simpleContainment,
        HistogramWalkerKind walker,
        HistogramJoinKind kind = HistogramJoinKind.Inner,
        bool preserveOwn = false,
        bool preserveOther = false)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var walk = new EngineHistogramJoinWalk(left, right, cmp, kind, simpleContainment, walker, preserveOwn, preserveOther);
        if (!walk.Run() || walk._outMin is not { } minimum)
        {
            return null;
        }

        var nulls = walk._outNulls ?? (0.0, 0.0);
        var output = new WalkHistogram(
            minimum.Key,
            minimum.Density,
            minimum.Distinct,
            minimum.Upper,
            walk._outSteps.ToArray(),
            nulls.Density,
            nulls.Distinct,
            nulls.Distinct,
            left.Kind,
            left.Discrete);
        return output.TotalRows > 0.0 ? output : null;
    }

    private void EmitMinimum(WalkKey key, double density, double distinct, double upper)
    {
        var upperValue = upper > 0.0 ? upper : distinct;
        if (density < 1.0)
        {
            distinct = Clamp(distinct * density);
            upperValue = Clamp(upperValue * density);
            density = 1.0;
        }

        _outMin = (key, density, distinct, upperValue);
    }

    private void EmitStep(WalkKey key, double rows, double distinct, double upper)
    {
        var step = new WalkStep(key, rows, distinct, upper > 0.0 ? upper : distinct);
        if (_outSteps.Count > 0 && _outSteps[^1].Key.CompareTo(key) >= 0)
        {
            var last = _outSteps[^1];
            _outSteps[^1] = new WalkStep(last.Key, Clamp(last.Rows + step.Rows), Math.Max(last.Distinct, step.Distinct), Math.Max(last.DistinctUpper, step.DistinctUpper));
            return;
        }

        if (_outSteps.Count == 0 && _outMin is { } minimum && minimum.Key.CompareTo(key) >= 0)
        {
            var merged = Math.Max(0.0, ProbOrDistinct(minimum.Distinct, Math.Min(step.Distinct, 1.0)));
            var mergedUpper = Math.Max(0.0, ProbOrDistinct(minimum.Upper, Math.Min(step.DistinctUpper, 1.0)));
            var density = merged > 0.0 ? Clamp(Clamp(Clamp(minimum.Distinct * minimum.Density) + step.Rows) / merged) : 1.0;
            EmitMinimum(minimum.Key, density, merged, mergedUpper);
            return;
        }

        _outSteps.Add(step);
    }

    private static double ProbOrDistinct(double first, double second) => Clamp(Clamp(first + second) - Clamp(first * second));

    internal static int NullSafeCode => NullSafeEqual;

    private static bool IsEquals(int cmp) => CardUtilSql12.FEquals(cmp);

    internal static int Commute(int cmp) => cmp switch
    {
        LessThan => GreaterThan,
        GreaterThan => LessThan,
        LessThanOrEqual => GreaterThanOrEqual,
        GreaterThanOrEqual => LessThanOrEqual,
        _ => cmp,
    };

    internal static double Clamp(double value)
    {
        if (double.IsNaN(value))
        {
            return 0.0;
        }

        return Math.Clamp(value, -double.MaxValue, double.MaxValue);
    }

    private bool Run()
    {
        if (_hist[0].IsEmpty || _hist[1].IsEmpty)
        {
            ProcessOneSidedCombination();
        }
        else if (!Walk())
        {
            return false;
        }

        CombineNullStats();
        return true;
    }

    private void ProcessOneSidedCombination()
    {
        if (Anti && !_hist[0].IsEmpty)
        {
            _outRows = Clamp(_hist[0].TotalRows - _hist[0].NullRows);
        }

        if (_preserveOwn && !_hist[0].IsEmpty)
        {
            _outMin = (_hist[0].MinKey, _hist[0].MinDensity, _hist[0].MinDistinct, _hist[0].MinDistinctUpper);
            _outSteps.AddRange(_hist[0].Steps);
        }

        if (_preserveOther && !_hist[1].IsEmpty)
        {
            _nullRows = Clamp(_hist[1].TotalRows - _hist[1].NullRows);
        }
    }

    private bool Walk()
    {
        var minCompare = _hist[0].MinKey.CompareTo(_hist[1].MinKey);
        var startsAtOwnMin = new[] { minCompare >= 0, minCompare <= 0 };
        var startKey = minCompare >= 0 ? _hist[0].MinKey : _hist[1].MinKey;
        var walkers = new Walker[2];
        for (var i = 0; i < 2; i++)
        {
            walkers[i] = new Walker(_hist[i], _walker);
            if (!walkers[i].Start(startKey, startsAtOwnMin[i]))
            {
                return false;
            }

            if (!startsAtOwnMin[i] && FAddUnmatched(true, i))
            {
                DumpHead(walkers[i], i, startKey);
            }
        }

        if (walkers[0].Idx <= _hist[0].Steps.Length && walkers[1].Idx <= _hist[1].Steps.Length)
        {
            var valueStats = new (double Density, double A, double B)[2];
            for (var i = 0; i < 2; i++)
            {
                valueStats[i] = walkers[i].ExtractValueStats();
            }

            CombineMinStats(startKey, valueStats);
            while (!walkers[0].Finished && !walkers[1].Finished)
            {
                var next = new[] { walkers[0].NextKey, walkers[1].NextKey };
                var compare = next[0].CompareTo(next[1]);
                var toEnd = new[] { compare <= 0, compare >= 0 };
                var key = compare <= 0 ? next[0] : next[1];
                var matched = _walker == HistogramWalkerKind.ContainmentBased
                    ? new[] { walkers[1].CardDistinctNextStep(), walkers[0].CardDistinctNextStep() }
                    : new double[2];
                var stats = new (double Rows, double A, double B)[2];
                for (var i = 0; i < 2; i++)
                {
                    if (!walkers[i].Advance(key, toEnd[i], matched[i]))
                    {
                        return false;
                    }

                    stats[i] = walkers[i].ExtractStepStats();
                }

                CombineStepStats(key, stats);
            }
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

    private void CombineNullStats()
    {
        var distinct = 0.0;
        var density = 0.0;
        if (_cmp == NullSafeEqual)
        {
            var a = new[] { _hist[0].NullDistinct, _hist[1].NullDistinct };
            var b = new[] { _hist[0].NullDistinctUpper, _hist[1].NullDistinctUpper };
            var dens = new[] { _hist[0].NullDensity, _hist[1].NullDensity };
            (distinct, _, density) = ComputeNewValueInfo(0, a, b, dens);
            if (distinct > 0.0 && density > 0.0)
            {
                _outRows += Clamp(density * distinct);
            }
        }
        else
        {
            if (_preserveOther && _hist[1].NullDistinct > 0.0)
            {
                _nullRows += Clamp(_hist[1].NullDensity * _hist[1].NullDistinct);
            }

            if (_preserveOwn || Anti)
            {
                distinct = _hist[0].NullDistinct;
                density = _hist[0].NullDensity;
            }
        }

        if (_nullRows > 0.0)
        {
            density = Clamp(_nullRows + Clamp(density * distinct));
            distinct = 1.0;
        }

        if (distinct > 0.0 && density > 0.0)
        {
            _outNulls = density < 1.0 ? (1.0, Clamp(density * distinct)) : (density, distinct);
        }
    }

    private void ProcessUnmatchedOtherSideRows(double rows)
    {
        _walked[1] += rows;
        if (!_preserveOther)
        {
            return;
        }

        var counted = (_cmp & 1) != 0 && _walked[0] > 0.0;
        if (((_cmp & 4) != 0 && _total[0] > _walked[0]) || counted)
        {
            return;
        }

        _nullRows += rows;
    }

    private bool FAddUnmatched(bool head, int side)
    {
        if ((Anti && side == 0) || (side == 0 ? _preserveOwn : _preserveOther))
        {
            return true;
        }

        if (side == 0)
        {
            return head ? (_cmp & 1) != 0 : ((_cmp >> 2) & 1) != 0;
        }

        return head && (_cmp & 5) != 0;
    }

    private void DumpHead(Walker walker, int side, WalkKey startKey)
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

        if (!walker.AtEnd)
        {
            AddUnmatchedStepInfo(Truncate(walker.Hist.Steps[walker.Idx - 1], walker.Frac) with { Key = startKey }, side);
        }

        walker.HeadDumped = true;
    }

    private void DumpTail(Walker walker, int side)
    {
        var idx = walker.Idx;
        if (idx == 0 && walker.Dirty)
        {
            AddUnmatchedMinInfo(walker.Hist, side);
        }

        if (!walker.AtEnd && idx > 0 && idx <= walker.Hist.Steps.Length)
        {
            AddUnmatchedStepInfo(Truncate(walker.Hist.Steps[idx - 1], Clamp(1.0 - walker.Frac)), side);
        }

        for (var j = idx; j < walker.Hist.Steps.Length; j++)
        {
            AddUnmatchedStepInfo(walker.Hist.Steps[j], side);
        }
    }

    private static WalkStep Truncate(WalkStep step, double fraction) =>
        new(step.Key, Clamp(step.Rows * fraction), Clamp(step.Distinct * fraction), Clamp(step.DistinctUpper * fraction));

    private void CombineMinStats(WalkKey key, (double Density, double A, double B)[] vs)
    {
        var rows = new[] { Clamp(vs[0].Density * vs[0].A), Clamp(vs[1].Density * vs[1].A) };
        if (!_firstEmitted)
        {
            var a = new[] { vs[0].A, vs[1].A };
            var b = new[] { vs[0].B, vs[1].B };
            var dens = new[] { vs[0].Density, vs[1].Density };
            var (newA, newB, density) = ComputeNewValueInfo(0, a, b, dens);
            EmitMinimum(key, density, newA, newB);
            _outRows += density * newA;
            _firstEmitted = true;
            _walked[0] += rows[0];
            _walked[1] += rows[1];
            return;
        }

        ProcessUnmatchedOtherSideRows(rows[1]);
    }

    private void CombineStepStats(WalkKey key, (double Rows, double A, double B)[] stats)
    {
        var a = new[] { stats[0].A, stats[1].A };
        var b = new[] { stats[0].B, stats[1].B };
        var r = new[] { stats[0].Rows, stats[1].Rows };
        var dens = new[] { a[0] > 0.0 ? Clamp(r[0] / a[0]) : 0.0, a[1] > 0.0 ? Clamp(r[1] / a[1]) : 0.0 };
        var (newA, newB, rows) = ComputeNewStepInfo(0, a, b, dens, r);
        EmitStep(key, rows, newA, newB);
        _walked[0] += r[0];
        _walked[1] += r[1];
        _outRows += rows;
    }

    private void AddUnmatchedMinInfo(WalkHistogram hist, int side)
    {
        var rows = Clamp(hist.MinDensity * hist.MinDistinct);
        if (side != 0)
        {
            ProcessUnmatchedOtherSideRows(rows);
            return;
        }

        var a = new double[2];
        var b = new double[2];
        var dens = new double[2];
        a[side] = hist.MinDistinct;
        b[side] = hist.MinDistinctUpper;
        dens[side] = hist.MinDensity;
        var (newA, newB, density) = ComputeNewValueInfo(0, a, b, dens);
        EmitMinimum(hist.MinKey, density, newA, newB);
        _walked[0] += rows;
        _outRows += density * newA;
        _firstEmitted = true;
    }

    private void AddUnmatchedStepInfo(WalkStep step, int side)
    {
        if (side != 0)
        {
            ProcessUnmatchedOtherSideRows(step.Rows);
            return;
        }

        var a = new double[2];
        var b = new double[2];
        var dens = new double[2];
        var r = new double[2];
        a[side] = step.Distinct;
        b[side] = step.DistinctUpper;
        dens[side] = step.Distinct > 0.0 ? Clamp(step.Rows / step.Distinct) : 0.0;
        r[side] = step.Rows;
        var (newA, newB, rows) = ComputeNewStepInfo(0, a, b, dens, r);
        EmitStep(step.Key, rows, newA, newB);
        _walked[0] += step.Rows;
        _outRows += rows;
    }

    private (double NewA, double NewB, double Rows) ComputeNewStepInfo(int s, double[] a, double[] b, double[] dens, double[] r)
    {
        var o = 1 - s;
        var cmp = s != 0 ? Commute(_cmp) : _cmp;
        var fr = new[] { b[0] > 0.0 ? Clamp(a[0] / b[0]) : 0.0, b[1] > 0.0 ? Clamp(a[1] / b[1]) : 0.0 };
        double newA;
        double newB;
        double densityOther;
        if (cmp == NotEqual)
        {
            var minB = Math.Min(b[0], b[1]);
            newA = _hist[o].TotalDistinct > 1.0
                ? a[s]
                : Math.Max(0.0, Clamp(Clamp(a[s] * _hist[o].TotalDistinct) - Clamp(minB * fr[o])));
            newB = _hist[o].TotalDistinctUpper > 1.0
                ? b[s]
                : Math.Max(0.0, Clamp(Clamp(_hist[o].TotalDistinctUpper * b[s]) - b[o]));
            var matched = Clamp(Clamp(minB * fr[s]) * fr[o]);
            matched = a[s] > 0.0 ? Clamp(matched / a[s]) : 0.0;
            densityOther = Math.Max(0.0, Clamp(_total[o] - Clamp(matched * dens[o])));
        }
        else if (IsEquals(cmp))
        {
            newB = Math.Min(b[0], b[1]);
            newA = _simpleContainment ? Math.Min(a[0], a[1]) : Clamp(Clamp(newB * fr[0]) * fr[1]);
            densityOther = dens[o];
        }
        else
        {
            var greater = (cmp & 4) != 0;
            var x = greater ? _walked[o] : Clamp(Clamp(_total[o] - _walked[o]) - r[o]);
            if (x > 0.0)
            {
                newA = a[s];
                newB = b[s];
            }
            else
            {
                newA = a[o] == 0.0 ? 0.0 : greater ? Clamp(Clamp(1.0 - Clamp(1.0 / a[o])) * a[s]) : a[s];
                newB = b[o] == 0.0 ? 0.0 : greater ? Clamp(Clamp(1.0 - Clamp(1.0 / b[o])) * b[s]) : b[s];
            }

            densityOther = Clamp(Clamp(0.5 * r[o]) + x);
        }

        if (Filtering)
        {
            densityOther = 1.0;
            if (Anti)
            {
                newA = Math.Max(0.0, Clamp(a[s] - newA));
                newB = b[s];
            }
        }

        var rows = Clamp(Clamp(newA * dens[s]) * densityOther);
        if (s == 0)
        {
            if (_preserveOwn)
            {
                newA = a[0];
                newB = b[0];
            }

            if (_preserveOther)
            {
                var (matched, _, _) = ComputeNewStepInfo(1, a, b, dens, r);
                _nullRows += Clamp(Clamp(a[1] - matched) * dens[1]);
            }
        }

        return (newA, newB, rows);
    }

    private (double NewA, double NewB, double Density) ComputeNewValueInfo(int s, double[] a, double[] b, double[] dens)
    {
        var o = 1 - s;
        var cmp = s != 0 ? Commute(_cmp) : _cmp;
        double newA;
        double newB;
        double other;
        if (cmp == NotEqual)
        {
            if (_hist[o].TotalDistinct > 1.0)
            {
                newA = a[s];
                other = Math.Max(0.0, Clamp(_total[o] - Clamp(dens[o] * a[o])));
            }
            else
            {
                newA = Clamp(Math.Max(0.0, Clamp(_hist[o].TotalDistinct - a[o])) * a[s]);
                other = _total[o];
            }

            newB = _hist[o].TotalDistinctUpper > 1.0
                ? b[s]
                : Clamp(Math.Max(0.0, Clamp(_hist[o].TotalDistinctUpper - b[o])) * b[s]);
        }
        else if (IsEquals(cmp))
        {
            newB = Math.Min(b[0], b[1]);
            var fr0 = b[0] > 0.0 ? a[0] / b[0] : 0.0;
            var fr1 = b[1] > 0.0 ? a[1] / b[1] : 0.0;
            newA = _simpleContainment
                ? Math.Min(a[0], a[1])
                : newB > 0.0 ? Clamp(Clamp(fr0 * newB) * fr1) : 0.0;
            other = dens[o];
        }
        else
        {
            var equalBit = (cmp & 2) != 0;
            var greater = (cmp & 4) != 0;
            var x = greater ? _walked[o] : Clamp(Clamp(_total[o] - _walked[o]) - Clamp(a[o] * dens[o]));
            if (x < 0.0)
            {
                x = 0.0;
            }

            if (x > 0.0)
            {
                newA = a[s];
                newB = b[s];
                other = equalBit ? Clamp(x + Clamp(a[o] * dens[o])) : x;
            }
            else if (equalBit)
            {
                newB = Math.Min(b[0], b[1]);
                var fr0 = b[0] > 0.0 ? a[0] / b[0] : 0.0;
                var fr1 = b[1] > 0.0 ? a[1] / b[1] : 0.0;
                newA = newB > 0.0 ? Clamp(Clamp(fr0 * newB) * fr1) : 0.0;
                other = Clamp(x + dens[o]);
            }
            else
            {
                newA = 0.0;
                newB = 0.0;
                other = x;
            }
        }

        double density;
        if (Filtering)
        {
            density = 1.0 * dens[s];
            if (Anti)
            {
                newA = Math.Max(0.0, Clamp(a[s] - newA));
                newB = b[s];
            }
        }
        else
        {
            density = Clamp(other * dens[s]);
        }

        if (s == 0)
        {
            if (_preserveOwn && a[0] > 0.0)
            {
                var unmatched = Clamp(Clamp(a[0] - newA) * dens[0]);
                density = Clamp(Clamp(Clamp(density * newA) + unmatched) / a[0]);
                newA = a[0];
                newB = b[0];
            }

            if (_preserveOther)
            {
                var (matched, _, _) = ComputeNewValueInfo(1, a, b, dens);
                _nullRows += Clamp(Clamp(a[1] - matched) * dens[1]);
            }
        }

        return (newA, newB, density);
    }

    private enum LocateStatus
    {
        Found,
        BeyondEnd,
        Failed,
    }

    private readonly record struct Location(int Index, double Fraction, bool Exact);

    private static LocateStatus Locate(WalkHistogram hist, WalkKey search, int from, out Location location)
    {
        var steps = hist.Steps;
        var count = steps.Length;
        location = new Location(count + 1, 1.0, false);
        if (from >= count)
        {
            return LocateStatus.BeyondEnd;
        }

        var lo = from;
        var hi = count - 1;
        var found = false;
        var againstLast = search.CompareTo(steps[count - 1].Key);
        if (againstLast > 0)
        {
            return LocateStatus.BeyondEnd;
        }

        if (againstLast == 0)
        {
            found = true;
            lo = hi;
        }

        while (hi > lo)
        {
            var mid = (hi + lo) >> 1;
            var c = search.CompareTo(steps[mid].Key);
            if (c < 0)
            {
                hi = mid;
            }
            else if (c == 0)
            {
                lo = mid;
                hi = mid;
                found = true;
            }
            else
            {
                lo = mid + 1;
            }
        }

        double fraction;
        if (found)
        {
            fraction = 1.0;
        }
        else if (!TryFraction(hist, search, hist.Boundary(hi), hist.Boundary(hi + 1), out fraction))
        {
            return LocateStatus.Failed;
        }

        var index = Math.Min(count, hi + 1);
        var exact = found;
        if (fraction <= 0.0)
        {
            index--;
            fraction = 1.0;
            exact = true;
        }

        location = new Location(index, fraction, exact);
        return LocateStatus.Found;
    }

    private static bool TryFraction(WalkHistogram hist, WalkKey search, WalkKey lower, WalkKey upper, out double fraction)
    {
        var aboveLower = search.CompareTo(lower) >= 0;
        var belowUpper = search.CompareTo(upper) <= 0;
        if (!aboveLower || !belowUpper)
        {
            fraction = 0.5;
            return true;
        }

        if (hist.Kind == WalkKeyKind.SortOrderString)
        {
            return TryStringFraction(search, lower, upper, out fraction, out _);
        }

        if (hist.Kind != WalkKeyKind.Numeric
            || !TryDouble(search.Value, out var v)
            || !TryDouble(lower.Value, out var lo)
            || !TryDouble(upper.Value, out var hi))
        {
            fraction = 0.0;
            return false;
        }

        if (hi == lo)
        {
            fraction = lo <= v ? 1.0 : 0.0;
            return true;
        }

        var ratio = Clamp(Clamp(v - lo) / Clamp(hi - lo));
        fraction = Math.Min(ratio, 1.0);
        if (fraction < 0.0)
        {
            fraction = 0.0;
        }

        return true;
    }

    internal static bool TryStringFraction(WalkKey search, WalkKey lower, WalkKey upper, out double fraction, out bool interpolatedFromKeys)
    {
        fraction = 0.5;
        interpolatedFromKeys = false;
        if (search.Value is not SqlSortString searchText
            || lower.Value is not SqlSortString lowerText
            || upper.Value is not SqlSortString upperText
            || !searchText.TryKeyBytes(true, out var valueBytes)
            || !lowerText.TryKeyBytes(true, out var lowBytes)
            || !upperText.TryKeyBytes(true, out var highBytes))
        {
            return false;
        }

        var outcome = EngineSqlSortOrder.InterpolationOutcome.Unsupported;
        double interpolated = 0.0;
        if (searchText.SortId is EngineSqlSortOrder.BinarySortId or EngineSqlSortOrder.WideBinarySortId or EngineSqlSortOrder.WideBinary2SortId)
        {
            outcome = EngineSqlSortOrder.InterpolateBinary(lowBytes, valueBytes, highBytes, out interpolated);
        }
        else if (EngineSqlSortOrder.TryGet(searchText.SortId, out var order))
        {
            outcome = order.Interpolate(lowBytes, valueBytes, highBytes, out interpolated);
        }
        else
        {
            return false;
        }

        if (outcome == EngineSqlSortOrder.InterpolationOutcome.Interpolated)
        {
            fraction = interpolated;
            interpolatedFromKeys = true;
        }

        return true;
    }

    private static bool TryDouble(object value, out double result)
    {
        switch (value)
        {
            case byte or short or int or long or decimal or double or float:
                result = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                return true;
            case DateTime dt:
                result = dt.Ticks;
                return true;
            case TimeSpan ts:
                result = ts.Ticks;
                return true;
            default:
                result = 0.0;
                return false;
        }
    }

    internal sealed class Walker
    {
        private readonly HistogramWalkerKind _kind;

        public Walker(WalkHistogram hist, HistogramWalkerKind kind)
        {
            Hist = hist;
            _kind = kind;
        }

        public WalkHistogram Hist { get; }

        public int Idx { get; private set; }

        public double Frac { get; private set; }

        public double StartFrac { get; private set; }

        public bool AtEnd { get; private set; }

        public bool Dirty { get; private set; }

        public bool HeadDumped { get; set; }

        private double AccRows { get; set; }

        private double AccA { get; set; }

        private double AccB { get; set; }

        public bool Finished => Idx >= Hist.Steps.Length && AtEnd;

        public WalkKey NextKey => _kind == HistogramWalkerKind.Coarse ? Hist.LastKey : Hist.Boundary(AtEnd ? Idx + 1 : Idx);

        public double CardDistinctNextStep() =>
            AtEnd ? Hist.Steps[Idx].Distinct : Clamp(Clamp(1.0 - Frac) * Hist.Steps[Idx - 1].Distinct);

        public bool Start(WalkKey key, bool atOwnMin)
        {
            if (atOwnMin)
            {
                Idx = 0;
                Frac = 1.0;
                StartFrac = 1.0;
                AtEnd = true;
                Dirty = true;
                return true;
            }

            if (Locate(Hist, key, 0, out var location) == LocateStatus.Failed)
            {
                return false;
            }

            Idx = location.Index;
            Frac = location.Fraction;
            StartFrac = location.Fraction;
            AtEnd = location.Exact || location.Index >= Hist.Steps.Length + 1;
            Dirty = true;
            if (_kind == HistogramWalkerKind.ContainmentBased && !AtEnd && Idx > 0 && Hist.Steps[Idx - 1].Distinct > 0.0)
            {
                Frac = Clamp(1.0 / Hist.Steps[Idx - 1].Distinct);
                StartFrac = Frac;
            }

            return true;
        }

        public (double Density, double A, double B) ExtractValueStats()
        {
            Dirty = false;
            if (Idx == 0)
            {
                return (Hist.MinDensity, Hist.MinDistinct, Hist.MinDistinctUpper);
            }

            var step = Hist.Steps[Idx - 1];
            double a;
            double b;
            if (!HeadDumped)
            {
                a = Math.Min(Clamp(StartFrac * step.Distinct), 1.0);
                b = Math.Min(Clamp(StartFrac * step.DistinctUpper), 1.0);
            }
            else
            {
                a = 0.0;
                b = 0.0;
            }

            var density = step.Distinct > 0.0 ? Clamp(step.Rows / step.Distinct) : 0.0;
            return (density, a, b);
        }

        public bool Advance(WalkKey key, bool toEnd, double matchedDistinct) => _kind switch
        {
            HistogramWalkerKind.Linear => AdvanceLinear(key, toEnd),
            HistogramWalkerKind.ContainmentBased => AdvanceContainment(key, toEnd, matchedDistinct),
            _ => AdvanceCoarse(key, toEnd),
        };

        private bool AdvanceContainment(WalkKey key, bool toEnd, double matchedDistinct)
        {
            if (toEnd || Hist.Steps[AtEnd ? Idx : Idx - 1].Distinct == 0.0)
            {
                return AdvanceLinear(key, toEnd);
            }

            var distinct = Hist.Steps[AtEnd ? Idx : Idx - 1].Distinct;

            EnterNextStep();
            var share = Clamp(matchedDistinct / distinct);
            var rest = Clamp(1.0 - Frac);
            StartFrac = share > rest ? rest : share;
            Frac = Clamp(Frac + StartFrac);
            Dirty = true;
            return true;
        }

        private void EnterNextStep()
        {
            if (AtEnd)
            {
                Frac = 0.0;
                Idx++;
                AtEnd = false;
            }
        }

        private bool AdvanceLinear(WalkKey key, bool toEnd)
        {
            EnterNextStep();
            var target = 1.0;
            if (toEnd)
            {
                AtEnd = true;
            }
            else if (!TryLinearPosition(key, Hist.Boundary(Idx - 1), Hist.Boundary(Idx), out target))
            {
                return false;
            }

            StartFrac = Clamp(target - Frac);
            Frac = target;
            Dirty = true;
            return true;
        }

        private bool TryLinearPosition(WalkKey key, WalkKey lower, WalkKey upper, out double position)
        {
            position = Clamp(Clamp(1.0 + Frac) * 0.5);
            if (key.CompareTo(lower) < 0 || key.CompareTo(upper) > 0)
            {
                return true;
            }

            double interpolated;
            if (Hist.Kind == WalkKeyKind.SortOrderString)
            {
                if (!TryStringFraction(key, lower, upper, out interpolated, out var fromKeys))
                {
                    return false;
                }

                if (!fromKeys)
                {
                    return true;
                }
            }
            else if (!TryDouble(key.Value, out var v) || !TryDouble(lower.Value, out var lo) || !TryDouble(upper.Value, out var hi))
            {
                return true;
            }
            else if (hi == lo)
            {
                interpolated = lo > v ? 0.0 : 1.0;
            }
            else
            {
                var ratio = Clamp(Clamp(v - lo) / Clamp(hi - lo));
                var capped = ratio > 1.0 ? 1.0 : ratio;
                interpolated = capped < 0.0 ? 0.0 : capped;
            }

            if (!(Frac >= interpolated))
            {
                position = interpolated;
            }

            return true;
        }

        private bool AdvanceCoarse(WalkKey key, bool toEnd)
        {
            var steps = Hist.Steps;
            var count = steps.Length;
            var begin = AtEnd ? Idx + 1 : Idx;
            if (toEnd && Idx == 0)
            {
                var minRows = Clamp(Hist.MinDensity * Hist.MinDistinct);
                var notNull = Clamp(Hist.TotalRows - Hist.NullRows);
                var rows = Clamp(notNull - minRows);
                if (rows < 0.0 && Math.Abs(rows) <= OdblEpsilon)
                {
                    rows = 0.0;
                }

                AccRows = rows;
                AccA = Clamp(Clamp(Hist.TotalDistinct - Hist.NullDistinct) - Hist.MinDistinct);
                AccB = Clamp(Clamp(Hist.TotalDistinctUpper - Hist.NullDistinctUpper) - Hist.MinDistinctUpper);
                Idx = count;
                Frac = 1.0;
                AtEnd = true;
                Dirty = true;
                return true;
            }

            int targetIdx;
            double targetFrac;
            bool atEnd;
            if (toEnd)
            {
                targetIdx = count;
                targetFrac = 1.0;
                atEnd = true;
            }
            else
            {
                if (Locate(Hist, key, begin - 1, out var location) != LocateStatus.Found || location.Index > count)
                {
                    return false;
                }

                targetIdx = location.Index;
                targetFrac = location.Fraction;
                atEnd = location.Exact;
            }

            for (var k = begin; k <= targetIdx; k++)
            {
                var f = k == targetIdx ? targetFrac : 1.0;
                if (k == Idx)
                {
                    f = Clamp(f - Frac);
                    if (f < 0.0)
                    {
                        f = 0.0;
                    }
                }

                var step = steps[k - 1];
                AccRows = Clamp(AccRows + Clamp(f * step.Rows));
                AccA = Clamp(AccA + Clamp(f * step.Distinct));
                AccB = Clamp(AccB + Clamp(f * step.DistinctUpper));
            }

            Idx = targetIdx;
            Frac = targetFrac;
            AtEnd = atEnd;
            Dirty = true;
            return true;
        }

        public (double Rows, double A, double B) ExtractStepStats()
        {
            Dirty = false;
            if (_kind == HistogramWalkerKind.Coarse)
            {
                return (AccRows, AccA, AccB);
            }

            var step = Hist.Steps[Idx - 1];
            return (Clamp(StartFrac * step.Rows), Clamp(StartFrac * step.Distinct), Clamp(StartFrac * step.DistinctUpper));
        }
    }
}
