namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class ScalarDerivation
{
    internal bool CastColumn(BoundExpression element, CastTarget target) => CastChild(element, 0, target, true);
}
