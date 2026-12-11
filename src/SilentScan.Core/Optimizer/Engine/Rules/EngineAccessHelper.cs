using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Rules;

internal static class EngineAccessHelper
{
    public static bool IsBTreeIndex(CatalogIndex index) =>
        !index.IsDisabled && !index.IsColumnstore && !index.IsXmlIndex && !index.IsSpatialIndex
        && !index.IsJsonIndex && !index.IsVectorIndex && !index.IsHash;

    public static bool IsIndexAllowedByHints(CatalogIndex index, LogGetTableHints? hints)
    {
        if (hints?.ForcedIndexes is not { Count: > 0 } forced)
        {
            return true;
        }

        return index.Name is not null && forced.Any(f => string.Equals(f, index.Name, StringComparison.OrdinalIgnoreCase));
    }

    public static double EstimateTablePages(CatalogTable table, double rows) =>
        table.DataPageCount is > 0
            ? table.DataPageCount.Value
            : Math.Max(1.0, Math.Ceiling(rows / 100.0));

    public static double EstimateIndexPages(CatalogTable table, CatalogIndex index, double tablePages) =>
        index.PageCount is > 0
            ? index.PageCount.Value
            : index.IsClustered
                ? tablePages
                : Math.Max(1.0, Math.Ceiling(tablePages * 0.25));

    public static EquatableList<ColRefSortKey> GetIndexOrder(CatalogIndex index, IReadOnlyList<ColumnBinding> bindings)
    {
        var keys = new List<ColRefSortKey>(index.KeyColumns.Count);
        for (var i = 0; i < index.KeyColumns.Count; i++)
        {
            var colName = index.KeyColumns[i];
            var found = false;
            ColRefId colRef = default;
            foreach (var b in bindings)
            {
                if (string.Equals(b.ColumnName, colName, StringComparison.OrdinalIgnoreCase))
                {
                    colRef = b.ColRef;
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                break;
            }

            var desc = i < index.KeyColumnIsDescending.Count && index.KeyColumnIsDescending[i];
            keys.Add(new ColRefSortKey(colRef, desc));
        }

        return EquatableList.From(keys);
    }

    public static HashSet<string> GetAvailableColumns(CatalogTable table, CatalogIndex index)
    {
        var available = new HashSet<string>(index.KeyColumns, StringComparer.OrdinalIgnoreCase);
        foreach (var inc in index.IncludedColumns)
        {
            available.Add(inc);
        }

        var clustered = table.Indexes.FirstOrDefault(i => i.IsClustered && !i.IsDisabled);
        if (clustered is not null)
        {
            foreach (var pkCol in clustered.KeyColumns)
            {
                available.Add(pkCol);
            }
        }

        return available;
    }

    public static bool IndexCovers(CatalogTable table, CatalogIndex index, IReadOnlyList<ColRefId> requiredCols, ColRefTable colRefs)
    {
        if (requiredCols.Count == 0 || index.IsClustered)
        {
            return true;
        }

        var available = GetAvailableColumns(table, index);
        foreach (var colId in requiredCols)
        {
            var name = colRefs.Get(colId).BaseColumnName;
            if (name is not null && !available.Contains(name))
            {
                return false;
            }
        }

        return true;
    }

    public static (ScalarOp? SeekPred, ScalarOp? ResidualPred, ColRefSet EqualityBound) SplitSargablePredicate(
        CatalogIndex index,
        ScalarOp predicate,
        IReadOnlyList<ColumnBinding> bindings,
        ColRefTable? colRefs = null,
        int? compatibilityLevel = null)
    {
        var conjuncts = FlattenConjuncts(predicate);
        var seekList = new List<ScalarOp>();
        var residualList = new List<ScalarOp>();
        var eqBound = ColRefSet.Empty;
        var used = new HashSet<int>();

        var colMap = new Dictionary<string, ColRefId>(StringComparer.OrdinalIgnoreCase);
        var tableCols = ColRefSet.Empty;
        foreach (var b in bindings)
        {
            colMap[b.ColumnName] = b.ColRef;
            tableCols = tableCols.Add(b.ColRef);
        }

        for (var keyPos = 0; keyPos < index.KeyColumns.Count; keyPos++)
        {
            var keyColName = index.KeyColumns[keyPos];
            if (!colMap.TryGetValue(keyColName, out var keyColRef))
            {
                break;
            }

            var matchedEqOrIn = false;
            var matchedRange = false;

            for (var i = 0; i < conjuncts.Count; i++)
            {
                if (used.Contains(i))
                {
                    continue;
                }

                if (IsEqualityOrInOnCol(conjuncts[i], keyColRef, tableCols, colRefs, compatibilityLevel, out var isSingleEq, out var needsResidual))
                {
                    seekList.Add(conjuncts[i]);
                    if (!needsResidual)
                    {
                        used.Add(i);
                    }

                    if (isSingleEq)
                    {
                        eqBound = eqBound.Add(keyColRef);
                    }

                    matchedEqOrIn = true;
                }
            }

            if (!matchedEqOrIn)
            {
                for (var i = 0; i < conjuncts.Count; i++)
                {
                    if (used.Contains(i))
                    {
                        continue;
                    }

                    if (IsRangeOnCol(conjuncts[i], keyColRef, tableCols, colRefs, compatibilityLevel, out var needsResidual))
                    {
                        seekList.Add(conjuncts[i]);
                        if (!needsResidual)
                        {
                            used.Add(i);
                        }

                        matchedRange = true;
                    }
                }
            }

            if (!matchedEqOrIn && !matchedRange)
            {
                break;
            }

            if (matchedRange && !matchedEqOrIn)
            {
                break;
            }
        }

        for (var i = 0; i < conjuncts.Count; i++)
        {
            if (!used.Contains(i))
            {
                residualList.Add(conjuncts[i]);
            }
        }

        return (CombineConjuncts(seekList), CombineConjuncts(residualList), eqBound);
    }

    private static bool IsEqualityOrInOnCol(
        ScalarOp pred,
        ColRefId colRef,
        ColRefSet tableCols,
        ColRefTable? colRefs,
        int? compatibilityLevel,
        out bool isSingleEquality,
        out bool needsResidual)
    {
        needsResidual = false;
        switch (pred)
        {
            case ScaIsNull { IsNotNull: false } isNull when UnwrapColRef(isNull.Child, colRef, colRefs, out _):
                isSingleEquality = true;
                return true;

            case ScaComp { Operator: ComparisonOperator.Equal } cmp:
                if (IsSargableComparisonSides(cmp.Left, cmp.Right, colRef, tableCols, colRefs, compatibilityLevel, out needsResidual)
                    || IsSargableComparisonSides(cmp.Right, cmp.Left, colRef, tableCols, colRefs, compatibilityLevel, out needsResidual))
                {
                    isSingleEquality = !needsResidual;
                    return true;
                }

                break;

            case ScaInList { IsNot: false, Values.Count: >= 1 } inList
                when UnwrapSeekColumn(inList.Column, colRef, colRefs, null, compatibilityLevel, out needsResidual)
                && inList.Values.All(v => IsExternalValue(v, tableCols)):
                isSingleEquality = inList.Values.Count == 1 && !needsResidual;
                return true;

            case ScaLogical { Operator: LogicalBoolOp.Or, Children.Count: >= 2 } orPred:
            {
                var allEqOnSameCol = true;
                var anyResidual = false;
                foreach (var arm in orPred.Children)
                {
                    if (!IsEqualityOrInOnCol(arm, colRef, tableCols, colRefs, compatibilityLevel, out _, out var armResidual))
                    {
                        allEqOnSameCol = false;
                        break;
                    }

                    anyResidual |= armResidual;
                }

                if (allEqOnSameCol)
                {
                    isSingleEquality = false;
                    needsResidual = anyResidual;
                    return true;
                }

                break;
            }
        }

        isSingleEquality = false;
        return false;
    }

    private static bool IsRangeOnCol(
        ScalarOp pred,
        ColRefId colRef,
        ColRefSet tableCols,
        ColRefTable? colRefs,
        int? compatibilityLevel,
        out bool needsResidual)
    {
        needsResidual = false;
        switch (pred)
        {
            case ScaComp { Operator: not ComparisonOperator.NotEqual } cmp:
                return IsSargableComparisonSides(cmp.Left, cmp.Right, colRef, tableCols, colRefs, compatibilityLevel, out needsResidual)
                    || IsSargableComparisonSides(cmp.Right, cmp.Left, colRef, tableCols, colRefs, compatibilityLevel, out needsResidual);

            case ScaBetween { IsNot: false } btw
                when UnwrapSeekColumn(btw.Column, colRef, colRefs, null, compatibilityLevel, out needsResidual)
                && IsExternalValue(btw.Low, tableCols)
                && IsExternalValue(btw.High, tableCols):
                return true;

            case ScaIsNull { IsNotNull: true } isNotNull when UnwrapColRef(isNotNull.Child, colRef, colRefs, out _):
                return true;

            case ScaLike { IsNot: false } lk
                when UnwrapSeekColumn(lk.Column, colRef, colRefs, null, compatibilityLevel, out _)
                && IsSeekableLikePattern(lk.Pattern, colRefs?.Get(colRef).Type):
                needsResidual = true;
                return true;

            default:
                return false;
        }
    }

    private static bool IsSargableComparisonSides(
        ScalarOp colSide,
        ScalarOp otherSide,
        ColRefId colRef,
        ColRefSet tableCols,
        ColRefTable? colRefs,
        int? compatibilityLevel,
        out bool needsResidual)
    {
        needsResidual = false;
        if (!IsExternalValue(otherSide, tableCols))
        {
            return false;
        }

        var otherType = colRefs is not null ? ScalarTypeBinder.InferType(otherSide, colRefs) : null;
        return UnwrapSeekColumn(colSide, colRef, colRefs, otherType, compatibilityLevel, out needsResidual);
    }

    private static bool UnwrapSeekColumn(
        ScalarOp expr,
        ColRefId targetCol,
        ColRefTable? colRefs,
        SqlType? otherType,
        int? compatibilityLevel,
        out bool needsResidual)
    {
        needsResidual = false;
        if (expr is ScaColRef c)
        {
            if (c.ColRef != targetCol)
            {
                return false;
            }

            if (colRefs is not null && otherType is not null)
            {
                var colType = colRefs.Get(targetCol).Type;
                if (colType is not null && colType.Category != otherType.Category)
                {
                    var dominantCollation = colType.IsStringFamily && otherType.IsStringFamily
                        ? TypeInference.ExpressionTypeInferencer.DominantCollation(colType.Collation, otherType.Collation)
                        : colType.Collation;
                    var outcome = ConversionModel.Compare(colType, otherType, dominantCollation, compatibilityLevel);
                    if (outcome is { ColumnConverted: true, Decision.KeepsSeek: false })
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        if (expr is ScaCollate coll)
        {
            var collateNeedsResidual = false;
            if (colRefs is not null)
            {
                var colType = colRefs.Get(targetCol).Type;
                if (colType?.Collation is not null)
                {
                    var applied = new Collation(coll.CollationName, CollationSource.ExplicitCollateClause);
                    var outcome = ConversionModel.Compare(colType, otherType ?? colType, applied, compatibilityLevel);
                    if (outcome is { ImplicitConversionFails: true } or { Decision.KeepsSeek: false })
                    {
                        return false;
                    }

                    if (outcome is { Decision.Seek: ConvertSeek.Dynamic })
                    {
                        collateNeedsResidual = true;
                    }
                }
            }

            var unwrapped = UnwrapSeekColumn(coll.Child, targetCol, colRefs, otherType, compatibilityLevel, out var innerResidual);
            needsResidual = collateNeedsResidual || innerResidual;
            return unwrapped;
        }

        if (expr is ScaConvert cv && cv.Child is ScaColRef innerCol && innerCol.ColRef == targetCol)
        {
            if (colRefs is not null)
            {
                var colType = colRefs.Get(targetCol).Type;
                if (colType is not null)
                {
                    if (cv.TargetType.Category == SqlTypeCategory.Date
                        && colType.Category is SqlTypeCategory.DateTime or SqlTypeCategory.DateTime2 or SqlTypeCategory.SmallDateTime)
                    {
                        needsResidual = true;
                        return true;
                    }

                    var compareTarget = otherType ?? cv.TargetType;
                    var outcome = ConversionModel.Compare(colType, compareTarget, colType.Collation, compatibilityLevel);
                    return outcome is not { ColumnConverted: true, Decision.KeepsSeek: false };
                }
            }

            return cv.IsImplicit;
        }

        return false;
    }

    private static bool UnwrapColRef(ScalarOp expr, ColRefId targetCol, ColRefTable? colRefs, out bool hadCollate)
    {
        hadCollate = false;
        while (expr is ScaCollate coll)
        {
            hadCollate = true;
            expr = coll.Child;
        }

        return expr is ScaColRef c && c.ColRef == targetCol;
    }

    private static bool IsExternalValue(ScalarOp expr, ColRefSet tableCols) =>
        expr is not ScaUnsupported && !expr.UsedColRefs().Overlaps(tableCols);

    private static bool IsSeekableLikePattern(ScalarOp pattern, SqlType? columnType) =>
        pattern is ScaConst { Value: string pat }
        && LikePrefixExtraction.Extract(pat, complete: true, escape: null, LikePrefixExtraction.RegularityOf(columnType)) == LikeRangeOutcome.Range;

    private static List<ScalarOp> FlattenConjuncts(ScalarOp pred)
    {
        var list = new List<ScalarOp>();
        ScalarOp.CollectConjuncts(pred, list);
        return list;
    }

    private static ScalarOp? CombineConjuncts(List<ScalarOp> list) => list.Count switch
    {
        0 => null,
        1 => list[0],
        _ => new ScaLogical(LogicalBoolOp.And, EquatableList.From(list)),
    };
}
