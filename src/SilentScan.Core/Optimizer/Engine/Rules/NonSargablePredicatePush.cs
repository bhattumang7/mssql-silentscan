using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public static class NonSargablePredicatePush
{
    private const int NodeLimit = 0x30;

    public static bool CanPush(ScalarOp predicate, ColRefTable colRefs)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(colRefs);

        return Operands(LogicalBoolOp.And, predicate).All(conjunct =>
        {
            var visited = 0;
            return CanPush(conjunct, colRefs, ref visited);
        });
    }

    private static bool CanPush(ScalarOp op, ColRefTable colRefs, ref int visited)
    {
        if (++visited > NodeLimit)
        {
            return false;
        }

        IEnumerable<ScalarOp>? children = op switch
        {
            ScaColRef column when IsPushableType(colRefs.Get(column.ColRef).Type) => [],
            ScaConst constant when IsPushableType(constant.Type) => [],
            ScaParam parameter when IsPushableType(parameter.Type) => [],
            ScaComp comparison => [comparison.Left, comparison.Right],
            ScaLogical { Operator: LogicalBoolOp.Not } negation => negation.Children.AsEnumerable(),
            ScaLogical logical => Operands(logical.Operator, logical),
            ScaArithmetic arithmetic => [arithmetic.Left, arithmetic.Right],
            ScaConvert { Child: ScaConst } conversion when IsPushableType(conversion.TargetType) => [],
            ScaConvert conversion when IsPushableType(conversion.TargetType) => [conversion.Child],
            ScaIsNull test => [test.Child],
            ScaBetween between => Operands(between.IsNot ? LogicalBoolOp.Or : LogicalBoolOp.And, between),
            ScaInList list => Operands(list.IsNot ? LogicalBoolOp.And : LogicalBoolOp.Or, list),
            ScaLike like => like.Escape is { } escape ? [like.Column, like.Pattern, escape] : [like.Column, like.Pattern],
            ScaCase conditional => CaseOperands(conditional),
            ScaIntrinsic intrinsic when IsPushableIntrinsic(intrinsic, colRefs) => intrinsic.Arguments.AsEnumerable(),
            _ => null,
        };
        if (children is null)
        {
            return false;
        }

        foreach (var child in children)
        {
            if (!CanPush(child, colRefs, ref visited))
            {
                return false;
            }
        }

        return true;
    }

    private static IEnumerable<ScalarOp> Operands(LogicalBoolOp connective, ScalarOp op) => op switch
    {
        ScaLogical logical when logical.Operator == connective => logical.Children.SelectMany(child => Operands(connective, child)),
        ScaInList list when list.IsNot == (connective == LogicalBoolOp.And) => list.Values.Select(value =>
            new ScaComp(list.IsNot ? ComparisonOperator.NotEqual : ComparisonOperator.Equal, list.Column, value)),
        ScaBetween between when between.IsNot == (connective == LogicalBoolOp.Or) =>
        [
            new ScaComp(between.IsNot ? ComparisonOperator.LessThan : ComparisonOperator.GreaterThanOrEqual, between.Column, between.Low),
            new ScaComp(between.IsNot ? ComparisonOperator.GreaterThan : ComparisonOperator.LessThanOrEqual, between.Column, between.High),
        ],
        _ => [op],
    };

    private static IEnumerable<ScalarOp> CaseOperands(ScaCase conditional)
    {
        var operands = conditional.Branches.SelectMany(branch => new[] { branch.When, branch.Then });
        return conditional.Else is { } fallback ? operands.Append(fallback) : operands;
    }

    private static bool IsPushableIntrinsic(ScaIntrinsic intrinsic, ColRefTable colRefs) =>
        (PushableBuiltins.Contains(intrinsic.FunctionName) || IsConditional(intrinsic.FunctionName))
        && IsPushableType(ScalarTypeBinder.InferType(intrinsic, colRefs));

    private static bool IsConditional(string functionName) =>
        functionName.Equals("COALESCE", StringComparison.OrdinalIgnoreCase)
        || functionName.Equals("NULLIF", StringComparison.OrdinalIgnoreCase)
        || functionName.Equals("IIF", StringComparison.OrdinalIgnoreCase);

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
