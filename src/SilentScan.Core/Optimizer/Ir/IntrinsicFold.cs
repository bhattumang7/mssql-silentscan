namespace SilentScan.Core.Optimizer.Ir;

public static class IntrinsicFold
{
    private const int LikeId = 0x1ad;

    private const int DateDiffId = 0xa6;

    private const int DateDiffBigId = 0xa8;

    private const int LikeComparedArguments = 3;

    private const int LikeAllArguments = 6;

    public static bool Prepare(BoundExpression expr, BoundIntrinsic intrinsic, bool nativelyCompiled, Action<BoundExpression> deriveAgain)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(intrinsic);
        ArgumentNullException.ThrowIfNull(deriveAgain);
        var limited = false;
        var id = intrinsic.Entry.Id;
        if (id == LikeId)
        {
            limited = expr.Children.Length != LikeComparedArguments;
            expr.LimitChildren(LikeComparedArguments);
        }

        if (id is DateDiffId or DateDiffBigId && nativelyCompiled)
        {
            deriveAgain(expr);
        }

        return limited;
    }

    public static void Complete(BoundExpression expr, BoundIntrinsic intrinsic, bool prepared)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(intrinsic);
        if (intrinsic.Entry.Id == LikeId && prepared)
        {
            expr.RestoreChildren(LikeAllArguments);
        }
    }
}
