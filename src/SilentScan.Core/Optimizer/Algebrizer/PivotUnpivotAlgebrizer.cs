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

        var aggregates = new List<GroupByAggregate>();
        foreach (var inName in pivot.InColumns.Select(inCol => inCol.Value))
        {
            aggregates.Add(new GroupByAggregate(aggName.ToUpperInvariant(), null, false, aggType));
            var outCol = ctx.ColRefs.AllocateComputed(inName, aggType, isNullable: true);
            outputCols.Add(outCol);
            localScope.AddColumn(alias, inName, outCol);
        }

        var aggInputs = new List<ColRefId>();
        if (pivotColRef.HasValue)
        {
            aggInputs.Add(pivotColRef.Value);
        }

        aggInputs.AddRange(valueColRefs);

        return new RelGroupBy(
            inputOp,
            EquatableList.From(groupByCols),
            EquatableList.From(outputCols),
            HasAggregateExpressions: true,
            AggInputCols: aggInputs.Count > 0 ? EquatableList.From(aggInputs) : null,
            Aggregates: EquatableList.From(aggregates));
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

        var unpivotedList = new List<(string Name, ColRefId ColRef)>();
        var unpivotedRefs = new HashSet<ColRefId>();
        SqlType? valueType = null;
        foreach (var inCol in unpivot.InColumns)
        {
            if (inputScope.TryResolve(inCol, out var resolved))
            {
                unpivotedRefs.Add(resolved);
                var name = inCol.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value ?? string.Empty;
                unpivotedList.Add((name, resolved));
                var colType = ctx.ColRefs.Get(resolved).Type;
                if (valueType is null)
                {
                    valueType = colType;
                }
                else if (colType is not null)
                {
                    valueType = ExpressionTypeInferencer.MergeBranchTypes([valueType, colType]);
                }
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

        var pivotColType = new SqlType(SqlTypeCategory.NVarChar, Length: 128);
        var pivotColRef = ctx.ColRefs.AllocateComputed(pivotColName, pivotColType, isNullable: false);
        var valColRef = ctx.ColRefs.AllocateComputed(valColName, valueType, isNullable: true);

        localScope.AddColumn(alias, pivotColName, pivotColRef);
        localScope.AddColumn(alias, valColName, valColRef);

        var constRowCount = Math.Max(1, unpivot.InColumns.Count);
        RelOp rightBranch;
        if (unpivotedList.Count > 0)
        {
            var branches = new List<ScaCaseBranch>(unpivotedList.Count);
            foreach (var (name, colRef) in unpivotedList)
            {
                branches.Add(new ScaCaseBranch(
                    new ScaComp(ComparisonOperator.Equal, new ScaColRef(pivotColRef), new ScaConst(name, pivotColType, false)),
                    new ScaColRef(colRef)));
            }

            var valCase = new ScaCase(EquatableList.From(branches), Else: null);
            var constTable = new RelConstTableGet(constRowCount, EquatableList.Of(pivotColRef));
            var innerProj = new RelProject(
                constTable,
                EquatableList.Of(pivotColRef, valColRef),
                EquatableList.Of(new ProjectAssignment(valColRef, valCase)));
            rightBranch = new RelSelect(innerProj, new ScaIsNull(new ScaColRef(valColRef), IsNotNull: true));
        }
        else
        {
            var constTable = new RelConstTableGet(constRowCount, EquatableList.Of(pivotColRef, valColRef));
            rightBranch = new RelSelect(constTable, new ScaIsNull(new ScaColRef(valColRef), IsNotNull: true));
        }

        return new RelJoin(
            inputOp,
            rightBranch,
            JoinKind.Inner,
            EquatableList<JoinColPredicate>.Empty,
            IsApply: true);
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
