using SilentScan.Core.Catalog;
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
        expr.Op is RelGroupBy
        && context.Memo.Catalog is not null
        && context.Group.Properties.Tables.Count > 0;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var gb = (RelGroupBy)expr.Op;
        var catalog = context.Memo.Catalog;
        if (catalog is null)
        {
            yield break;
        }

        var gbColNames = gb.GroupByCols
            .Select(c => context.Memo.ColRefs.Get(c).BaseColumnName)
            .OfType<string>()
            .ToList();

        foreach (var table in catalog.Tables)
        {
            if (table.Kind != CatalogTableKind.IndexedView || table.Indexes.Count == 0)
            {
                continue;
            }

            var hasAllCols = gbColNames.All(c => table.FindColumn(c) is not null);
            if (!hasAllCols)
            {
                continue;
            }

            var viewCols = new List<ColRefId>(gb.OutputCols.Count);
            var viewBindings = new List<ColumnBinding>(gb.OutputCols.Count);
            for (var i = 0; i < gb.GroupByCols.Count; i++)
            {
                var origId = gb.GroupByCols[i];
                var colName = context.Memo.ColRefs.Get(origId).BaseColumnName;
                if (colName is null)
                {
                    continue;
                }

                viewCols.Add(origId);
                viewBindings.Add(new ColumnBinding(colName, origId));
            }

            if (viewCols.Count == 0)
            {
                continue;
            }

            var viewGet = new RelGet(
                table,
                table.Name,
                EquatableList.From(viewCols),
                EquatableList.From(viewBindings));
            yield return EngineSubstitute.FromLogical(
                new EngineGroupExpr(viewGet, EquatableList<int>.Empty));
        }
    }
}
