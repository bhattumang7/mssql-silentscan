using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine;

internal static class EngineImplementationPromise
{
    public const int Default = 200;
    public const int IndexStrategy = 560;
    private const int FilterOverOneTable = 559;
    private const int FilterOverManyTables = 201;
    private const int StreamOverAtMostOneRow = 202;
    private const int HashAggregate = 201;
    private const int LocalReductionFactor = 10;
    private const int DistinctHashCompatibilityLevel = 130;
    private const int BatchSequenceProjectCompatibilityLevel = 130;

    private static readonly ExpandDistinctGbAggRule DistinctExpansion = new();

    public static int SelectToFilter(EngineGroupExpr expr, EngineRuleContext context) =>
        context.Memo.GetGroup(expr.ChildGroupIds[0]).TableCount > 1 ? FilterOverManyTables : FilterOverOneTable;

    public static int ForIndexStrategy(EngineGroupExpr expr) =>
        ContainsSubquery(((RelSelect)expr.Op).Predicate) ? 0 : IndexStrategy;

    public static int ForSequenceProject(EngineRuleContext context) =>
        context.RequiredProperties.PreferBatchMode && context.CeOptions.EffectiveCompatibilityLevel < BatchSequenceProjectCompatibilityLevel
            ? 0
            : Default;

    public static int ForStreamAggregate(EngineGroupExpr expr, EngineRuleContext context)
    {
        var groupBy = (RelGroupBy)expr.Op;
        if ((context.ForceHashGroup && groupBy.GroupByCols.Count > 0) || ExpandsDistinctElsewhere(expr, context))
        {
            return 0;
        }

        return context.Memo.GetGroup(expr.ChildGroupIds[0]).Properties.MaxCardinality is <= 1
            ? StreamOverAtMostOneRow
            : Default;
    }

    public static int ForHashAggregate(EngineGroupExpr expr, EngineRuleContext context)
    {
        var groupBy = (RelGroupBy)expr.Op;
        var batchRequired = context.RequiredProperties.PreferBatchMode;
        if (context.ForceOrderGroup
            || (ExpandsDistinctElsewhere(expr, context)
                && (!batchRequired || context.CeOptions.EffectiveCompatibilityLevel < DistinctHashCompatibilityLevel)))
        {
            return 0;
        }

        if (groupBy.GroupByCols.Count == 0)
        {
            return batchRequired ? HashAggregate : 0;
        }

        if (!context.ForceHashGroup && AlreadyDistinct(expr, context))
        {
            return 0;
        }

        return groupBy.GroupByCols.All(column => IsComparable(context.Memo.ColRefs.Get(column).Type?.Category))
            ? HashAggregate
            : 0;
    }

    public static int ForDistinctSort(EngineGroupExpr expr, EngineRuleContext context)
    {
        var groupBy = (RelGroupBy)expr.Op;
        return context.ForceHashGroup
            || groupBy.HasAggregateExpressions
            || groupBy.HasGroupingSets
            || groupBy.GroupByCols.Count == 0
            || AlreadyDistinct(expr, context)
                ? 0
                : Default;
    }

    public static int ForLocalAggregate(EngineGroupExpr expr, EngineRuleContext context)
    {
        var childRows = context.Memo.GetGroup(expr.ChildGroupIds[0]).EstimatedRows;
        var localRows = LocalGlobalAggregateRule.LocalAggregateRows(childRows, context.Group.EstimatedRows, context.CostContext.EffectiveDop);
        return !context.RequiredProperties.PreferBatchMode && LocalReductionFactor * localRows > childRows ? 0 : HashAggregate;
    }

    public static bool ContainsSubquery(ScalarOp? scalar) => scalar switch
    {
        null => false,
        ScaSubquery => true,
        ScaConvert convert => ContainsSubquery(convert.Child),
        ScaComp comparison => ContainsSubquery(comparison.Left) || ContainsSubquery(comparison.Right),
        ScaIsNull isNull => ContainsSubquery(isNull.Child),
        ScaLogical logical => logical.Children.Any(ContainsSubquery),
        ScaArithmetic arithmetic => ContainsSubquery(arithmetic.Left) || ContainsSubquery(arithmetic.Right),
        ScaIntrinsic intrinsic => intrinsic.Arguments.Any(ContainsSubquery),
        ScaCase cases => ContainsSubquery(cases.Else)
            || cases.Branches.Any(branch => ContainsSubquery(branch.When) || ContainsSubquery(branch.Then)),
        ScaCollate collate => ContainsSubquery(collate.Child),
        ScaInList list => ContainsSubquery(list.Column) || list.Values.Any(ContainsSubquery),
        ScaLike like => ContainsSubquery(like.Column) || ContainsSubquery(like.Pattern),
        ScaBetween between => ContainsSubquery(between.Column) || ContainsSubquery(between.Low) || ContainsSubquery(between.High),
        _ => false,
    };

    private static bool AlreadyDistinct(EngineGroupExpr expr, EngineRuleContext context)
    {
        var columns = ((RelGroupBy)expr.Op).GroupByCols;
        var child = context.Memo.GetGroup(expr.ChildGroupIds[0]).Properties;
        return child.MaxCardinality is <= 1 || child.HasUniqueKey(ColRefSet.From(columns));
    }

    private static bool ExpandsDistinctElsewhere(EngineGroupExpr expr, EngineRuleContext context) =>
        (context.Stage & DistinctExpansion.Stages) != 0 && DistinctExpansion.Matches(expr, context);

    private static bool IsComparable(SqlTypeCategory? category) => category is not (
        SqlTypeCategory.Text
        or SqlTypeCategory.NText
        or SqlTypeCategory.Image
        or SqlTypeCategory.Xml
        or SqlTypeCategory.Json
        or SqlTypeCategory.Geometry
        or SqlTypeCategory.Geography
        or SqlTypeCategory.Vector);
}
