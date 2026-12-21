namespace SilentScan.Core.Optimizer.Ir;

public static class LikeRangeShape
{
    private const int LikeChildCount = 6;

    private const int ColumnChild = 0;

    private const int LowerBoundChild = 3;

    private const int UpperBoundChild = 4;

    public static bool HasRange(EngineExpr expr)
    {
        if (expr.ChildCount != LikeChildCount || expr.Children[ColumnChild].Operator.ClassNo != ScalarClassNo.Identifier)
        {
            return false;
        }

        for (var child = 1; child < LikeChildCount; child++)
        {
            if (expr.Children[child].Operator.ClassNo != ScalarClassNo.Constant)
            {
                return false;
            }
        }

        var lower = (ScaConst)expr.Children[LowerBoundChild].Operator;
        var upper = (ScaConst)expr.Children[UpperBoundChild].Operator;
        if (lower.VariantTag == ConstantVariantTag.Absent)
        {
            return false;
        }

        return upper.VariantTag != ConstantVariantTag.Absent;
    }
}
