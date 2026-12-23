using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Algebrizer;

public static class ScalarTypeBinder
{
    public static SqlType? InferType(ScalarOp expr, ColRefTable colRefs, DatabaseCatalog? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(colRefs);

        return expr switch
        {
            ScaColRef c => colRefs.Get(c.ColRef).Type,
            ScaConst k => k.Type,
            ScaParam p => p.Type,
            ScaConvert cv => InferConvertType(cv, colRefs, catalog),
            ScaCollate cl => InferCollateType(cl, colRefs, catalog),
            ScaArithmetic ar => InferArithmeticType(ar, colRefs, catalog),
            ScaCase cs => InferCaseType(cs, colRefs, catalog),
            ScaAggFunc agg => InferAggregateType(agg, colRefs, catalog),
            ScaIntrinsic fn => InferIntrinsicType(fn, colRefs, catalog),
            ScaComp or ScaIsNull or ScaLogical or ScaInList or ScaLike or ScaBetween => new SqlType(SqlTypeCategory.Bit),
            _ => null,
        };
    }

    public static DerivedScalarType DeriveType(ScalarOp expr, ColRefTable colRefs, BindSession session) =>
        DerivedScalarTypeBinder.Derive(expr, colRefs, session);

    public static ScalarOp InsertImplicitConversions(
        ScalarOp expr,
        ColRefTable colRefs,
        int? compatibilityLevel = null,
        DatabaseCatalog? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(colRefs);

        switch (expr)
        {
            case ScaComp cmp:
            {
                var left = InsertImplicitConversions(cmp.Left, colRefs, compatibilityLevel, catalog);
                var right = InsertImplicitConversions(cmp.Right, colRefs, compatibilityLevel, catalog);
                var lType = InferType(left, colRefs, catalog);
                var rType = InferType(right, colRefs, catalog);
                if (lType is not null && rType is not null && TypesNeedComparisonConversion(lType, rType))
                {
                    var collation = ComparisonCollation(lType, rType);
                    var outcome = ConversionModel.Compare(lType, rType, collation, compatibilityLevel);
                    if (outcome is { ColumnConverted: true })
                    {
                        left = new ScaConvert(left, rType, IsImplicit: true);
                    }
                    else if (outcome is { ColumnConverted: false })
                    {
                        var rev = ConversionModel.Compare(rType, lType, collation, compatibilityLevel);
                        if (rev is { ColumnConverted: true })
                        {
                            right = new ScaConvert(right, lType, IsImplicit: true);
                        }
                    }
                }

                return cmp with { Left = left, Right = right };
            }

            case ScaInList inList:
            {
                var col = InsertImplicitConversions(inList.Column, colRefs, compatibilityLevel, catalog);
                var colType = InferType(col, colRefs, catalog);
                var newVals = new List<ScalarOp>(inList.Values.Count);
                SqlType? promotedColType = null;
                foreach (var v in inList.Values)
                {
                    var convertedVal = InsertImplicitConversions(v, colRefs, compatibilityLevel, catalog);
                    var valType = InferType(convertedVal, colRefs, catalog);
                    if (colType is not null && valType is not null && TypesNeedComparisonConversion(colType, valType))
                    {
                        var collation = ComparisonCollation(colType, valType);
                        var colOutcome = ConversionModel.Compare(colType, valType, collation, compatibilityLevel);
                        if (colOutcome is { ColumnConverted: true }
                            && (promotedColType is null
                                || ConversionModel.Compare(promotedColType, valType, ComparisonCollation(promotedColType, valType), compatibilityLevel) is { ColumnConverted: true }))
                        {
                            promotedColType = valType;
                        }
                    }

                    newVals.Add(convertedVal);
                }

                if (promotedColType is not null)
                {
                    col = new ScaConvert(col, promotedColType, IsImplicit: true);
                    for (var i = 0; i < newVals.Count; i++)
                    {
                        newVals[i] = MaybeWrapBound(newVals[i], promotedColType, colRefs, compatibilityLevel, catalog);
                    }
                }
                else if (colType is not null)
                {
                    for (var i = 0; i < newVals.Count; i++)
                    {
                        newVals[i] = MaybeWrapBound(newVals[i], colType, colRefs, compatibilityLevel, catalog);
                    }
                }

                return inList with { Column = col, Values = EquatableList.From(newVals) };
            }

            case ScaBetween btw:
            {
                var col = InsertImplicitConversions(btw.Column, colRefs, compatibilityLevel, catalog);
                var low = InsertImplicitConversions(btw.Low, colRefs, compatibilityLevel, catalog);
                var high = InsertImplicitConversions(btw.High, colRefs, compatibilityLevel, catalog);
                var colType = InferType(col, colRefs, catalog);
                if (colType is not null)
                {
                    var targetType = HigherPrecedenceType(
                        colType,
                        InferType(low, colRefs, catalog),
                        InferType(high, colRefs, catalog),
                        compatibilityLevel);
                    if (targetType is not null)
                    {
                        col = new ScaConvert(col, targetType, IsImplicit: true);
                    }

                    var boundTarget = targetType ?? colType;
                    low = MaybeWrapBound(low, boundTarget, colRefs, compatibilityLevel, catalog);
                    high = MaybeWrapBound(high, boundTarget, colRefs, compatibilityLevel, catalog);
                }

                return btw with { Column = col, Low = low, High = high };
            }

            case ScaLogical log:
                return log with
                {
                    Children = EquatableList.From(log.Children.Select(c => InsertImplicitConversions(c, colRefs, compatibilityLevel, catalog))),
                };

            case ScaArithmetic ar:
            {
                var left = InsertImplicitConversions(ar.Left, colRefs, compatibilityLevel, catalog);
                var right = InsertImplicitConversions(ar.Right, colRefs, compatibilityLevel, catalog);
                var target = InferArithmeticType(ar with { Left = left, Right = right }, colRefs, catalog);
                if (target is not null)
                {
                    var lt = InferType(left, colRefs, catalog);
                    var rt = InferType(right, colRefs, catalog);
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
        int? compatibilityLevel = null,
        DatabaseCatalog? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(colRefs);

        var colType = colRefs.Get(colRef).Type;
        if (colType is null)
        {
            return false;
        }

        return FlattenConjuncts(predicate).Any(leaf => LeafHasPlanAffectingImplicitConvert(leaf, colRef, colType, colRefs, compatibilityLevel, catalog));
    }

    private static bool LeafHasPlanAffectingImplicitConvert(
        ScalarOp leaf,
        ColRefId colRef,
        SqlType colType,
        ColRefTable colRefs,
        int? compatibilityLevel,
        DatabaseCatalog? catalog) => leaf switch
    {
        ScaComp cmp =>
            CheckSide(cmp.Left, cmp.Right, colRef, colType, colRefs, compatibilityLevel, catalog)
            || CheckSide(cmp.Right, cmp.Left, colRef, colType, colRefs, compatibilityLevel, catalog),
        ScaInList inList =>
            inList.Values.Any(v => CheckSide(inList.Column, v, colRef, colType, colRefs, compatibilityLevel, catalog)),
        ScaBetween btw =>
            CheckSide(btw.Column, btw.Low, colRef, colType, colRefs, compatibilityLevel, catalog)
            || CheckSide(btw.Column, btw.High, colRef, colType, colRefs, compatibilityLevel, catalog),
        ScaLike lk =>
            CheckSide(lk.Column, lk.Pattern, colRef, colType, colRefs, compatibilityLevel, catalog),
        ScaLogical { Operator: LogicalBoolOp.Or } orPred =>
            orPred.Children.Any(arm => LeafHasPlanAffectingImplicitConvert(arm, colRef, colType, colRefs, compatibilityLevel, catalog)),
        _ => false,
    };

    private static ScalarOp MaybeWrapBound(
        ScalarOp bound,
        SqlType colType,
        ColRefTable colRefs,
        int? compatibilityLevel,
        DatabaseCatalog? catalog)
    {
        var bt = InferType(bound, colRefs, catalog);
        if (bt is not null && TypesNeedComparisonConversion(bt, colType))
        {
            var rev = ConversionModel.Compare(bt, colType, ComparisonCollation(bt, colType), compatibilityLevel);
            if (rev is { ColumnConverted: true })
            {
                return new ScaConvert(bound, colType, IsImplicit: true);
            }
        }

        return bound;
    }

    private static bool CheckSide(
        ScalarOp colSide,
        ScalarOp otherSide,
        ColRefId colRef,
        SqlType colType,
        ColRefTable colRefs,
        int? compatibilityLevel,
        DatabaseCatalog? catalog)
    {
        var inner = colSide is ScaConvert { IsImplicit: true } cv ? cv.Child : colSide;
        if (inner is not ScaColRef scr || scr.ColRef != colRef)
        {
            return false;
        }

        var otherType = InferType(otherSide, colRefs, catalog);
        if (otherType is null)
        {
            return false;
        }

        var comparisonCollation = ComparisonCollation(colType, otherType);
        var outcome = ConversionModel.Compare(colType, otherType, comparisonCollation, compatibilityLevel);
        return outcome is { ColumnConverted: true, Decision.KeepsSeek: false };
    }

    internal static bool ComparisonKeepsOperandBare(
        ScalarOp bareOperand,
        ScalarOp other,
        ColRefTable colRefs,
        int? compatibilityLevel = null,
        DatabaseCatalog? catalog = null)
    {
        var bareType = InferType(bareOperand, colRefs, catalog);
        var otherType = InferType(other, colRefs, catalog);
        if (bareType is null || otherType is null)
        {
            return false;
        }

        if (!TypesNeedComparisonConversion(bareType, otherType))
        {
            return true;
        }

        return ConversionModel.Compare(bareType, otherType, ComparisonCollation(bareType, otherType), compatibilityLevel)
            is { ImplicitConversionFails: false, ColumnConverted: false };
    }

    private static Collation? ComparisonCollation(SqlType left, SqlType right) =>
        ExpressionTypeInferencer.DominantCollation(left.Collation, right.Collation);

    private static bool TypesNeedComparisonConversion(SqlType left, SqlType right) =>
        left.Category != right.Category
        || left.IsMax != right.IsMax
        || (left.IsStringFamily && right.IsStringFamily
            && left.Collation is not null && right.Collation is not null
            && !left.Collation.Equals(right.Collation))
        || (left.Category == SqlTypeCategory.Decimal && right.Category == SqlTypeCategory.Decimal
            && (left.Precision != right.Precision || left.Scale != right.Scale))
        || (left.Category is SqlTypeCategory.Time or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset
            && right.Category == left.Category
            && left.Scale != right.Scale);

    private static SqlType? HigherPrecedenceType(
        SqlType colType,
        SqlType? lowType,
        SqlType? highType,
        int? compatibilityLevel)
    {
        SqlType? winner = null;
        foreach (var boundType in new[] { lowType, highType })
        {
            if (boundType is null || boundType.Category == colType.Category)
            {
                continue;
            }

            if (ConversionModel.Compare(colType, boundType, null, compatibilityLevel) is { ColumnConverted: true }
                && (winner is null || ConversionModel.Compare(winner, boundType, null, compatibilityLevel) is { ColumnConverted: true }))
            {
                winner = boundType;
            }
        }

        return winner;
    }

    private static SqlType InferConvertType(ScaConvert cv, ColRefTable colRefs, DatabaseCatalog? catalog)
    {
        if (cv.TargetType.IsStringFamily && cv.TargetType.Collation is null)
        {
            var childType = InferType(cv.Child, colRefs, catalog);
            if (childType is { IsStringFamily: true, Collation: { } childCollation })
            {
                return cv.TargetType with { Collation = childCollation };
            }
        }

        return cv.TargetType;
    }

    private static SqlType? InferCollateType(ScaCollate cl, ColRefTable colRefs, DatabaseCatalog? catalog)
    {
        var childType = InferType(cl.Child, colRefs, catalog);
        if (childType is { IsStringFamily: true })
        {
            return childType with { Collation = new Collation(cl.CollationName, CollationSource.ExplicitCollateClause) };
        }

        return childType;
    }

    private static SqlType? InferArithmeticType(ScaArithmetic ar, ColRefTable colRefs, DatabaseCatalog? catalog)
    {
        var lt = InferType(ar.Left, colRefs, catalog);
        var rt = InferType(ar.Right, colRefs, catalog);
        if (lt is null)
        {
            return rt;
        }

        if (rt is null)
        {
            return lt;
        }

        var binaryOp = ar.Operator.ToUpperInvariant() switch
        {
            "CONCAT" or "||" => Microsoft.SqlServer.TransactSql.ScriptDom.BinaryExpressionType.Concat,
            "MULTIPLY" or "*" => Microsoft.SqlServer.TransactSql.ScriptDom.BinaryExpressionType.Multiply,
            "DIVIDE" or "/" => Microsoft.SqlServer.TransactSql.ScriptDom.BinaryExpressionType.Divide,
            "MODULO" or "%" => Microsoft.SqlServer.TransactSql.ScriptDom.BinaryExpressionType.Modulo,
            "SUBTRACT" or "-" => Microsoft.SqlServer.TransactSql.ScriptDom.BinaryExpressionType.Subtract,
            _ => Microsoft.SqlServer.TransactSql.ScriptDom.BinaryExpressionType.Add,
        };

        var narrowedLeft = rt.Category == SqlTypeCategory.Decimal ? TryNarrowIntConstToDecimal(ar.Left) : null;
        var narrowedRight = lt.Category == SqlTypeCategory.Decimal ? TryNarrowIntConstToDecimal(ar.Right) : null;
        return ExpressionTypeInferencer.ResolveBinaryTypes(binaryOp, lt, rt, narrowedLeft, narrowedRight);
    }

    private static SqlType? TryNarrowIntConstToDecimal(ScalarOp expr)
    {
        if (expr is not ScaConst { IsNull: false, Value: int or short or byte })
        {
            return null;
        }

        var val = Convert.ToInt64(expr is ScaConst c ? c.Value : 0, System.Globalization.CultureInfo.InvariantCulture);
        if (val < int.MinValue || val > int.MaxValue)
        {
            return null;
        }

        var digits = val == 0 ? 1 : (int)Math.Floor(Math.Log10(Math.Abs((double)val))) + 1;
        return new SqlType(SqlTypeCategory.Decimal, Precision: Math.Max(1, digits), Scale: 0);
    }

    private static SqlType? InferCaseType(ScaCase cs, ColRefTable colRefs, DatabaseCatalog? catalog)
    {
        var branches = new List<SqlType?>();
        foreach (var branch in cs.Branches.Where(branch => branch.Then is not ScaConst { IsNull: true }))
        {
            branches.Add(InferType(branch.Then, colRefs, catalog));
        }

        if (cs.Else is not null and not ScaConst { IsNull: true })
        {
            branches.Add(InferType(cs.Else, colRefs, catalog));
        }

        return ExpressionTypeInferencer.MergeBranchTypes(branches);
    }

    private static SqlType? InferAggregateType(ScaAggFunc agg, ColRefTable colRefs, DatabaseCatalog? catalog)
    {
        if (agg.AggregateName.Equals("COUNT", StringComparison.OrdinalIgnoreCase))
        {
            return new SqlType(SqlTypeCategory.Int);
        }

        if (agg.AggregateName.ToUpperInvariant() is "VAR" or "VARP" or "STDEV" or "STDEVP")
        {
            return new SqlType(SqlTypeCategory.Float);
        }

        if (agg.AggregateName.ToUpperInvariant() is "COUNT_BIG" or "APPROX_COUNT_DISTINCT")
        {
            return new SqlType(SqlTypeCategory.BigInt);
        }

        if (agg.Argument is null)
        {
            return null;
        }

        var argType = InferType(agg.Argument, colRefs, catalog);
        if (argType is null)
        {
            return null;
        }

        if (agg.AggregateName.Equals("SUM", StringComparison.OrdinalIgnoreCase))
        {
            return argType.Category switch
            {
                SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int => new SqlType(SqlTypeCategory.Int),
                SqlTypeCategory.BigInt => new SqlType(SqlTypeCategory.BigInt),
                SqlTypeCategory.SmallMoney or SqlTypeCategory.Money => new SqlType(SqlTypeCategory.Money),
                SqlTypeCategory.Real or SqlTypeCategory.Float => new SqlType(SqlTypeCategory.Float),
                SqlTypeCategory.Decimal => new SqlType(SqlTypeCategory.Decimal, Precision: 38, Scale: argType.Scale ?? 0),
                _ => argType,
            };
        }

        if (agg.AggregateName.Equals("AVG", StringComparison.OrdinalIgnoreCase))
        {
            return argType.Category switch
            {
                SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int => new SqlType(SqlTypeCategory.Int),
                SqlTypeCategory.BigInt => new SqlType(SqlTypeCategory.BigInt),
                SqlTypeCategory.SmallMoney or SqlTypeCategory.Money => new SqlType(SqlTypeCategory.Money),
                SqlTypeCategory.Real or SqlTypeCategory.Float => new SqlType(SqlTypeCategory.Float),
                SqlTypeCategory.Decimal => new SqlType(SqlTypeCategory.Decimal, Precision: 38, Scale: Math.Max(6, argType.Scale ?? 0)),
                _ => argType,
            };
        }

        return argType;
    }

    private static SqlType? InferIntrinsicType(ScaIntrinsic fn, ColRefTable colRefs, DatabaseCatalog? catalog)
    {
        if (fn.ExplicitReturnType is not null)
        {
            return fn.ExplicitReturnType;
        }

        var name = fn.FunctionName;
        if (name.Equals("CONTAINS", StringComparison.OrdinalIgnoreCase)
            || name.Equals("FREETEXT", StringComparison.OrdinalIgnoreCase))
        {
            return new SqlType(SqlTypeCategory.Bit);
        }
        if (name.Equals("ISNULL", StringComparison.OrdinalIgnoreCase) && fn.Arguments.Count >= 2)
        {
            if (fn.Arguments[0] is ScaConst { IsNull: true })
            {
                return fn.Arguments[1] is ScaConst { IsNull: true }
                    ? new SqlType(SqlTypeCategory.Int)
                    : InferType(fn.Arguments[1], colRefs, catalog);
            }

            return InferType(fn.Arguments[0], colRefs, catalog)
                ?? InferType(fn.Arguments[1], colRefs, catalog)
                ?? new SqlType(SqlTypeCategory.Int);
        }

        if (name.Equals("COALESCE", StringComparison.OrdinalIgnoreCase))
        {
            var branches = fn.Arguments
                .Where(a => a is not ScaConst { IsNull: true })
                .Select(a => InferType(a, colRefs, catalog));
            return ExpressionTypeInferencer.MergeBranchTypes(branches);
        }

        if (name.Equals("IIF", StringComparison.OrdinalIgnoreCase) && fn.Arguments.Count >= 3)
        {
            var branches = new[] { fn.Arguments[1], fn.Arguments[2] }
                .Where(a => a is not ScaConst { IsNull: true })
                .Select(a => InferType(a, colRefs, catalog));
            return ExpressionTypeInferencer.MergeBranchTypes(branches);
        }

        if (name.Equals("NULLIF", StringComparison.OrdinalIgnoreCase) && fn.Arguments.Count >= 1)
        {
            return InferType(fn.Arguments[0], colRefs, catalog);
        }

        if (DerivedResultFunctionTypes.IsBoundedComparison(name) && fn.Arguments.Count > 0)
        {
            var branches = fn.Arguments
                .Where(a => a is not ScaConst { IsNull: true })
                .Select(a => InferType(a, colRefs, catalog));
            return DerivedResultFunctionTypes.BoundComparisonResult(ExpressionTypeInferencer.MergeBranchTypes(branches));
        }

        if (DerivedResultFunctionTypes.IsChoice(name) && fn.Arguments.Count > 1)
        {
            var branches = fn.Arguments.Skip(1)
                .Where(a => a is not ScaConst { IsNull: true })
                .Select(a => InferType(a, colRefs, catalog));
            return ExpressionTypeInferencer.MergeBranchTypes(branches);
        }

        if (name.Equals("CONCAT", StringComparison.OrdinalIgnoreCase) && fn.Arguments.Count >= 2)
        {
            var parts = fn.Arguments
                .Select(a => a is ScaConst { IsNull: true }
                    ? new SqlType(SqlTypeCategory.VarChar, Length: 0)
                    : InferType(a, colRefs, catalog))
                .ToList();
            return DerivedResultFunctionTypes.ResolveConcat(parts, rawSeparator: null);
        }

        if (name.Equals("CONCAT_WS", StringComparison.OrdinalIgnoreCase) && fn.Arguments.Count >= 3)
        {
            var sep = fn.Arguments[0] is ScaConst { IsNull: true }
                ? new SqlType(SqlTypeCategory.VarChar, Length: 0)
                : InferType(fn.Arguments[0], colRefs, catalog);
            var parts = fn.Arguments.Skip(1)
                .Select(a => a is ScaConst { IsNull: true }
                    ? new SqlType(SqlTypeCategory.VarChar, Length: 0)
                    : InferType(a, colRefs, catalog))
                .ToList();
            return DerivedResultFunctionTypes.ResolveConcat(parts, sep);
        }

        if (BuiltinFunctionTypeResolver.TryGetMaxWidenedArgumentIndex(name) is { } maxWidenedIndex)
        {
            return fn.Arguments.Count > maxWidenedIndex
                ? BuiltinFunctionTypeResolver.ResolveMaxWidenedReturnType(InferType(fn.Arguments[maxWidenedIndex], colRefs, catalog))
                : null;
        }

        if (BuiltinFunctionTypeResolver.TryGetArgumentTypeIndex(name, fn.Arguments.Count) is { } argumentIndex && fn.Arguments.Count > argumentIndex)
        {
            var argumentType = InferType(fn.Arguments[argumentIndex], colRefs, catalog);
            var adjusted = DerivedResultFunctionTypes.AdjustCaseMapping(
                name,
                BuiltinFunctionTypeResolver.AdjustArgumentTypeFunctionResult(name, argumentType));
            var lengthIndex = name.ToUpperInvariant() switch
            {
                "LEFT" or "RIGHT" => 1,
                "SUBSTRING" => 2,
                _ => -1,
            };
            int? reqLen = null;
            var isConstLen = false;
            if (lengthIndex >= 0 && fn.Arguments.Count > lengthIndex && fn.Arguments[lengthIndex] is ScaConst c)
            {
                isConstLen = true;
                if (!c.IsNull && c.Value is int or short or byte or long)
                {
                    var v = Convert.ToInt64(c.Value, System.Globalization.CultureInfo.InvariantCulture);
                    if (v is >= 0 and <= int.MaxValue)
                    {
                        reqLen = (int)v;
                    }
                }
            }

            var narrowed = DerivedResultFunctionTypes.NarrowToLiteralLength(name, reqLen, isConstLen, argumentType, adjusted);
            if (string.Equals(name, "STUFF", StringComparison.OrdinalIgnoreCase) && fn.Arguments.Count >= 4)
            {
                static (int? Value, bool IsConst) ExtractConstInt(ScalarOp arg)
                {
                    if (arg is not ScaConst sc)
                    {
                        return (null, false);
                    }

                    if (!sc.IsNull && sc.Value is int or short or byte or long)
                    {
                        var v = Convert.ToInt64(sc.Value, System.Globalization.CultureInfo.InvariantCulture);
                        if (v is >= int.MinValue and <= int.MaxValue)
                        {
                            return ((int)v, true);
                        }
                    }

                    return (null, true);
                }

                var (startVal, isConstStart) = ExtractConstInt(fn.Arguments[1]);
                var (lenVal, isConstStuffLen) = ExtractConstInt(fn.Arguments[2]);
                var arg3Type = InferType(fn.Arguments[3], colRefs, catalog);
                return DerivedResultFunctionTypes.ResolveStuffLength(name, new StuffRange(startVal, lenVal, isConstStart, isConstStuffLen), argumentType, arg3Type, narrowed);
            }

            return narrowed;
        }

        if (ArgumentShapedFunctionTypes.IsArgumentShaped(name) && fn.Arguments.Count > 0)
        {
            return ArgumentShapedFunctionTypes.Resolve(name, InferType(fn.Arguments[0], colRefs, catalog));
        }

        var fixedType = BuiltinFunctionTypeResolver.ResolveFixedReturnType(name);
        if (fixedType is not null)
        {
            return fixedType;
        }

        if (catalog is not null && catalog.TryGetScalarFunctionReturnType(name, out var udfType))
        {
            return udfType;
        }

        return null;
    }

    private static IEnumerable<ScalarOp> FlattenConjuncts(ScalarOp pred) =>
        ScalarOp.FlattenConjuncts(pred);
}
