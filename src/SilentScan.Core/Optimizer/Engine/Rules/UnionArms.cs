using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

[Flags]
public enum UnionHintForms
{
    None = 0,
    Hash = 1,
    Merge = 2,
    Concat = 4,
    All = Hash | Merge | Concat,
}

internal sealed record UnionArm(int GroupId, List<ColRefId> Columns);

internal static class UnionArms
{
    public static UnionHintForms FromHints(IEnumerable<OptimizerHint> hints)
    {
        var forms = UnionHintForms.None;
        foreach (var hint in hints)
        {
            forms |= hint.HintKind switch
            {
                OptimizerHintKind.HashUnion => UnionHintForms.Hash,
                OptimizerHintKind.MergeUnion => UnionHintForms.Merge,
                OptimizerHintKind.ConcatUnion => UnionHintForms.Concat,
                _ => UnionHintForms.None,
            };
        }

        return forms == UnionHintForms.None ? UnionHintForms.All : forms;
    }

    public static bool IsUnion(EngineGroupExpr expr, EngineMemo memo) =>
        expr is { Op: RelGroupBy { IsUnionDistinct: true, HasAggregateExpressions: false, HasGroupingSets: false }, ChildGroupIds.Count: 1 }
        && memo.GetGroup(expr.ChildGroupIds[0]).Expressions[0].Op is RelUnionAll;

    public static bool DistinctOverConcatDisabled(EngineGroupExpr expr, EngineMemo memo)
    {
        if ((memo.UnionForms & UnionHintForms.Concat) != 0
            || !IsUnion(expr, memo)
            || Of(expr, memo) is null
            || RowWidth(((RelGroupBy)expr.Op).GroupByCols, memo.ColRefs) is null)
        {
            return false;
        }

        memo.UnionFormForced = true;
        return true;
    }

    public static List<UnionArm>? Of(EngineGroupExpr expr, EngineMemo memo)
    {
        var groupBy = (RelGroupBy)expr.Op;
        var arms = new List<UnionArm>();
        return Collect(expr.ChildGroupIds[0], [.. groupBy.GroupByCols], memo, arms) && arms.Count >= 2 ? arms : null;
    }

    public static List<UnionArm> OfUnionAll(EngineGroupExpr expr, EngineMemo memo)
    {
        var union = (RelUnionAll)expr.Op;
        var left = union.ColumnMappings.Select(static mapping => mapping.LeftCol).ToList();
        var right = union.ColumnMappings.Select(static mapping => mapping.RightCol).ToList();
        var arms = new List<UnionArm>();
        return Collect(expr.ChildGroupIds[0], left, memo, arms) && Collect(expr.ChildGroupIds[1], right, memo, arms)
            ? arms
            : [new UnionArm(expr.ChildGroupIds[0], left), new UnionArm(expr.ChildGroupIds[1], right)];
    }

    public static double? RowWidth(IEnumerable<ColRefId> outputs, ColRefTable colRefs)
    {
        var columns = new List<RecordColumn>();
        foreach (var id in outputs)
        {
            if (RecordColumn.From(colRefs.Get(id).Type) is not { } column)
            {
                return null;
            }

            columns.Add(column);
        }

        return HashRecordWidth.Compute(columns);
    }

    public static int[] SortByCard(IReadOnlyList<UnionArm> arms, EngineMemo memo)
    {
        var order = Enumerable.Range(0, arms.Count).ToArray();
        for (var i = 0; i < order.Length - 1; i++)
        {
            var smallest = i;
            var card = memo.GetGroup(arms[order[i]].GroupId).EstimatedRows;
            for (var j = i + 1; j < order.Length; j++)
            {
                var other = memo.GetGroup(arms[order[j]].GroupId).EstimatedRows;
                if (card > other)
                {
                    card = other;
                    smallest = j;
                }
            }

            (order[i], order[smallest]) = (order[smallest], order[i]);
        }

        return order;
    }

    public static int Distinct(UnionArm arm, EngineRuleContext context)
    {
        var columns = arm.Columns.Distinct().ToList();
        if (context.Memo.GetGroup(arm.GroupId).Properties.HasUniqueKey(ColRefSet.From(columns)))
        {
            return arm.GroupId;
        }

        var keys = EquatableList.From(columns);
        var groupBy = new RelGroupBy(new RelConstTableGet(0, keys), keys, keys, HasAggregateExpressions: false);
        return context.Memo.InsertRelOpWithChild(groupBy, arm.GroupId, context.CeOptions);
    }

    private static bool Collect(int groupId, List<ColRefId> columns, EngineMemo memo, List<UnionArm> arms)
    {
        var first = memo.GetGroup(groupId).Expressions[0];
        if (first.Op is not RelUnionAll union || first.ChildGroupIds.Count != 2)
        {
            arms.Add(new UnionArm(groupId, columns));
            return true;
        }

        var left = new List<ColRefId>(columns.Count);
        var right = new List<ColRefId>(columns.Count);
        foreach (var column in columns)
        {
            if (union.ColumnMappings.FirstOrDefault(mapping => mapping.OutputCol == column) is not { } map)
            {
                return false;
            }

            left.Add(map.LeftCol);
            right.Add(map.RightCol);
        }

        return Collect(first.ChildGroupIds[0], left, memo, arms) && Collect(first.ChildGroupIds[1], right, memo, arms);
    }
}
