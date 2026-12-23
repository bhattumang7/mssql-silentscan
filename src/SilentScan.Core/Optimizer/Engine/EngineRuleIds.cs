using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;
using JoinHint = Microsoft.SqlServer.TransactSql.ScriptDom.JoinHint;

namespace SilentScan.Core.Optimizer.Engine;

[Flags]
internal enum JoinRuleGroups
{
    None = 0,
    Loop = 1,
    Merge = 2,
    Hash = 4,
}

internal static class EngineRuleIds
{
    public const int SelectToFilter = 217;
    public const int FullOuterToMergeWithKeys = 6;
    public const int FullOuterToMergeKeyless = 14;
    private const int ConstGetToConstScan = 218;
    private const int RestrictedRemapOrComputeScalar = 220;
    private const int SelectToIndexStrategy = 229;
    private const int GetToIndexScan = 237;
    private const int StreamGroupBy = 92;
    private const int HashGroupBy = 93;
    private const int SortGroupBy = 94;
    private const int EnforceSort = 133;
    private const int EnforceSortPromise = 50;
    private const int SequenceProject = 222;
    private const int Spool = 294;
    private const int Top = 344;
    private const int Sort = 441;
    private const int UnionAllToConcat = 140;
    private const int UnionToMergeUnion = 144;
    private const int UnionToHashUnion = 145;
    private const int JoinIdxToMerge = 13;
    private const int JoinIdxToHash = 23;
    private const int ApplyToNestedLoops = 173;
    private const int Unnumbered = int.MaxValue;
    private const int JoinToIdxLookupOverGet = 242;
    private const int LeftSideJoinToIdxLookup = 243;
    private const int WhereClauseJoinToIdxLookup = 245;

    public static bool IsSwitchedOff(IEngineRule rule, JoinRuleGroups off) => rule switch
    {
        JoinToNestedLoopsRule or JoinToApplyRule => (off & JoinRuleGroups.Loop) != 0,
        JoinToMergeJoinRule or JoinIdxToMergeJoinRule => (off & JoinRuleGroups.Merge) != 0,
        JoinToHashJoinRule or JoinIdxToHashJoinRule or ParallelJoinExchangeRule => (off & JoinRuleGroups.Hash) != 0,
        AdaptiveJoinRule => (off & (JoinRuleGroups.Loop | JoinRuleGroups.Hash)) != 0,
        _ => false,
    };

    public static int ForImplementation(IEngineRule rule, EngineGroupExpr expr, EngineRuleContext context) => rule switch
    {
        ConstTableScanRule => ConstGetToConstScan,
        GetToScanRule or ProbeFilterScanRule or PlannedAccessRule => GetToIndexScan,
        SelectToFilteredIndexSeekRule or SelectToIndexSeekRule or SelectToIndexUnionRule =>
            expr.Op is RelSelect select && EngineImplementationPromise.ContainsSubquery(select.Predicate) ? SelectToFilter : SelectToIndexStrategy,
        ProjectToComputeScalarRule => RestrictedRemapOrComputeScalar,
        JoinToNestedLoopsRule => expr.Op is RelJoin loops ? NestedLoops(loops) ?? Unnumbered : Unnumbered,
        JoinToMergeJoinRule => expr.Op is RelJoin merge ? MergeOf(merge, expr, context) ?? Unnumbered : Unnumbered,
        JoinToHashJoinRule or ParallelJoinExchangeRule or AdaptiveJoinRule => expr.Op switch
        {
            RelJoin join => Hash(join) ?? Unnumbered,
            RelBitmapJoin bitmap => Hash(bitmap.Join) ?? Unnumbered,
            _ => Unnumbered,
        },
        GroupByToAggregateRule aggregate => aggregate.Algorithm switch
        {
            GroupByAlgorithm.Stream => StreamGroupBy,
            GroupByAlgorithm.Hash => HashGroupBy,
            _ => SortGroupBy,
        },
        LocalGlobalAggregateRule => HashGroupBy,
        SequenceProjectToWindowRule or WindowSortElisionRule or BatchModeWindowRule => SequenceProject,
        SpoolToPhysicalSpoolRule => Spool,
        TopOverSortToTopNSortRule or TopToPhysicalTopRule => Top,
        SortToPhysicalSortRule => Sort,
        UnionAllToConcatRule or UnionArmsToConcatRule => UnionAllToConcat,
        UnionToMergeUnionRule => UnionToMergeUnion,
        UnionToHashUnionRule => UnionToHashUnion,
        JoinIdxToMergeJoinRule => JoinIdxToMerge,
        JoinIdxToHashJoinRule => JoinIdxToHash,
        _ => Unnumbered,
    };

    private static int? MergeOf(RelJoin join, EngineGroupExpr expr, EngineRuleContext context) =>
        JoinToMergeJoinRule.IsKeylessFull(expr, context) ? FullOuterToMergeKeyless : Merge(join);

    public static int? ForJoin(IEngineRule rule, RelJoin join) => rule switch
    {
        JoinToNestedLoopsRule => NestedLoops(join),
        JoinToMergeJoinRule => Merge(join),
        JoinToHashJoinRule => Hash(join),
        _ => null,
    };

    public static bool IsListedWithoutSubstitute(IEngineRule rule, EngineGroupExpr expr, RelJoin join, EngineRuleContext context)
    {
        if (join.IsApply || expr.ChildGroupIds.Count != 2 || ForJoin(rule, join) is null)
        {
            return false;
        }

        return rule switch
        {
            JoinToNestedLoopsRule => join.Allows(JoinHint.Loop) && (context.ForceLoop || (!context.ForceHash && !context.ForceMerge)),
            JoinToMergeJoinRule => context.AllowMergeJoin && join.Allows(JoinHint.Merge) && (context.ForceMerge || (!context.ForceHash && !context.ForceLoop)),
            _ => join.Allows(JoinHint.Hash) && (context.ForceHash || (!context.ForceLoop && !context.ForceMerge)),
        };
    }

    public static IEnumerable<(int Id, int Promise)> WithoutSubstitute(
        EngineGroupExpr expr,
        EngineStages stage,
        EngineRuleContext context,
        bool offersEnforcers)
    {
        var entries = OfOperator(expr, stage, context);
        return offersEnforcers && context.RequiredProperties.RequiredOrder.Count > 0
            ? entries.Append((EnforceSort, EnforceSortPromise))
            : entries;
    }

    private static IEnumerable<(int Id, int Promise)> OfOperator(EngineGroupExpr expr, EngineStages stage, EngineRuleContext context)
    {
        if (expr.Op is RelSelect && expr.ChildGroupIds.Count == 1)
        {
            return [(SelectToFilter, EngineImplementationPromise.SelectToFilter(expr, context))];
        }

        if (expr.Op is not RelJoin join)
        {
            return [];
        }

        var lookups = IdxLookups(expr, join, context);
        if (join.Kind != JoinKind.FullOuter
            || join.IsApply
            || expr.ChildGroupIds.Count != 2
            || !context.AllowMergeJoin
            || (context.Memo.JoinRulesOff & JoinRuleGroups.Merge) != 0
            || !join.Allows(JoinHint.Merge)
            || (stage & (EngineStages.Search1 | EngineStages.Search2)) == 0
            || ((context.ForceLoop || context.ForceHash) && !context.ForceMerge))
        {
            return lookups;
        }

        var other = JoinToMergeJoinRule.IsKeylessFull(expr, context)
            ? (FullOuterToMergeWithKeys, JoinImplementationPromise.ForMerge(expr, context))
            : (FullOuterToMergeKeyless, EngineImplementationPromise.Default);
        return other.Item2 > 0 ? lookups.Append(other) : lookups;
    }

    internal static IEnumerable<(int Id, int Promise)> IdxLookups(EngineGroupExpr expr, RelJoin join, EngineRuleContext context)
    {
        if (join.IsApply
            || expr.ChildGroupIds.Count != 2
            || !join.Allows(JoinHint.Loop)
            || (context.Memo.JoinRulesOff & JoinRuleGroups.Loop) != 0
            || ((context.ForceHash || context.ForceMerge) && !context.ForceLoop)
            || JoinImplementationPromise.IsDisabledBySide(join.Kind, context.DisableLeftJoins, context.DisableRightJoins)
            || join.Kind is not (JoinKind.Inner or JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi))
        {
            return [];
        }

        var innerGroupId = expr.ChildGroupIds[1];
        var gets = context.BaseGets(innerGroupId);
        double? innerTablePages = gets.Count == 1
            ? EngineAccessHelper.EstimateTablePages(gets[0].Table, context.Memo.GetGroup(innerGroupId).BaseRows)
            : null;
        var promise = JoinImplementationPromise.IdxLookup(
            context.Memo.GetGroup(expr.ChildGroupIds[0]).EstimatedRows,
            context.Memo.GetGroup(innerGroupId).EstimatedRows,
            innerTablePages);
        var overGet = join.Kind == JoinKind.Inner ? JoinToIdxLookupOverGet : LeftSideJoinToIdxLookup;
        return IsRestricted(innerGroupId, context) && !IsRestricted(expr.ChildGroupIds[0], context)
            ? [(WhereClauseJoinToIdxLookup, promise)]
            : [(overGet, promise), (WhereClauseJoinToIdxLookup, promise)];
    }

    private static bool IsRestricted(int groupId, EngineRuleContext context)
    {
        var expression = context.Memo.GetGroup(groupId).Expressions[0];
        return expression.Op is RelSelect or RelGroupBy or RelTop or RelSpool or RelConstTableGet
            || expression.ChildGroupIds.Any(child => IsRestricted(child, context));
    }

    private static int? NestedLoops(RelJoin join) => (join.IsApply, join.Kind) switch
    {
        (true, _) => ApplyToNestedLoops,
        (_, JoinKind.Inner) => 1,
        (_, JoinKind.LeftOuter) => 2,
        (_, JoinKind.LeftSemi) => 3,
        (_, JoinKind.LeftAntiSemi) => 4,
        _ => null,
    };

    private static int? Merge(RelJoin join) => join.Kind switch
    {
        JoinKind.Inner => 5,
        JoinKind.FullOuter => 6,
        JoinKind.LeftOuter => 7,
        JoinKind.RightOuter => 8,
        JoinKind.LeftSemi => 9,
        JoinKind.RightSemi => 10,
        JoinKind.LeftAntiSemi => 11,
        JoinKind.RightAntiSemi => 12,
        _ => null,
    };

    private static int? Hash(RelJoin join) => join.Kind switch
    {
        JoinKind.Inner => 15,
        JoinKind.FullOuter => 16,
        JoinKind.LeftOuter => 17,
        JoinKind.RightOuter => 18,
        JoinKind.LeftSemi => 19,
        JoinKind.RightSemi => 20,
        JoinKind.LeftAntiSemi => 21,
        JoinKind.RightAntiSemi => 22,
        _ => null,
    };
}
