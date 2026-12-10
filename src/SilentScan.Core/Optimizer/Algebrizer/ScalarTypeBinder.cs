using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Algebrizer;

public static class ScalarTypeBinder
{
    public static SqlType? InferType(ScalarOp expr, ColRefTable colRefs)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(colRefs);

        return expr switch
        {
            ScaColRef c => colRefs.Get(c.ColRef).Type,
            ScaConst k => k.Type,
            ScaConvert cv => cv.TargetType,
            ScaCollate cl => InferType(cl.Child, colRefs),
            ScaArithmetic ar => InferArithmeticType(ar, colRefs),
            ScaCase cs => InferCaseType(cs, colRefs),
            ScaIntrinsic fn => InferIntrinsicType(fn, colRefs),
            ScaComp or ScaIsNull or ScaLogical or ScaInList or ScaLike or ScaBetween => new SqlType(SqlTypeCategory.Bit),
            _ => null,
        };
    }

    public static ScalarOp InsertImplicitConversions(
        ScalarOp expr,
        ColRefTable colRefs,
        int? compatibilityLevel = null)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(colRefs);

        switch (expr)
        {
            case ScaComp cmp:
            {
                var left = InsertImplicitConversions(cmp.Left, colRefs, compatibilityLevel);
                var right = InsertImplicitConversions(cmp.Right, colRefs, compatibilityLevel);
                var lType = InferType(left, colRefs);
                var rType = InferType(right, colRefs);
                if (lType is not null && rType is not null && lType.Category != rType.Category)
                {
                    var outcome = ConversionModel.Compare(lType, rType, null, compatibilityLevel);
                    if (outcome is { ColumnConverted: true })
                    {
                        left = new ScaConvert(left, rType, IsImplicit: true);
                    }
                    else if (outcome is { ColumnConverted: false } && lType.Category != rType.Category)
                    {
                        var rev = ConversionModel.Compare(rType, lType, null, compatibilityLevel);
                        if (rev is { ColumnConverted: true })
                        {
                            right = new ScaConvert(right, lType, IsImplicit: true);
                        }
                    }
                }

                return cmp with { Left = left, Right = right };
            }

            case ScaLogical log:
                return log with
                {
                    Children = EquatableList.From(log.Children.Select(c => InsertImplicitConversions(c, colRefs, compatibilityLevel))),
                };

            case ScaArithmetic ar:
            {
                var left = InsertImplicitConversions(ar.Left, colRefs, compatibilityLevel);
                var right = InsertImplicitConversions(ar.Right, colRefs, compatibilityLevel);
                var target = InferArithmeticType(ar with { Left = left, Right = right }, colRefs);
                if (target is not null)
                {
                    var lt = InferType(left, colRefs);
                    var rt = InferType(right, colRefs);
                    if (lt is not null && lt.Category != target.Category)
                    {
                        left = new ScaConvert(left, target, IsImplicit: true);
                    }

                    if (rt is not null && rt.Category != target.Category)
                    {
                        right = new ScaConvert(right, target, IsImplicit: true);
                    }
                }

                return ar with { Left = left, Right = right };
            }

            default:
                return expr;
        }
    }

    public static bool HasPlanAffectingImplicitConvertOnColumn(
        ScalarOp predicate,
        ColRefId colRef,
        ColRefTable colRefs,
        int? compatibilityLevel = null)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(colRefs);

        var colType = colRefs.Get(colRef).Type;
        if (colType is null)
        {
            return false;
        }

        foreach (var leaf in FlattenConjuncts(predicate))
        {
            if (leaf is ScaComp cmp)
            {
                if (CheckSide(cmp.Left, cmp.Right, colRef, colType, colRefs, compatibilityLevel)
                    || CheckSide(cmp.Right, cmp.Left, colRef, colType, colRefs, compatibilityLevel))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool CheckSide(
        ScalarOp colSide,
        ScalarOp otherSide,
        ColRefId colRef,
        SqlType colType,
        ColRefTable colRefs,
        int? compatibilityLevel)
    {
        var inner = colSide is ScaConvert { IsImplicit: true } cv ? cv.Child : colSide;
        if (inner is not ScaColRef scr || scr.ColRef != colRef)
        {
            return false;
        }

        var otherType = InferType(otherSide, colRefs);
        if (otherType is null)
        {
            return false;
        }

        var outcome = ConversionModel.Compare(colType, otherType, null, compatibilityLevel);
        return outcome is { ColumnConverted: true, Decision.KeepsSeek: false };
    }

    private static SqlType? InferArithmeticType(ScaArithmetic ar, ColRefTable colRefs)
    {
        var lt = InferType(ar.Left, colRefs);
        var rt = InferType(ar.Right, colRefs);
        if (lt is null)
        {
            return rt;
        }

        if (rt is null)
        {
            return lt;
        }

        return ConversionModel.PrecedenceRank(lt.Category) >= ConversionModel.PrecedenceRank(rt.Category) ? lt : rt;
    }

    private static SqlType? InferCaseType(ScaCase cs, ColRefTable colRefs)
    {
        SqlType? best = cs.Else is not null ? InferType(cs.Else, colRefs) : null;
        foreach (var branch in cs.Branches)
        {
            var bt = InferType(branch.Then, colRefs);
            if (bt is not null && (best is null || ConversionModel.PrecedenceRank(bt.Category) > ConversionModel.PrecedenceRank(best.Category)))
            {
                best = bt;
            }
        }

        return best;
    }

    private static SqlType? InferIntrinsicType(ScaIntrinsic fn, ColRefTable colRefs)
    {
        if (fn.FunctionName.Equals("LEN", StringComparison.OrdinalIgnoreCase)
            || fn.FunctionName.Equals("DATALENGTH", StringComparison.OrdinalIgnoreCase)
            || fn.FunctionName.Equals("CHARINDEX", StringComparison.OrdinalIgnoreCase))
        {
            return new SqlType(SqlTypeCategory.Int);
        }

        if (fn.FunctionName.Equals("ISNULL", StringComparison.OrdinalIgnoreCase) && fn.Arguments.Count >= 1)
        {
            return InferType(fn.Arguments[0], colRefs);
        }

        if (fn.FunctionName.Equals("LEFT", StringComparison.OrdinalIgnoreCase)
            || fn.FunctionName.Equals("RIGHT", StringComparison.OrdinalIgnoreCase)
            || fn.FunctionName.Equals("SUBSTRING", StringComparison.OrdinalIgnoreCase))
        {
            return fn.Arguments.Count >= 1 ? InferType(fn.Arguments[0], colRefs) : null;
        }

        return null;
    }

    private static IEnumerable<ScalarOp> FlattenConjuncts(ScalarOp pred)
    {
        if (pred is ScaLogical { Operator: LogicalBoolOp.And } andOp)
        {
            foreach (var c in andOp.Children)
            {
                foreach (var leaf in FlattenConjuncts(c))
                {
                    yield return leaf;
                }
            }

            yield break;
        }

        yield return pred;
    }
}
