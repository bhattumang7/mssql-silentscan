using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Core.Optimizer.Ir;

public sealed record PartitionNumberConstraint(bool IsNotNull, bool HasIntervals, ConstraintDomain Intervals)
{
    public ConstraintDomain ToDomain()
    {
        if (!HasIntervals)
        {
            return IsNotNull ? ConstraintDomain.NotNull : ConstraintDomain.Unconstrained;
        }

        return IsNotNull ? Intervals : Intervals.Union(ConstraintDomain.NullOnly);
    }
}

public sealed partial class ConstraintProperty
{
    public static PartitionNumberConstraint? FromPartitionNumberComparison(
        ComparisonOperator comparison,
        bool constantOnLeft,
        int? partitionNumber,
        IReadOnlyList<object?> boundaries,
        bool isRangeRight)
    {
        ArgumentNullException.ThrowIfNull(boundaries);

        if (partitionNumber is not { } number)
        {
            return null;
        }

        var mask = ComparisonMask(constantOnLeft ? ScalarOp.FlipComparison(comparison) : comparison);
        var selected = SelectPartitions(mask, number, boundaries.Count);

        var inRun = selected[0];
        var notNull = !inRun;
        object? lower = null;
        var intervals = ConstraintDomain.Contradiction;
        for (var i = 1; i <= boundaries.Count; i++)
        {
            var boundary = boundaries[i - 1];
            if (!inRun && selected[i])
            {
                if (boundary is null)
                {
                    notNull = !isRangeRight;
                }

                lower = boundary;
                inRun = true;
            }
            else if (inRun && !selected[i])
            {
                if (boundary is null)
                {
                    notNull = isRangeRight;
                }
                else
                {
                    intervals = intervals.Union(PartitionInterval(lower, boundary, isRangeRight));
                }

                lower = null;
                inRun = false;
            }
        }

        var hasIntervals = true;
        if (inRun)
        {
            if (lower is null)
            {
                hasIntervals = false;
            }
            else
            {
                intervals = intervals.Union(PartitionInterval(lower, null, isRangeRight));
            }
        }

        return new PartitionNumberConstraint(notNull, hasIntervals, intervals);
    }

    public static PartitionNumberConstraint FromPartitionOrdinal(
        int partition,
        IReadOnlyList<object?> boundaries,
        bool isRangeRight)
    {
        ArgumentNullException.ThrowIfNull(boundaries);

        var hasLower = partition != 0 && unchecked((uint)(partition - 1)) < (uint)boundaries.Count;
        var hasUpper = unchecked((uint)partition) < (uint)boundaries.Count;
        if (hasUpper && boundaries[partition] is null)
        {
            return new PartitionNumberConstraint(isRangeRight, true, ConstraintDomain.Contradiction);
        }

        var notNull = partition != 0;
        if (hasLower && boundaries[partition - 1] is null)
        {
            notNull = !isRangeRight;
            hasLower = false;
        }

        if (!hasLower && !hasUpper)
        {
            return new PartitionNumberConstraint(notNull, false, ConstraintDomain.Contradiction);
        }

        var interval = PartitionInterval(
            hasLower ? boundaries[partition - 1] : null,
            hasUpper ? boundaries[partition] : null,
            isRangeRight);
        return new PartitionNumberConstraint(notNull, true, interval);
    }

    private static bool[] SelectPartitions(int mask, int number, int boundaryCount)
    {
        var selected = new bool[boundaryCount + 1];
        var index = unchecked(number - 1);
        if ((mask & EqualMask) != 0 && index >= 0 && index <= boundaryCount)
        {
            selected[index] = true;
        }

        if ((mask & LessMask) != 0 && index > 0)
        {
            Array.Fill(selected, true, 0, Math.Min(index, boundaryCount + 1));
        }

        if ((mask & GreaterMask) != 0)
        {
            for (var i = Math.Max(number, 0); i <= boundaryCount; i++)
            {
                selected[i] = true;
            }
        }

        return selected;
    }

    private static ConstraintDomain PartitionInterval(object? lower, object? upper, bool isRangeRight)
    {
        var interval = ConstraintDomain.NotNull;
        if (lower is not null)
        {
            var op = isRangeRight ? ComparisonOperator.GreaterThanOrEqual : ComparisonOperator.GreaterThan;
            interval = interval.Intersect(ConstraintDomain.FromComparison(op, lower));
        }

        if (upper is not null)
        {
            var op = isRangeRight ? ComparisonOperator.LessThan : ComparisonOperator.LessThanOrEqual;
            interval = interval.Intersect(ConstraintDomain.FromComparison(op, upper));
        }

        return interval;
    }
}
