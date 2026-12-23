using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine;

public static class EngineCardinalityBridge
{
    public static IFilterPredicate? ToFilterPredicate(ScalarOp scalar, ColRefTable colRefs, bool keepExpressions = false)
    {
        switch (scalar)
        {
            case ScaComp { Left: ScaColRef lCol, Right: ScaConst rConst } cmp:
                if (colRefs.Get(lCol.ColRef).BaseColumnName is { } lName)
                {
                    return new ColumnComparisonPredicate(lName, cmp.Operator, rConst.IsNull ? null : rConst.Value, IsDistinctFrom: cmp.IsNullSafe);
                }

                break;

            case ScaComp { Left: ScaConst lConst, Right: ScaColRef rCol } cmp:
                if (colRefs.Get(rCol.ColRef).BaseColumnName is { } rName)
                {
                    return new ColumnComparisonPredicate(rName, ScalarOp.FlipComparison(cmp.Operator), lConst.IsNull ? null : lConst.Value, IsDistinctFrom: cmp.IsNullSafe);
                }

                break;

            case ScaComp { Left: ScaColRef lCol, Right: ScaParam } cmp:
                if (colRefs.Get(lCol.ColRef).BaseColumnName is { } lVariableName)
                {
                    return new ColumnComparisonPredicate(lVariableName, cmp.Operator, null, IsUnknownVariable: true, IsDistinctFrom: cmp.IsNullSafe);
                }

                break;

            case ScaComp { Left: ScaParam, Right: ScaColRef rCol } cmp:
                if (colRefs.Get(rCol.ColRef).BaseColumnName is { } rVariableName)
                {
                    return new ColumnComparisonPredicate(rVariableName, ScalarOp.FlipComparison(cmp.Operator), null, IsUnknownVariable: true, IsDistinctFrom: cmp.IsNullSafe);
                }

                break;

            case ScaIsNull { Child: ScaColRef nullCol } isNull:
                if (colRefs.Get(nullCol.ColRef).BaseColumnName is { } nullColName)
                {
                    return new ColumnNullPredicate(nullColName, isNull.IsNotNull);
                }

                break;

            case ScaInList { Column: ScaColRef inCol } inList:
                if (colRefs.Get(inCol.ColRef).BaseColumnName is { } inName)
                {
                    var values = inList.Values.OfType<ScaConst>().Select(c => c.IsNull ? null : c.Value).ToList();
                    return new ColumnInListPredicate(inName, values, IsNot: inList.IsNot);
                }

                break;

            case ScaBetween { Column: ScaColRef btwCol, Low: ScaConst low, High: ScaConst high } btw:
                if (colRefs.Get(btwCol.ColRef).BaseColumnName is { } btwName)
                {
                    if (btw.IsNot)
                    {
                        return new OrFilterPredicate(
                        [
                            new ColumnComparisonPredicate(btwName, ComparisonOperator.LessThan, low.IsNull ? null : low.Value),
                            new ColumnComparisonPredicate(btwName, ComparisonOperator.GreaterThan, high.IsNull ? null : high.Value),
                        ]);
                    }

                    return new ColumnBetweenPredicate(btwName, low.IsNull ? null : low.Value, high.IsNull ? null : high.Value);
                }

                break;

            case ScaLike { Column: ScaColRef likeCol, Pattern: ScaConst { Value: string pat } } like:
                if (colRefs.Get(likeCol.ColRef).BaseColumnName is { } likeName)
                {
                    return new ColumnLikePredicate(likeName, pat, IsNot: like.IsNot);
                }

                break;

            case ScaLogical { Operator: LogicalBoolOp.And } andOp:
            {
                var children = andOp.Children.Select(c => ToFilterPredicate(c, colRefs, keepExpressions)).OfType<IFilterPredicate>().ToList();
                return children.Count switch
                {
                    0 => null,
                    1 => children[0],
                    _ => new AndFilterPredicate(children),
                };
            }

            case ScaLogical { Operator: LogicalBoolOp.Or } orOp:
            {
                var children = new List<IFilterPredicate>(orOp.Children.Count);
                foreach (var child in orOp.Children)
                {
                    if (ToFilterPredicate(child, colRefs, keepExpressions) is not { } fp)
                    {
                        return null;
                    }

                    children.Add(fp);
                }

                return children.Count switch
                {
                    0 => null,
                    1 => children[0],
                    _ => new OrFilterPredicate(children),
                };
            }
        }

        return keepExpressions ? ToExpressionPredicate(scalar, colRefs) : null;
    }

    private static ColumnExpressionPredicate? ToExpressionPredicate(ScalarOp scalar, ColRefTable colRefs)
    {
        if (scalar is not (ScaComp { Left: ScaArithmetic or ScaConvert { IsImplicit: true, Child: ScaColRef } }
            or ScaComp { Right: ScaArithmetic } or ScaBetween { Column: ScaArithmetic }))
        {
            return null;
        }

        var names = scalar.UsedColRefs().ToList()
            .Select(column => colRefs.Get(column).BaseColumnName)
            .OfType<string>()
            .ToList();
        return names.Count > 0 ? new ColumnExpressionPredicate(names) : null;
    }

    public static List<JoinPredicate> ToJoinPredicates(IReadOnlyList<JoinColPredicate> preds, ColRefTable colRefs)
    {
        var result = new List<JoinPredicate>(preds.Count);
        foreach (var p in preds)
        {
            var lMeta = colRefs.Get(p.LeftCol);
            var rMeta = colRefs.Get(p.RightCol);
            result.Add(new JoinPredicate(
                lMeta.BaseColumnName ?? lMeta.DebugName,
                rMeta.BaseColumnName ?? rMeta.DebugName,
                p.Operator,
                IsNullSafeEqual: p.IsNullSafeEqual));
        }

        return result;
    }

    public static double EstimateSelectivity(CatalogTable table, ScalarOp pred, ColRefTable colRefs, CardinalityModelOptions ceOptions)
    {
        var filterPred = ToFilterPredicate(pred, colRefs);
        if (filterPred is null)
        {
            return pred is ScaLogical { Operator: LogicalBoolOp.And } andOp
                ? andOp.Children.Aggregate(1.0, (acc, c) => acc * EstimateSelectivity(table, c, colRefs, ceOptions))
                : CardinalityConstants.SelectivityEqual;
        }

        return FilterCardinalityEstimator.EstimateSelectivity(table, filterPred, ceOptions);
    }

    public static int EstimateRowBytes(CatalogTable table, IReadOnlyList<ColRefId> cols, ColRefTable colRefs)
    {
        return cols.Count > 0
            ? OperatorCostModel.RowBytes(cols.Select(colRefs.RowColumn))
            : OperatorCostModel.EstimateAverageRowBytes(table);
    }
}
