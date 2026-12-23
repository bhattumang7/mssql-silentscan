using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class IndexedViewSubstitutionRule : IEngineRule
{
    private const ulong ViewMatchingHintWords = 0x101f8;

    public int RuleId { get; set; }

    public string Name => "IndexedViewSubstitution";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStages Stages => EngineStages.Search1 | EngineStages.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 13;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        (expr.Op is RelGroupBy or RelSelect or RelJoin)
        && context.Memo.Catalog is not null
        && context.Group.Properties.Tables.Count > 0;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var catalog = context.Memo.Catalog;
        if (catalog is null || context.Group.Properties.Tables.Count == 0 || BaseTablesBlockViewMatching(expr, context.Memo))
        {
            yield break;
        }

        var queryTableNames = new HashSet<string>(
            context.Group.Properties.Tables.Select(t => t.QualifiedName),
            StringComparer.OrdinalIgnoreCase);

        var candidateViewNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var qt in queryTableNames)
        {
            foreach (var vn in catalog.GetIndexedViewsReferencing(qt))
            {
                candidateViewNames.Add(vn);
            }
        }

        if (candidateViewNames.Count == 0)
        {
            yield break;
        }

        var outputCols = context.Group.Properties.OutputCols.ToList();
        var requiredColNames = outputCols
            .Select(c => context.Memo.ColRefs.Get(c).BaseColumnName)
            .OfType<string>()
            .ToList();

        if (expr.Op is RelGroupBy gb)
        {
            var gbNames = gb.GroupByCols
                .Select(c => context.Memo.ColRefs.Get(c).BaseColumnName)
                .OfType<string>()
                .ToList();
            if (gbNames.Count > 0)
            {
                requiredColNames = gbNames;
            }
        }

        foreach (var viewName in candidateViewNames)
        {
            var viewTable = catalog.Find(viewName);
            if (viewTable is null || viewTable.Indexes.Count == 0 || viewTable.Indexes.All(i => i.IsDisabled))
            {
                continue;
            }

            if (requiredColNames.Count == 0 || !requiredColNames.All(c => viewTable.FindColumn(c) is not null))
            {
                continue;
            }

            if (!CheckViewMatchAndSubsumption(expr.Op, viewTable, queryTableNames, outputCols, context))
            {
                continue;
            }

            var viewCols = new List<ColRefId>(outputCols.Count);
            var viewBindings = new List<ColumnBinding>(outputCols.Count);
            foreach (var origId in outputCols)
            {
                var colName = context.Memo.ColRefs.Get(origId).BaseColumnName;
                if (colName is not null && viewTable.FindColumn(colName) is not null)
                {
                    viewCols.Add(origId);
                    viewBindings.Add(new ColumnBinding(colName, origId));
                }
            }

            if (viewCols.Count != outputCols.Count || viewCols.Count == 0)
            {
                if (expr.Op is RelGroupBy)
                {
                    throw new Cardinality.UnmodeledEstimateException("A grouped indexed view over the same tables can serve this aggregation by re-aggregating its rows, which is not modelled.");
                }

                continue;
            }

            var viewGet = new RelGet(
                viewTable,
                viewTable.Name,
                EquatableList.From(viewCols),
                EquatableList.From(viewBindings));
            yield return EngineSubstitute.FromLogical(
                new EngineGroupExpr(viewGet, EquatableList<int>.Empty));
        }
    }

    private static bool BaseTablesBlockViewMatching(EngineGroupExpr expr, EngineMemo memo)
    {
        var tables = BaseTables(expr, memo).ToList();
        return tables.Any(static get => get.TableHints is { } hints && BlocksViewMatching(hints))
            || tables.Select(static get => get.TableHints?.LockWords ?? 0).Distinct().Skip(1).Any()
            || tables.Select(static get => get.Table.QualifiedName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != tables.Count;
    }

    private static IEnumerable<RelGet> BaseTables(EngineGroupExpr expr, EngineMemo memo) =>
        expr.Op is RelGet get
            ? [get]
            : expr.ChildGroupIds.SelectMany(id => BaseTables(memo.GetGroup(id).Expressions[0], memo));

    private static bool BlocksViewMatching(LogGetTableHints hints) =>
        hints.ForcedIndexes is { Count: > 0 }
        || hints.ForceSeek
        || hints.ForceScan
        || hints.TableSample
        || (hints.LockWords & ~ViewMatchingHintWords) != 0;

    private static bool CheckViewMatchAndSubsumption(
        RelOp op,
        CatalogTable viewTable,
        HashSet<string> queryTableNames,
        IReadOnlyList<ColRefId> outputCols,
        EngineRuleContext context)
    {
        var catalog = context.Memo.Catalog;
        if (catalog is null)
        {
            return false;
        }

        QuerySpecification? viewSpec = null;
        if (catalog.TryGetViewDefinitionText(viewTable.QualifiedName, out var viewSql))
        {
            viewSpec = TryExtractViewQuerySpecification(viewTable.QualifiedName, viewSql);
            if (viewSpec is null)
            {
                return false;
            }

            var viewTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (viewSpec.FromClause is not null)
            {
                foreach (var tr in viewSpec.FromClause.TableReferences)
                {
                    CollectFromTables(tr, viewTables);
                }
            }

            if (!viewTables.SetEquals(queryTableNames))
            {
                return false;
            }

            var viewIsGrouped = viewSpec.GroupByClause is not null;
            if (viewIsGrouped != (op is RelGroupBy))
            {
                return false;
            }
        }

        if (viewSpec?.WhereClause?.SearchCondition is { } viewWhere)
        {
            if (op is not RelSelect sel)
            {
                return false;
            }

            var colMap = new Dictionary<string, ColRefId>(StringComparer.OrdinalIgnoreCase);
            foreach (var colId in outputCols)
            {
                if (context.Memo.ColRefs.Get(colId).BaseColumnName is { } name)
                {
                    colMap[name] = colId;
                }
            }

            foreach (var col in viewTable.Columns.Where(col => !colMap.ContainsKey(col.Name)))
            {
                colMap[col.Name] = context.Memo.ColRefs.AllocateBaseColumn(viewTable, col, viewTable.Name);
            }

            var viewPred = SqlAlgebrizer.BindStandaloneFilter(viewWhere, colMap, context.Memo.ColRefs);
            var viewProp = ConstraintProperty.ExtractFromScalar(viewPred, ColRefSet.From(colMap.Values), ColRefEquivalenceClasses.Empty, context.Memo.ColRefs);
            var queryProp = ConstraintProperty.ExtractFromScalar(sel.Predicate, context.Group.Properties.OutputCols, context.Group.Properties.EquivalenceClasses, context.Memo.ColRefs);
            if (queryProp.IsContradiction || !queryProp.Implies(viewProp))
            {
                return false;
            }
        }
        else if (op is RelSelect sel)
        {
            var queryProp = ConstraintProperty.ExtractFromScalar(sel.Predicate, context.Group.Properties.OutputCols, context.Group.Properties.EquivalenceClasses, context.Memo.ColRefs);
            if (queryProp.IsContradiction)
            {
                return false;
            }
        }

        return true;
    }

    private static QuerySpecification? TryExtractViewQuerySpecification(string viewName, string viewSql)
    {
        var parsed = SqlScriptParser.ParseText(viewName, viewSql);
        if (parsed.HasErrors || parsed.Fragment is not TSqlScript { Batches.Count: > 0 } script)
        {
            return null;
        }

        foreach (var batch in script.Batches)
        {
            foreach (var stmt in batch.Statements)
            {
                if (stmt is CreateViewStatement { SelectStatement.QueryExpression: QuerySpecification qs1 })
                {
                    return qs1;
                }

                if (stmt is SelectStatement { QueryExpression: QuerySpecification qs2 })
                {
                    return qs2;
                }
            }
        }

        return null;
    }

    private static void CollectFromTables(TableReference tr, HashSet<string> tables)
    {
        switch (tr)
        {
            case NamedTableReference n:
                tables.Add(SchemaObjectNameHelper.Qualify(n.SchemaObject));
                break;
            case QualifiedJoin qj:
                CollectFromTables(qj.FirstTableReference, tables);
                CollectFromTables(qj.SecondTableReference, tables);
                break;
            case JoinParenthesisTableReference p:
                CollectFromTables(p.Join, tables);
                break;
        }
    }
}
