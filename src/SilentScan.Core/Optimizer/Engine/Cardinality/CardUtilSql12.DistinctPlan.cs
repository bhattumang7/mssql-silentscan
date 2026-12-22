using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal enum DistinctPlanKind
{
    Trivial,
    UniqueKey,
    Collection,
}

internal sealed record DistinctPlan(DistinctPlanKind Kind, ColRefSet CoveredColumns);

internal sealed record DistinctPlanProperties(
    double Cardinality,
    ColRefSet OffsetB0Columns,
    ColRefSet? ConstraintColumns,
    ColRefSet OutputColumns,
    ColRefSet KeyColumns,
    ColRefSet ExtraColumns,
    Func<IReadOnlyList<ColRefId>, bool> CoversKey,
    Func<ColRefSet, int, DistinctPlan?> PlanFromCollection);

internal static partial class CardUtilSql12
{
    private const int RequireTwoColumns = 1;

    public static DistinctPlan? PlanDistinctCount(
        DistinctPlanProperties properties,
        ColRefSet requested,
        int flags,
        long availableStackBytes,
        IEngineErrorSink errors)
    {
        if (availableStackBytes < MinimumStackBytes)
        {
            errors.Report(new EngineError(StackExhaustedError, 17, 2));
        }

        var excluded = ColRefSet.Empty;
        var included = ColRefSet.Empty;
        foreach (var column in requested.ToList())
        {
            if (properties.Cardinality <= 1.0
                || properties.OffsetB0Columns.Contains(column)
                || properties.ConstraintColumns is { } constraint && constraint.Contains(column)
                || !properties.OutputColumns.Contains(column))
            {
                excluded = excluded.Add(column);
            }
            else
            {
                included = included.Add(column);
            }
        }

        var count = included.Count;
        if ((flags & RequireTwoColumns) != 0 && count < 2)
        {
            return null;
        }

        if (count == 0)
        {
            return new DistinctPlan(DistinctPlanKind.Trivial, excluded);
        }

        var columns = included.ToList();
        columns.AddRange(properties.ExtraColumns.ToList());
        if (properties.Cardinality == 1.0
            || !properties.KeyColumns.IsEmpty && properties.CoversKey(columns))
        {
            return new DistinctPlan(DistinctPlanKind.UniqueKey, requested);
        }

        var plan = properties.PlanFromCollection(included, flags);
        return plan is null ? null : plan with { CoveredColumns = plan.CoveredColumns.Union(excluded) };
    }
}
