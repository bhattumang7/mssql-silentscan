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

        var partColumn = table.Columns.FirstOrDefault(c => string.Equals(c.Name, table.PartitioningColumnName, StringComparison.OrdinalIgnoreCase));
        if (partColumn?.Type is { IsStringFamily: true } partType
            && (partitionFunction.BoundaryValues.Any(v => v is not null && !Engine.Cardinality.EngineSqlSortOrder.StringDomainOrderIsModelled(partType, v))
                || domain.Intervals.Any(iv => IsUnmodelledStringBound(iv.Low, partType) || IsUnmodelledStringBound(iv.High, partType))))
        {
            return 1.0;
        }

        var boundaries = new List<ConstraintBound?>(partitionFunction.BoundaryValues.Count);
        foreach (var raw in partitionFunction.BoundaryValues)
        {
            boundaries.Add(ParseBoundary(raw));
        }

        var activePartitions = 0;
        for (var p = 0; p < totalPartitions; p++)
        {
            var prevBound = p == 0 ? null : boundaries[p - 1];
            var nextBound = p == totalPartitions - 1 ? null : boundaries[p];

            bool allowsNull;
            if (p < totalPartitions - 1 && nextBound is null)
            {
                allowsNull = partitionFunction.IsRangeRight;
            }
            else if (p > 0 && prevBound is null)
            {
                allowsNull = !partitionFunction.IsRangeRight;
            }
            else
            {
                allowsNull = p == 0;
            }

            var low = prevBound is { } prev
                ? prev with { IsInclusive = partitionFunction.IsRangeRight }
                : ConstraintBound.NegativeInfinity;
            var high = nextBound is { } next
                ? next with { IsInclusive = !partitionFunction.IsRangeRight }
                : ConstraintBound.PositiveInfinity;

            var partInterval = new ConstraintInterval(low, high);
            if ((allowsNull && domain.AllowsNull) || domain.Intervals.Any(iv => iv.Intersect(partInterval) is not null))
            {
                activePartitions++;
            }
        }

        return Math.Clamp((double)activePartitions / totalPartitions, 0.0, 1.0);
    }

    private static bool IsUnmodelledStringBound(ConstraintBound bound, SilentScan.Core.TypeInference.SqlType type) =>
        bound.StringValue is { } text && !Engine.Cardinality.EngineSqlSortOrder.StringDomainOrderIsModelled(type, text);

    private static ConstraintBound? ParseBoundary(string? raw)
    {
        if (raw is null || string.Equals(raw, "NULL", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var num))
        {
            return ConstraintBound.FromValue(num, isInclusive: true);
        }

        if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt))
        {
            return ConstraintBound.FromValue(dt, isInclusive: true);
        }

        if (Guid.TryParse(raw, out var guid))
        {
            return ConstraintBound.FromValue(guid, isInclusive: true);
        }

        return ConstraintBound.FromValue(raw, isInclusive: true);
    }
}
