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

        var boundaries = new List<object?>(partitionFunction.BoundaryValues.Count);
        foreach (var raw in partitionFunction.BoundaryValues)
        {
            boundaries.Add(ParseBoundary(raw, partColumn?.Type));
        }

        var activePartitions = 0;
        for (var p = 0; p < totalPartitions; p++)
        {
            var partition = ConstraintProperty.FromPartitionOrdinal(p, boundaries, partitionFunction.IsRangeRight).ToDomain();
            if (!domain.Intersect(partition).IsContradiction)
            {
                activePartitions++;
            }
        }

        return Math.Clamp((double)activePartitions / totalPartitions, 0.0, 1.0);
    }

    private static bool IsUnmodelledStringBound(ConstraintBound bound, SilentScan.Core.TypeInference.SqlType type) =>
        bound.StringValue is { } text && !Engine.Cardinality.EngineSqlSortOrder.StringDomainOrderIsModelled(type, text);

    private static object? ParseBoundary(string? raw, SilentScan.Core.TypeInference.SqlType? type)
    {
        if (raw is null || string.Equals(raw, "NULL", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (type is not null && TemporalConstant.IsTemporal(type))
        {
            return TemporalConstant.TryCreate(type, raw) ?? (object)raw;
        }

        if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var num))
        {
            return num;
        }

        if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt))
        {
            return dt;
        }

        if (Guid.TryParse(raw, out var guid))
        {
            return guid;
        }

        return raw;
    }
}
