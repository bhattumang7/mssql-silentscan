using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine;

public static class JoinImplementationPromise
{
    private const int LowestBucket = 5;
    private const int HighestBucket = 30;
    private const double LargeHashProbeRows = 10_000.0;
    private const int InnerLoopsJoinPromise = 49;

    public static int SizeBase(double firstRows, double secondRows)
    {
        var bucket = Math.Ceiling(Math.Log(Math.Max(firstRows, secondRows) + 1.0));
        bucket = double.IsNaN(bucket) ? 0.0 : Math.Clamp(bucket, LowestBucket, HighestBucket);
        return (int)((HighestBucket - bucket) * 10.0) + 200;
    }

    public static int Merge(double firstRows, double secondRows) => SizeBase(firstRows, secondRows) + 4;

    public static int Hash(double buildRows, double probeRows) =>
        SizeBase(buildRows, probeRows) + (buildRows > LargeHashProbeRows ? 3 : 6);

    public static int Loops(double outerRows, double innerRows, bool outerAtMostOneRow, bool innerJoin)
    {
        if (outerAtMostOneRow)
        {
            return SizeBase(outerRows, innerRows) + 7;
        }

        return innerJoin ? InnerLoopsJoinPromise : SizeBase(outerRows, innerRows) + 1;
    }

    public static bool SkipsMirroredLoops(bool mirrorGenerated, bool outerAtMostOneRow, bool innerAtMostOneRow) =>
        mirrorGenerated && !outerAtMostOneRow && innerAtMostOneRow;

    public static bool IsDisabledBySide(JoinKind kind, bool disableLeftJoins, bool disableRightJoins) =>
        (disableLeftJoins && kind is JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi)
        || (disableRightJoins && kind is JoinKind.RightOuter);

    public static int ForLoops(EngineGroupExpr expr, EngineRuleContext context)
    {
        var join = (RelJoin)expr.Op;
        if (IsDisabledBySide(join.Kind, context.DisableLeftJoins, context.DisableRightJoins))
        {
            return 0;
        }

        var outer = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        var inner = context.Memo.GetGroup(expr.ChildGroupIds[1]);
        var innerJoin = join.Kind == JoinKind.Inner && !join.IsApply;
        var outerAtMostOneRow = outer.Properties.MaxCardinality is <= 1;
        if (SkipsMirroredLoops(innerJoin && context.AllowJoinCommute && !join.IsNullAware, outerAtMostOneRow, inner.Properties.MaxCardinality is <= 1))
        {
            return 0;
        }

        return Loops(outer.EstimatedRows, inner.EstimatedRows, outerAtMostOneRow, innerJoin);
    }

    public static int ForMerge(EngineGroupExpr expr, EngineRuleContext context)
    {
        var join = (RelJoin)expr.Op;
        return IsDisabledBySide(join.Kind, context.DisableLeftJoins, context.DisableRightJoins)
            ? 0
            : Merge(context.Memo.GetGroup(expr.ChildGroupIds[0]).EstimatedRows, context.Memo.GetGroup(expr.ChildGroupIds[1]).EstimatedRows);
    }

    public static int ForHash(RelJoin join, EngineGroupExpr expr, EngineRuleContext context) =>
        IsDisabledBySide(join.Kind, context.DisableLeftJoins, context.DisableRightJoins)
            ? 0
            : Hash(context.Memo.GetGroup(expr.ChildGroupIds[0]).EstimatedRows, context.Memo.GetGroup(expr.ChildGroupIds[1]).EstimatedRows);

    public static void SortByPromise<T>(IList<T> moves, Func<T, int> promise)
    {
        ArgumentNullException.ThrowIfNull(moves);
        ArgumentNullException.ThrowIfNull(promise);

        for (var position = 0; position < moves.Count - 1; position++)
        {
            var highest = position;
            for (var candidate = position + 1; candidate < moves.Count; candidate++)
            {
                if (promise(moves[candidate]) > promise(moves[highest]))
                {
                    highest = candidate;
                }
            }

            (moves[position], moves[highest]) = (moves[highest], moves[position]);
        }
    }
}
