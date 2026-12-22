namespace SilentScan.Core.Optimizer.Costing;

public readonly record struct InnerExecutionGoal(
    double RowGoal,
    double Rewinds,
    double Rebinds,
    bool Ordered,
    double InnerCard,
    double OuterRows);

public readonly record struct CorrelatedRewindsAndRebinds(
    double Rebinds,
    double RebindsPerOutputRow,
    double Rewinds,
    double RewindsPerOutputRow);

public readonly record struct RewindBucket(double Distinct, double Frequency);

public static class CorrelatedExecutionModel
{
    private const double Max = double.MaxValue;

    private const double CardInitial = 1.0;

    private const double Card1 = 1.0;

    public static double Handle(double value)
    {
        if (double.IsNaN(value))
        {
            return 0.0;
        }

        if (value > Max)
        {
            return Max;
        }

        return value < -Max ? -Max : value;
    }

    internal static double PowHandled(double value, double exponent)
    {
        var raw = Math.Pow(value, exponent);
        if (double.IsNaN(raw) || double.IsNegativeInfinity(raw))
        {
            return 0.0;
        }

        return double.IsPositiveInfinity(raw) ? Max : raw;
    }

    public static double DistinctInSampleWithReplacement(double population, double sample)
    {
        if (population <= 0.0)
        {
            return 0.0;
        }

        var miss = Handle(1.0 - Handle(1.0 / population));
        var untouched = PowHandled(miss, sample);
        return Handle(Handle(1.0 - untouched) * population);
    }

    private static double LogHandled(double value)
    {
        var raw = Math.Log(value);
        if (double.IsNaN(raw))
        {
            return double.NaN;
        }

        return raw;
    }

    private static bool TryLogRatio(double fillFraction, double step, out double ratio)
    {
        ratio = 0.0;
        var denominator = LogHandled(Handle(1.0 - Handle(1.0 / step)));
        if (double.IsNaN(denominator) || denominator == 0.0)
        {
            return false;
        }

        var clampedDenominator = Handle(denominator);
        var numerator = Handle(LogHandled(Handle(1.0 - Handle(fillFraction))));
        ratio = Handle(numerator / clampedDenominator);
        return true;
    }

    public static double PhysicalIos(
        double executions,
        double distinctExecutions,
        double pages,
        double cachedPages,
        bool ordered)
    {
        var a = executions < 1.0 ? 1.0 : executions;
        var b = distinctExecutions < 1.0 ? 1.0 : distinctExecutions;
        var p = pages < 1.0 ? 1.0 : pages;
        var m = cachedPages;

        var pagesFilled = 0.0;
        if (m < p)
        {
            pagesFilled = m;
            if (TryLogRatio(Handle(m / p), p, out var ratio))
            {
                pagesFilled = ratio;
            }
        }

        double result;
        if (ordered || p <= m || b < pagesFilled)
        {
            result = Handle(DistinctInSampleWithReplacement(pages, distinctExecutions));
            if (b < result)
            {
                result = b;
            }
        }
        else
        {
            var draws = pagesFilled;
            if (TryLogRatio(Handle(pagesFilled / b), b, out var distinctRatio))
            {
                draws = distinctRatio;
            }

            if (pagesFilled <= draws)
            {
                pagesFilled = draws;
            }

            var remaining = Handle(a - pagesFilled);
            if (remaining <= 0.0)
            {
                remaining = 0.0;
            }

            var coldFraction = Handle(1.0 - Handle(m / p));
            result = Handle(m + Handle(remaining * coldFraction));
        }

        return executions < result ? executions : result;
    }

    public static double DistinctExecutionsWithRowGoal(InnerExecutionGoal goal)
    {
        var outerRows = goal.OuterRows < Card1 ? Card1 : goal.OuterRows;
        var innerCard = goal.InnerCard < Card1 ? Card1 : goal.InnerCard;
        var rebinds = goal.Rebinds;
        var executions = Handle(rebinds + CardInitial);
        var scaled = Handle(Handle(goal.Rewinds + Handle(rebinds + Card1)) / outerRows);
        var candidate = Handle(scaled * innerCard);
        var distinct = candidate <= rebinds ? candidate : rebinds;
        if (!goal.Ordered)
        {
            var sampled = DistinctInSampleWithReplacement(innerCard, executions);
            if (distinct <= sampled)
            {
                distinct = sampled;
            }
        }

        return executions <= distinct && distinct != executions ? executions : distinct;
    }

    public static (double Rewinds, double Rebinds) TotalRewindsAndRebinds(
        bool innerCorrelated,
        double goalRewinds,
        double goalRebinds,
        double rewinds,
        double rebinds)
    {
        var executions = Handle(Handle(CardInitial + goalRewinds) + goalRebinds);
        var totalRewinds = Handle(executions * rewinds);
        var totalRebinds = Handle(executions * rebinds);
        if (rebinds > 0.0)
        {
            totalRebinds = Handle(goalRewinds + totalRebinds);
        }
        else
        {
            totalRewinds = Handle(goalRewinds + totalRewinds);
        }

        if (!innerCorrelated)
        {
            totalRewinds = Handle(goalRebinds + totalRewinds);
        }
        else
        {
            totalRebinds = Handle(goalRebinds + totalRebinds);
        }

        return (totalRewinds, totalRebinds);
    }

    public static double CardRewinds(IReadOnlyList<RewindBucket> buckets, double totalRows, double card)
    {
        ArgumentNullException.ThrowIfNull(buckets);
        if (!(totalRows > 0.0) || !(card > 0.0))
        {
            return 0.0;
        }

        var scale = Handle(card / totalRows);
        var sum = 0.0;
        foreach (var bucket in buckets)
        {
            var frequency = Handle(bucket.Frequency * scale);
            var repeats = Handle(frequency - 1.0);
            if (repeats < 0.0)
            {
                repeats = 0.0;
            }

            sum = Handle(sum + Handle(Handle(frequency * bucket.Distinct) * repeats));
        }

        return Handle(sum / card);
    }

    public static CorrelatedRewindsAndRebinds EstimateRebindsAndRewinds(
        double outputRows,
        double outerRows,
        double distinctOuter,
        bool ordered,
        double? histogramRewinds)
    {
        double rewinds;
        if (!ordered && histogramRewinds is { } fromHistogram)
        {
            rewinds = fromHistogram;
        }
        else if (!ordered)
        {
            rewinds = Handle(Handle(Handle(outerRows / distinctOuter) - 1.0));
        }
        else
        {
            rewinds = Handle(outerRows - distinctOuter);
        }

        var cap = Handle(outerRows - CardInitial);
        rewinds = rewinds > cap ? cap : rewinds;
        if (!(rewinds > 0.0))
        {
            rewinds = 0.0;
        }

        var rebinds = Handle(Handle(outerRows - rewinds) - CardInitial);
        if (rebinds < 0.0)
        {
            rebinds = 0.0;
        }

        if (outputRows == 0.0)
        {
            return new CorrelatedRewindsAndRebinds(rebinds, rebinds, rewinds, rewinds);
        }

        return new CorrelatedRewindsAndRebinds(
            rebinds,
            Handle(rebinds / outputRows),
            rewinds,
            Handle(rewinds / outputRows));
    }
}
