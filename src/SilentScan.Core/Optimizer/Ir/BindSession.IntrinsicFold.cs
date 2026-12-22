namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class BindSession
{
    public bool PrepareFold(BoundExpression expr)
    {
        ArgumentNullException.ThrowIfNull(expr);
        return expr.Operator is BoundIntrinsic intrinsic
            ? IntrinsicFold.Prepare(expr, intrinsic, Settings.NativelyCompiledModule, node => new ScalarDerivation(this).DeriveIntrinsic(node, intrinsic.Entry, true))
            : throw Unsupported(nameof(PrepareFold));
    }

    public void CompleteFold(BoundExpression expr, bool prepared)
    {
        ArgumentNullException.ThrowIfNull(expr);
        if (expr.Operator is not BoundIntrinsic intrinsic)
        {
            throw Unsupported(nameof(CompleteFold));
        }

        IntrinsicFold.Complete(expr, intrinsic, prepared);
    }
}
