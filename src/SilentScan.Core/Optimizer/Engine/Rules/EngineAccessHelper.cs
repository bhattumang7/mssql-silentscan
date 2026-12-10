using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Ir;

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

    public static bool IndexCovers(CatalogTable table, CatalogIndex index, IReadOnlyList<ColRefId> requiredCols, ColRefTable colRefs)
    {
        if (requiredCols.Count == 0 || index.IsClustered)
        {
            return true;
        }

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
        IReadOnlyList<ColumnBinding> bindings)
    {
        var conjuncts = FlattenConjuncts(predicate);
        var seekList = new List<ScalarOp>();
        var residualList = new List<ScalarOp>();
        var eqBound = ColRefSet.Empty;
        var used = new HashSet<int>();

        var colMap = new Dictionary<string, ColRefId>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in bindings)
        {
            colMap[b.ColumnName] = b.ColRef;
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

                if (IsEqualityOrInOnCol(conjuncts[i], keyColRef, out var isSingleEq))
                {
                    seekList.Add(conjuncts[i]);
                    used.Add(i);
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

                    if (IsRangeOnCol(conjuncts[i], keyColRef))
                    {
                        seekList.Add(conjuncts[i]);
                        used.Add(i);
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

    private static bool IsEqualityOrInOnCol(ScalarOp pred, ColRefId colRef, out bool isSingleEquality)
    {
        switch (pred)
        {
            case ScaComp { Operator: ComparisonOperator.Equal, Left: ScaColRef l, Right: ScaConst } when l.ColRef == colRef:
            case ScaComp { Operator: ComparisonOperator.Equal, Left: ScaConst, Right: ScaColRef r } when r.ColRef == colRef:
                isSingleEquality = true;
                return true;
            case ScaInList { IsNot: false, Column: ScaColRef inCol, Values.Count: >= 1 } inList when inCol.ColRef == colRef:
                isSingleEquality = inList.Values.Count == 1;
                return true;
            default:
                isSingleEquality = false;
                return false;
        }
    }

    private static bool IsRangeOnCol(ScalarOp pred, ColRefId colRef) =>
        pred switch
        {
            ScaComp { Operator: not ComparisonOperator.NotEqual, Left: ScaColRef l, Right: ScaConst } when l.ColRef == colRef => true,
            ScaComp { Operator: not ComparisonOperator.NotEqual, Left: ScaConst, Right: ScaColRef r } when r.ColRef == colRef => true,
            ScaBetween { IsNot: false, Column: ScaColRef b, Low: ScaConst, High: ScaConst } when b.ColRef == colRef => true,
            ScaIsNull { IsNotNull: true, Child: ScaColRef n } when n.ColRef == colRef => true,
            ScaLike { IsNot: false, Column: ScaColRef lk, Pattern: ScaConst { Value: string pat } }
                when lk.ColRef == colRef && !string.IsNullOrEmpty(pat) && pat.IndexOfAny(['%', '_', '[']) != 0 => true,
            _ => false,
        };

    private static List<ScalarOp> FlattenConjuncts(ScalarOp pred)
    {
        var list = new List<ScalarOp>();
        Collect(pred, list);
        return list;
    }

    private static void Collect(ScalarOp pred, List<ScalarOp> list)
    {
        if (pred is ScaLogical { Operator: LogicalBoolOp.And } andOp)
        {
            foreach (var c in andOp.Children)
            {
                Collect(c, list);
            }

            return;
        }

        list.Add(pred);
    }

    private static ScalarOp? CombineConjuncts(List<ScalarOp> list) => list.Count switch
    {
        0 => null,
        1 => list[0],
        _ => new ScaLogical(LogicalBoolOp.And, EquatableList.From(list)),
    };
}
