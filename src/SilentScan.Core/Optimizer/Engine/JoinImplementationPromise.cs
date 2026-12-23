using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine;

public readonly record struct LoopsJoinSide(long? MaxCardinality, int Tables, double Rows);

public static class JoinImplementationPromise
{
    private const int LowestBucket = 5;
    private const int HighestBucket = 30;
    private const double LargeHashProbeRows = 10_000.0;
    private const int InnerLoopsJoinPromise = 49;
    private const double MaxPagesCached = 128.0;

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

    public static int IdxLookup(double outerRows, double innerRows, double? innerTablePages)
    {
        var sizeBase = SizeBase(outerRows, innerRows);
        if (innerTablePages is not { } pages)
        {
            return sizeBase + 5;
        }

        if (pages < outerRows && pages > MaxPagesCached)
        {
            return sizeBase + 2;
        }

        return sizeBase + (outerRows <= MaxPagesCached ? 8 : 5);
    }

    public static bool SkipsMirroredLoops(bool mirrored, LoopsJoinSide outer, LoopsJoinSide inner) =>
        mirrored
        && outer.MaxCardinality is not <= 1
        && (inner.MaxCardinality is <= 1
            || (inner.Tables > 1 && (outer.Tables == 1 || outer.Rows > inner.Rows)));

    public static bool SkipsMirroredHash(bool mirrored, double buildRows, double probeRows, int degreeOfParallelism) =>
        mirrored && buildRows > probeRows * degreeOfParallelism;

    public static bool IsDisabledBySide(JoinKind kind, bool disableLeftJoins, bool disableRightJoins) =>
        (disableLeftJoins && kind is JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi)
        || (disableRightJoins && kind is JoinKind.RightOuter or JoinKind.RightSemi or JoinKind.RightAntiSemi);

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
        var mirrored = HasMirror(join, context) && context.RequiredProperties.RequiredOrder.Count == 0;
        if (SkipsMirroredLoops(mirrored, Side(outer), Side(inner)))
        {
            return 0;
        }

        return Loops(outer.EstimatedRows, inner.EstimatedRows, outer.Properties.MaxCardinality is <= 1, innerJoin);
    }

    public static int ForMerge(EngineGroupExpr expr, EngineRuleContext context)
    {
        var join = (RelJoin)expr.Op;
        return IsDisabledBySide(join.Kind, context.DisableLeftJoins, context.DisableRightJoins)
            ? 0
            : Merge(context.Memo.GetGroup(expr.ChildGroupIds[0]).EstimatedRows, context.Memo.GetGroup(expr.ChildGroupIds[1]).EstimatedRows);
    }

    public static int ForHash(RelJoin join, EngineGroupExpr expr, EngineRuleContext context)
    {
        if (IsDisabledBySide(join.Kind, context.DisableLeftJoins, context.DisableRightJoins))
        {
            return 0;
        }

        var buildRows = context.Memo.GetGroup(expr.ChildGroupIds[0]).EstimatedRows;
        var probeRows = context.Memo.GetGroup(expr.ChildGroupIds[1]).EstimatedRows;
        var degreeOfParallelism = context.RequiredProperties.Parallel ? Math.Max(1, context.CostContext.EffectiveDop) : 1;
        var mirrored = expr.Op is RelJoin && HasMirror(join, context);
        return SkipsMirroredHash(mirrored, buildRows, probeRows, degreeOfParallelism) ? 0 : Hash(buildRows, probeRows);
    }

    private static bool HasMirror(RelJoin join, EngineRuleContext context) =>
        context.AllowJoinCommute && join.Kind == JoinKind.Inner && !join.IsApply && !join.IsNullAware;

    private static LoopsJoinSide Side(EngineGroup group) =>
        new(group.Properties.MaxCardinality, group.TableCount, group.EstimatedRows);
}
