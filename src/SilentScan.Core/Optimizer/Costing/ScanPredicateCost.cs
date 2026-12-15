using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Costing;

public static class ScanPredicateCost
{
    public static double? TryUnits(ScalarOp predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var conjuncts = ScalarOp.FlattenConjuncts(predicate).ToList();
        foreach (var conjunct in conjuncts)
        {
            if (conjunct is not ScaComp comp || !IsLeaf(comp.Left) || !IsLeaf(comp.Right))
            {
                return null;
            }
        }

        return LoopJoinCostModel.ResidualPredicateUnits(conjuncts.Count);
    }

    public static double PerExecutionCpu(double rowsRead, double units) => rowsRead * (CostConstants.FilterBaseCpuPerRow + (units * CostConstants.PredicateExprCpuPerUnit));

    private static bool IsLeaf(ScalarOp op) => op is ScaColRef or ScaConst;
}
