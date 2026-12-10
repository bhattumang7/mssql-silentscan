using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class IndexedViewSubstitutionRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "IndexedViewSubstitution";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStage Stages => EngineStage.Search1 | EngineStage.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 13;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        (expr.Op is RelGroupBy or RelSelect or RelJoin)
        && context.Memo.Catalog is not null
        && context.Group.Properties.Tables.Count > 0;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var catalog = context.Memo.Catalog;
        if (catalog is null || context.Group.Properties.Tables.Count == 0)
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

        foreach (var table in catalog.Tables)
        {
            if (table.Kind == CatalogTableKind.IndexedView && table.Indexes.Count > 0)
            {
                candidateViewNames.Add(table.QualifiedName);
            }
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

            if (!CheckViewPredicateSubsumption(expr.Op, viewTable, context))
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

            if (viewCols.Count == 0)
            {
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

    private static bool CheckViewPredicateSubsumption(RelOp op, CatalogTable viewTable, EngineRuleContext context)
    {
        if (op is not RelSelect sel)
        {
            return true;
        }

        var queryProp = ConstraintProperty.ExtractFromScalar(sel.Predicate, context.Group.Properties.EquivalenceClasses);
        if (queryProp.IsContradiction)
        {
            return false;
        }

        var catalog = context.Memo.Catalog;
        if (catalog is null || !catalog.TryGetViewDefinitionText(viewTable.QualifiedName, out _))
        {
            return true;
        }

        foreach (var idx in viewTable.Indexes)
        {
            if (idx.IsFiltered && idx.FilterDefinition is not null)
            {
                return queryProp.Domains.Count > 0;
            }
        }

        return true;
    }
}
