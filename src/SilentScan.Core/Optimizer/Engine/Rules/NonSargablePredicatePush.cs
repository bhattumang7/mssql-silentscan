using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public static class NonSargablePredicatePush
{
    private const int DepthLimit = 0x30;

    public static bool CanPush(ScalarOp predicate, ColRefTable colRefs)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(colRefs);

        return CanPush(predicate, colRefs, 1);
    }

    private static bool CanPush(ScalarOp op, ColRefTable colRefs, int depth)
    {
        if (depth > DepthLimit)
        {
            return false;
        }

        IEnumerable<ScalarOp>? children = op switch
        {
            ScaColRef column when IsPushableType(colRefs.Get(column.ColRef).Type) => [],
            ScaConst constant when IsPushableType(constant.Type) => [],
            ScaParam parameter when IsPushableType(parameter.Type) => [],
            ScaComp comparison => [comparison.Left, comparison.Right],
            ScaLogical logical => logical.Children.AsEnumerable(),
            ScaArithmetic arithmetic => [arithmetic.Left, arithmetic.Right],
            ScaConvert conversion when IsPushableType(conversion.TargetType) => [conversion.Child],
            ScaIsNull test => [test.Child],
            ScaBetween between => [between.Column, between.Low, between.High],
            ScaInList list => [list.Column, .. list.Values],
            _ => null,
        };
        return children is not null && children.All(child => CanPush(child, colRefs, depth + 1));
    }

    private static bool IsPushableType(SqlType? type) =>
        type is null
        || (!type.IsMax
        && type.Category is not (SqlTypeCategory.Text
            or SqlTypeCategory.NText
            or SqlTypeCategory.Image
            or SqlTypeCategory.Xml
            or SqlTypeCategory.Json
            or SqlTypeCategory.SqlVariant
            or SqlTypeCategory.UserDefined
            or SqlTypeCategory.HierarchyId
            or SqlTypeCategory.Geometry
            or SqlTypeCategory.Geography
            or SqlTypeCategory.Vector));
}
