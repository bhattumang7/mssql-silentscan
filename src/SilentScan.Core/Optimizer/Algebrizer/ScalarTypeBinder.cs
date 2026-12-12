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
                        if (colOutcome is { ColumnConverted: true })
                        {
                            promotedColType ??= valType;
                        }
                        else
                        {
                            var rev = ConversionModel.Compare(valType, colType, collation, compatibilityLevel);
                            if (rev is { ColumnConverted: true })
                            {
                                convertedVal = new ScaConvert(convertedVal, colType, IsImplicit: true);
                            }
                        }
                    }

                    newVals.Add(convertedVal);
                }

                if (promotedColType is not null)
                {
                    col = new ScaConvert(col, promotedColType, IsImplicit: true);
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

        foreach (var leaf in FlattenConjuncts(predicate))
        {
            if (LeafHasPlanAffectingImplicitConvert(leaf, colRef, colType, colRefs, compatibilityLevel, catalog))
            {
                return true;
            }
        }

        return false;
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

    private static Collation? ComparisonCollation(SqlType left, SqlType right) =>
        left.Collation is not null && right.Collation is not null
            ? TypeInference.ExpressionTypeInferencer.DominantCollation(left.Collation, right.Collation)
            : left.Collation;

    private static bool TypesNeedComparisonConversion(SqlType left, SqlType right) =>
        left.Category != right.Category
        || (left.IsStringFamily && right.IsStringFamily
            && left.Collation is not null && right.Collation is not null
            && !left.Collation.Equals(right.Collation));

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

        if ((ar.Operator.Equals("Add", StringComparison.OrdinalIgnoreCase)
            || ar.Operator.Equals("+", StringComparison.OrdinalIgnoreCase))
            && lt.IsStringFamily && rt.IsStringFamily)
        {
            return MergeStringTypes(lt, rt, isConcat: true);
        }

        if (ar.Operator.Equals("Concat", StringComparison.OrdinalIgnoreCase)
            || ar.Operator.Equals("||", StringComparison.OrdinalIgnoreCase))
        {
            return MergeStringTypes(lt, rt, isConcat: true);
        }

        if (lt.Category == SqlTypeCategory.Decimal && rt.Category == SqlTypeCategory.Decimal)
        {
            return InferDecimalArithmetic(ar.Operator, lt, rt);
        }

        return MergeTypes(lt, rt);
    }

    private static SqlType InferDecimalArithmetic(string op, SqlType left, SqlType right)
    {
        var binaryOp = op.ToUpperInvariant() switch
        {
            "MULTIPLY" or "*" => Microsoft.SqlServer.TransactSql.ScriptDom.BinaryExpressionType.Multiply,
            "DIVIDE" or "/" => Microsoft.SqlServer.TransactSql.ScriptDom.BinaryExpressionType.Divide,
            "MODULO" or "%" => Microsoft.SqlServer.TransactSql.ScriptDom.BinaryExpressionType.Modulo,
            "SUBTRACT" or "-" => Microsoft.SqlServer.TransactSql.ScriptDom.BinaryExpressionType.Subtract,
            _ => Microsoft.SqlServer.TransactSql.ScriptDom.BinaryExpressionType.Add,
        };

        return ExpressionTypeInferencer.CombineDecimalFacets(
            binaryOp,
            left.Precision ?? SqlType.DefaultDecimalPrecision,
            left.Scale ?? 0,
            right.Precision ?? SqlType.DefaultDecimalPrecision,
            right.Scale ?? 0);
    }

    private static SqlType? InferCaseType(ScaCase cs, ColRefTable colRefs, DatabaseCatalog? catalog)
    {
        SqlType? best = cs.Else is not null ? InferType(cs.Else, colRefs, catalog) : null;
        foreach (var branch in cs.Branches)
        {
            var bt = InferType(branch.Then, colRefs, catalog);
            best = MergeTypes(best, bt);
        }

        return best;
    }

    private static SqlType? InferAggregateType(ScaAggFunc agg, ColRefTable colRefs, DatabaseCatalog? catalog)
    {
        if (agg.AggregateName.Equals("COUNT", StringComparison.OrdinalIgnoreCase))
        {
            return new SqlType(SqlTypeCategory.Int);
        }

        if (agg.AggregateName.Equals("COUNT_BIG", StringComparison.OrdinalIgnoreCase))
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
        var name = fn.FunctionName;
        if (name.Equals("ISNULL", StringComparison.OrdinalIgnoreCase) && fn.Arguments.Count >= 2)
        {
            var first = InferType(fn.Arguments[0], colRefs, catalog);
            if (first is not null)
            {
                return first;
            }

            return InferType(fn.Arguments[1], colRefs, catalog) ?? new SqlType(SqlTypeCategory.Int);
        }

        if (name.Equals("COALESCE", StringComparison.OrdinalIgnoreCase))
        {
            SqlType? merged = null;
            foreach (var arg in fn.Arguments)
            {
                merged = MergeTypes(merged, InferType(arg, colRefs, catalog));
            }

            return merged;
        }

        if (name.Equals("IIF", StringComparison.OrdinalIgnoreCase) && fn.Arguments.Count >= 3)
        {
            return MergeTypes(
                InferType(fn.Arguments[1], colRefs, catalog),
                InferType(fn.Arguments[2], colRefs, catalog));
        }

        if (name.Equals("NULLIF", StringComparison.OrdinalIgnoreCase) && fn.Arguments.Count >= 1)
        {
            return InferType(fn.Arguments[0], colRefs, catalog);
        }

        if ((name.Equals("CONCAT", StringComparison.OrdinalIgnoreCase)
            || name.Equals("CONCAT_WS", StringComparison.OrdinalIgnoreCase))
            && fn.Arguments.Count >= 1)
        {
            SqlType? acc = null;
            foreach (var arg in fn.Arguments)
            {
                var t = InferType(arg, colRefs, catalog);
                if (t is not null)
                {
                    acc = acc is null ? t : MergeStringTypes(acc, t, isConcat: true);
                }
            }

            return acc ?? new SqlType(SqlTypeCategory.VarChar, Length: 4000);
        }

        if (name.Equals("LEN", StringComparison.OrdinalIgnoreCase)
            || name.Equals("DATALENGTH", StringComparison.OrdinalIgnoreCase)
            || name.Equals("CHARINDEX", StringComparison.OrdinalIgnoreCase))
        {
            var arg0 = fn.Arguments.Count >= 1 ? InferType(fn.Arguments[0], colRefs, catalog) : null;
            return arg0 is { IsMax: true }
                ? new SqlType(SqlTypeCategory.BigInt)
                : new SqlType(SqlTypeCategory.Int);
        }

        if (name.Equals("LEFT", StringComparison.OrdinalIgnoreCase)
            || name.Equals("RIGHT", StringComparison.OrdinalIgnoreCase)
            || name.Equals("SUBSTRING", StringComparison.OrdinalIgnoreCase)
            || name.Equals("UPPER", StringComparison.OrdinalIgnoreCase)
            || name.Equals("LOWER", StringComparison.OrdinalIgnoreCase)
            || name.Equals("LTRIM", StringComparison.OrdinalIgnoreCase)
            || name.Equals("RTRIM", StringComparison.OrdinalIgnoreCase)
            || name.Equals("TRIM", StringComparison.OrdinalIgnoreCase))
        {
            return fn.Arguments.Count >= 1 ? InferType(fn.Arguments[0], colRefs, catalog) : null;
        }

        if (name.Equals("DATEADD", StringComparison.OrdinalIgnoreCase) && fn.Arguments.Count >= 3)
        {
            return InferType(fn.Arguments[2], colRefs, catalog);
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

    private static SqlType? MergeTypes(SqlType? a, SqlType? b)
    {
        if (a is null)
        {
            return b;
        }

        if (b is null)
        {
            return a;
        }

        if (a.IsStringFamily && b.IsStringFamily)
        {
            return MergeStringTypes(a, b, isConcat: false);
        }

        var rankA = ConversionModel.PrecedenceRank(a.Category);
        var rankB = ConversionModel.PrecedenceRank(b.Category);
        if (rankA != rankB)
        {
            return rankA > rankB ? a : b;
        }

        if (a.Category == SqlTypeCategory.Decimal && b.Category == SqlTypeCategory.Decimal)
        {
            var scale = Math.Max(a.Scale ?? 0, b.Scale ?? 0);
            var intDigits = Math.Max((a.Precision ?? 18) - (a.Scale ?? 0), (b.Precision ?? 18) - (b.Scale ?? 0));
            var precision = Math.Min(38, intDigits + scale);
            return new SqlType(SqlTypeCategory.Decimal, Precision: precision, Scale: scale);
        }

        return a;
    }

    private static SqlType MergeStringTypes(SqlType a, SqlType b, bool isConcat)
    {
        var isUnicode = a.IsUnicodeString || b.IsUnicodeString;
        var isVar = a.Category is not (SqlTypeCategory.Char or SqlTypeCategory.NChar)
            || b.Category is not (SqlTypeCategory.Char or SqlTypeCategory.NChar)
            || isConcat;
        var cat = (isUnicode, isVar) switch
        {
            (true, true) => SqlTypeCategory.NVarChar,
            (true, false) => SqlTypeCategory.NChar,
            (false, true) => SqlTypeCategory.VarChar,
            (false, false) => SqlTypeCategory.Char,
        };

        var isMax = a.IsMax || b.IsMax;
        int? len = null;
        if (!isMax)
        {
            var la = a.Length ?? (isUnicode ? 4000 : 8000);
            var lb = b.Length ?? (isUnicode ? 4000 : 8000);
            var combined = isConcat ? la + lb : Math.Max(la, lb);
            var cap = isUnicode ? 4000 : 8000;
            if (combined > cap)
            {
                isMax = true;
            }
            else
            {
                len = combined;
            }
        }

        var collation = ExpressionTypeInferencer.DominantCollation(a.Collation, b.Collation);
        return new SqlType(cat, Length: len, IsMax: isMax, Collation: collation);
    }

    private static IEnumerable<ScalarOp> FlattenConjuncts(ScalarOp pred) =>
        ScalarOp.FlattenConjuncts(pred);
}
