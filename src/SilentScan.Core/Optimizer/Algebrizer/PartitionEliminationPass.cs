using System.Globalization;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Algebrizer;

public static class PartitionEliminationPass
{
    public static double ComputeActivePartitionFraction(
        CatalogTable table,
        PartitionFunctionSignature partitionFunction,
        IReadOnlyList<ColumnBinding> bindings,
        ConstraintProperty queryConstraints)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(partitionFunction);
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(queryConstraints);

        var totalPartitions = partitionFunction.BoundaryValues.Count + 1;
        if (totalPartitions <= 1 || string.IsNullOrWhiteSpace(table.PartitioningColumnName))
        {
            return 1.0;
        }

        ColRefId? partColRef = null;
        foreach (var b in bindings)
        {
            if (string.Equals(b.ColumnName, table.PartitioningColumnName, StringComparison.OrdinalIgnoreCase))
            {
                partColRef = b.ColRef;
                break;
            }
        }

        if (!partColRef.HasValue)
        {
            return 1.0;
        }

        var domain = queryConstraints.GetDomain(partColRef.Value);
        if (domain.IsUnconstrained)
        {
            return 1.0;
        }

        if (domain.IsContradiction)
        {
            return 0.0;
        }

        var boundaries = new List<ConstraintBound>(partitionFunction.BoundaryValues.Count);
        foreach (var raw in partitionFunction.BoundaryValues)
        {
            if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var num))
            {
                boundaries.Add(ConstraintBound.FromValue(num, isInclusive: true));
            }
            else
            {
                boundaries.Add(ConstraintBound.FromValue(raw, isInclusive: true));
            }
        }

        var activePartitions = 0;
        for (var p = 0; p < totalPartitions; p++)
        {
            var low = p == 0
                ? ConstraintBound.NegativeInfinity
                : boundaries[p - 1] with { IsInclusive = partitionFunction.IsRangeRight };
            var high = p == totalPartitions - 1
                ? ConstraintBound.PositiveInfinity
                : boundaries[p] with { IsInclusive = !partitionFunction.IsRangeRight };

            var partInterval = new ConstraintInterval(low, high);
            if ((p == 0 && domain.AllowsNull) || domain.Intervals.Any(iv => iv.Intersect(partInterval) is not null))
            {
                activePartitions++;
            }
        }

        return Math.Clamp((double)activePartitions / totalPartitions, 0.0, 1.0);
    }
}
