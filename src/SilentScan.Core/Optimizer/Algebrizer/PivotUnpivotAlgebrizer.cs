using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Algebrizer;

internal static class PivotUnpivotAlgebrizer
{
    public static RelOp BindPivot(
        PivotedTableReference pivot,
        SqlAlgebrizer.AlgebrizerContext ctx,
        SqlAlgebrizer.BindScope outerScope,
        out SqlAlgebrizer.BindScope localScope)
    {
        var inputOp = SqlAlgebrizer.BindTableReference(pivot.TableReference, ctx, outerScope, out var inputScope);
        var alias = pivot.Alias?.Value ?? $"pivot_{ctx.ColRefs.Count}";
        localScope = new SqlAlgebrizer.BindScope(outerScope.Parent);

        ColRefId? pivotColRef = null;
        if (pivot.PivotColumn is not null && inputScope.TryResolve(pivot.PivotColumn, out var resolvedPivot))
        {
            pivotColRef = resolvedPivot;
        }

        var valueColRefs = new HashSet<ColRefId>();
        SqlType? primaryValueType = null;
        foreach (var vc in pivot.ValueColumns)
        {
            if (inputScope.TryResolve(vc, out var valRef))
            {
                valueColRefs.Add(valRef);
                primaryValueType ??= ctx.ColRefs.Get(valRef).Type;
            }
        }

        var groupByCols = new List<ColRefId>();
        var outputCols = new List<ColRefId>();

        foreach (var (colName, colRef) in inputScope.AllAliasColumns())
        {
            if ((pivotColRef.HasValue && colRef == pivotColRef.Value) || valueColRefs.Contains(colRef))
            {
                continue;
            }

            groupByCols.Add(colRef);
            outputCols.Add(colRef);
            localScope.AddColumn(alias, colName, colRef);
        }

        var aggName = pivot.AggregateFunctionIdentifier?.Identifiers.LastOrDefault()?.Value ?? "SUM";
        var aggType = InferPivotAggType(aggName, primaryValueType);

        foreach (var inCol in pivot.InColumns)
        {
            var outCol = ctx.ColRefs.AllocateComputed(inCol.Value, aggType, isNullable: true);
            outputCols.Add(outCol);
            localScope.AddColumn(alias, inCol.Value, outCol);
        }

        return new RelGroupBy(
            inputOp,
            EquatableList.From(groupByCols),
            EquatableList.From(outputCols),
            HasAggregateExpressions: true);
    }

    public static RelOp BindUnpivot(
        UnpivotedTableReference unpivot,
        SqlAlgebrizer.AlgebrizerContext ctx,
        SqlAlgebrizer.BindScope outerScope,
        out SqlAlgebrizer.BindScope localScope)
    {
        var inputOp = SqlAlgebrizer.BindTableReference(unpivot.TableReference, ctx, outerScope, out var inputScope);
        var alias = unpivot.Alias?.Value ?? $"unpivot_{ctx.ColRefs.Count}";
        localScope = new SqlAlgebrizer.BindScope(outerScope.Parent);

        var unpivotedRefs = new HashSet<ColRefId>();
        SqlType? valueType = null;
        foreach (var inCol in unpivot.InColumns)
        {
            if (inputScope.TryResolve(inCol, out var resolved))
            {
                unpivotedRefs.Add(resolved);
                valueType ??= ctx.ColRefs.Get(resolved).Type;
            }
        }

        foreach (var (colName, colRef) in inputScope.AllAliasColumns())
        {
            if (unpivotedRefs.Contains(colRef))
            {
                continue;
            }

            localScope.AddColumn(alias, colName, colRef);
        }

        var pivotColName = unpivot.PivotColumn?.Value ?? "PivotCol";
        var valColName = unpivot.ValueColumn?.Value ?? "ValueCol";

        var pivotColRef = ctx.ColRefs.AllocateComputed(
            pivotColName,
            new SqlType(SqlTypeCategory.NVarChar, Length: 128),
            isNullable: false);
        var valColRef = ctx.ColRefs.AllocateComputed(
            valColName,
            valueType,
            isNullable: true);

        localScope.AddColumn(alias, pivotColName, pivotColRef);
        localScope.AddColumn(alias, valColName, valColRef);

        var constRowCount = Math.Max(1, unpivot.InColumns.Count);
        var constTable = new RelConstTableGet(constRowCount, EquatableList.Of(pivotColRef, valColRef));
        var apply = new RelJoin(
            inputOp,
            constTable,
            JoinKind.Inner,
            EquatableList<JoinColPredicate>.Empty,
            IsApply: true);

        return new RelSelect(apply, new ScaIsNull(new ScaColRef(valColRef), IsNotNull: true));
    }

    private static SqlType? InferPivotAggType(string aggName, SqlType? valueType)
    {
        if (aggName.Equals("COUNT", StringComparison.OrdinalIgnoreCase))
        {
            return new SqlType(SqlTypeCategory.Int);
        }

        if (aggName.Equals("COUNT_BIG", StringComparison.OrdinalIgnoreCase))
        {
            return new SqlType(SqlTypeCategory.BigInt);
        }

        if (aggName.Equals("SUM", StringComparison.OrdinalIgnoreCase) && valueType is not null)
        {
            return valueType.Category switch
            {
                SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int => new SqlType(SqlTypeCategory.Int),
                SqlTypeCategory.Decimal => new SqlType(SqlTypeCategory.Decimal, Precision: 38, Scale: valueType.Scale ?? 0),
                _ => valueType,
            };
        }

        return valueType;
    }
}
