using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Algebrizer;

public static class MergeAndApplyAlgebrizer
{
    public static RelOp BindMerge(MergeStatement merge, DatabaseCatalog catalog, ColRefTable colRefs)
    {
        ArgumentNullException.ThrowIfNull(merge);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(colRefs);

        var spec = merge.MergeSpecification;
        if (spec?.Target is not NamedTableReference targetNamed)
        {
            return new RelUnmodeled("MERGE target is not a named table.");
        }

        var targetName = SchemaObjectNameHelper.Qualify(targetNamed.SchemaObject);
        var targetTable = catalog.Find(targetName) ?? catalog.Find(targetNamed.SchemaObject.BaseIdentifier.Value);
        if (targetTable is null)
        {
            return new RelUnmodeled($"Unresolved MERGE target '{targetName}'.");
        }

        var targetAlias = targetNamed.Alias?.Value ?? targetNamed.SchemaObject.BaseIdentifier.Value;
        var targetCols = new List<ColRefId>(targetTable.Columns.Count);
        var targetBindings = new List<ColumnBinding>(targetTable.Columns.Count);
        var targetColMap = new Dictionary<string, ColRefId>(StringComparer.OrdinalIgnoreCase);

        foreach (var col in targetTable.Columns)
        {
            var cid = colRefs.AllocateBaseColumn(targetTable, col, targetAlias);
            targetCols.Add(cid);
            targetBindings.Add(new ColumnBinding(col.Name, cid));
            targetColMap[col.Name] = cid;
        }

        var targetGet = new RelGet(
            targetTable,
            targetAlias,
            EquatableList.From(targetCols),
            EquatableList.From(targetBindings));

        RelOp sourceOp;
        if (spec.TableReference is NamedTableReference srcNamed)
        {
            var srcName = SchemaObjectNameHelper.Qualify(srcNamed.SchemaObject);
            var srcTable = catalog.Find(srcName) ?? catalog.Find(srcNamed.SchemaObject.BaseIdentifier.Value);
            if (srcTable is null)
            {
                return new RelUnmodeled($"Unresolved MERGE source '{srcName}'.");
            }

            var srcAlias = srcNamed.Alias?.Value ?? srcNamed.SchemaObject.BaseIdentifier.Value;
            var srcCols = new List<ColRefId>(srcTable.Columns.Count);
            var srcBindings = new List<ColumnBinding>(srcTable.Columns.Count);
            foreach (var col in srcTable.Columns)
            {
                var cid = colRefs.AllocateBaseColumn(srcTable, col, srcAlias);
                srcCols.Add(cid);
                srcBindings.Add(new ColumnBinding(col.Name, cid));
            }

            sourceOp = new RelGet(srcTable, srcAlias, EquatableList.From(srcCols), EquatableList.From(srcBindings));
        }
        else if (spec.TableReference is InlineDerivedTable inlineTbl)
        {
            sourceOp = new RelConstTableGet(inlineTbl.RowValues.Count, EquatableList<ColRefId>.Empty);
        }
        else
        {
            sourceOp = new RelConstTableGet(1, EquatableList<ColRefId>.Empty);
        }

        var hasNotMatchedByTarget = spec.ActionClauses.Any(a => a.Condition == MergeCondition.NotMatchedByTarget || a.Condition == MergeCondition.NotMatched);
        var hasNotMatchedBySource = spec.ActionClauses.Any(a => a.Condition == MergeCondition.NotMatchedBySource);
        var joinKind = (hasNotMatchedByTarget, hasNotMatchedBySource) switch
        {
            (true, true) => JoinKind.FullOuter,
            (true, false) => JoinKind.RightOuter,
            (false, true) => JoinKind.LeftOuter,
            _ => JoinKind.Inner,
        };

        return new RelJoin(targetGet, sourceOp, joinKind, EquatableList<JoinColPredicate>.Empty);
    }

    public static bool ContainsNonInlineableScalarUdf(ScalarOp expr, DatabaseCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(catalog);

        switch (expr)
        {
            case ScaIntrinsic fn:
                if (catalog.TryGetScalarUdfInfo(fn.FunctionName, out var udfInfo) && udfInfo is not null && udfInfo.EngineIsInlineable == false)
                {
                    return true;
                }

                return fn.Arguments.Any(a => ContainsNonInlineableScalarUdf(a, catalog));

            case ScaLogical log:
                return log.Children.Any(c => ContainsNonInlineableScalarUdf(c, catalog));

            case ScaComp cmp:
                return ContainsNonInlineableScalarUdf(cmp.Left, catalog) || ContainsNonInlineableScalarUdf(cmp.Right, catalog);

            case ScaConvert cv:
                return ContainsNonInlineableScalarUdf(cv.Child, catalog);

            case ScaCase cs:
                return (cs.Else is not null && ContainsNonInlineableScalarUdf(cs.Else, catalog))
                    || cs.Branches.Any(b => ContainsNonInlineableScalarUdf(b.When, catalog) || ContainsNonInlineableScalarUdf(b.Then, catalog));

            default:
                return false;
        }
    }

    public static bool TreeContainsNonInlineableScalarUdf(RelOp op, DatabaseCatalog catalog) => op switch
    {
        RelSelect sel => ContainsNonInlineableScalarUdf(sel.Predicate, catalog) || TreeContainsNonInlineableScalarUdf(sel.Child, catalog),
        RelProject proj => proj.Assignments.Any(a => ContainsNonInlineableScalarUdf(a.Expression, catalog)) || TreeContainsNonInlineableScalarUdf(proj.Child, catalog),
        RelJoin join => (join.ResidualPredicate is not null && ContainsNonInlineableScalarUdf(join.ResidualPredicate, catalog))
            || TreeContainsNonInlineableScalarUdf(join.Left, catalog)
            || TreeContainsNonInlineableScalarUdf(join.Right, catalog),
        RelGroupBy gb => TreeContainsNonInlineableScalarUdf(gb.Child, catalog),
        RelSort sort => TreeContainsNonInlineableScalarUdf(sort.Child, catalog),
        RelSequenceProject seq => TreeContainsNonInlineableScalarUdf(seq.Child, catalog),
        RelTop top => TreeContainsNonInlineableScalarUdf(top.Child, catalog),
        RelUnionAll union => TreeContainsNonInlineableScalarUdf(union.Left, catalog) || TreeContainsNonInlineableScalarUdf(union.Right, catalog),
        _ => false,
    };
}
