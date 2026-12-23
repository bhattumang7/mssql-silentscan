using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;
using JoinHint = Microsoft.SqlServer.TransactSql.ScriptDom.JoinHint;

namespace SilentScan.Core.Optimizer.Engine;

internal static class EngineRuleIds
{
    private const int JoinToIdxLookupOverGet = 242;
    private const int LeftSideJoinToIdxLookup = 243;
    private const int WhereClauseJoinToIdxLookup = 245;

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

    public static IEnumerable<(int Id, int Promise)> IdxLookups(EngineGroupExpr expr, RelJoin join, EngineRuleContext context)
    {
        if (join.IsApply
            || expr.ChildGroupIds.Count != 2
            || !join.Allows(JoinHint.Loop)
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
        (true, _) => 173,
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
