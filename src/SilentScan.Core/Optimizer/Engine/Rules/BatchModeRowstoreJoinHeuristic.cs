using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public static class BatchModeRowstoreJoinHeuristic
{
    public static bool IsPromising(EngineGroup first, EngineGroup second, RelJoin join, ColRefTable colRefs)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        ArgumentNullException.ThrowIfNull(join);
        ArgumentNullException.ThrowIfNull(colRefs);

        if (!join.Predicates.Any(p => p.Operator == ComparisonOperator.Equal))
        {
            return false;
        }

        if (!PredicateColumnsBatchSupported(join, colRefs))
        {
            return false;
        }

        var secondIsSmaller = second.EstimatedRows < first.EstimatedRows;
        var smaller = secondIsSmaller ? second : first;
        var larger = secondIsSmaller ? first : second;

        if (CostConstants.BatchModeRowstoreThreshold > larger.EstimatedRows)
        {
            return false;
        }

        if (CostConstants.BatchModeRowstoreThreshold <= smaller.EstimatedRows)
        {
            return true;
        }

        if (larger.SingleTable is not { } table)
        {
            return true;
        }

        var joinColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var predicate in join.Predicates)
        {
            var column = larger.Properties.OutputCols.Contains(predicate.LeftCol) ? predicate.LeftCol : predicate.RightCol;
            if (larger.Properties.OutputCols.Contains(column) && colRefs.Get(column).BaseColumnName is { } name)
            {
                joinColumns.Add(name);
            }
        }

        return !table.Indexes.Any(i => i.KeyColumns.Count > 0 && joinColumns.Contains(i.KeyColumns[0]));
    }

    private static bool PredicateColumnsBatchSupported(RelJoin join, ColRefTable colRefs)
    {
        var columns = new List<ColRefId>();
        foreach (var predicate in join.Predicates)
        {
            columns.Add(predicate.LeftCol);
            columns.Add(predicate.RightCol);
        }

        if (join.ResidualPredicate is { } residual)
        {
            columns.AddRange(residual.UsedColRefs().ToList());
        }

        return columns.All(c => colRefs.Get(c).Type is not { } type || Costing.EngineOperatorCostVerifier.IsBatchModeEligibleType(type));
    }
}
