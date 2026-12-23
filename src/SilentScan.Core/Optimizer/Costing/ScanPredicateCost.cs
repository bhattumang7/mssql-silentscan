using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Costing;

public static class ScanPredicateCost
{
    public static double? TryUnits(ScalarOp predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return TryUnits(0, predicate);
    }

    public static double? TryUnits(int columnComparisons, ScalarOp residual)
    {
        ArgumentNullException.ThrowIfNull(residual);
        var comparison = LoopJoinCostModel.ResidualPredicateUnits(1);
        return Join(Enumerable.Repeat((double?)comparison, columnComparisons).Concat(Terms(LogicalBoolOp.And, residual)).ToList());
    }

    public static double PerExecutionCpu(double rowsRead, double units) => rowsRead * (CostConstants.FilterBaseCpuPerRow + (units * CostConstants.PredicateExprCpuPerUnit));

    private static double? Join(List<double?> terms) =>
        terms.Count == 1 ? terms[0] : terms.Aggregate((double?)1.0, (sum, term) => sum + term);

    private static IEnumerable<double?> Terms(LogicalBoolOp connective, ScalarOp op) => op switch
    {
        ScaLogical logical when logical.Operator == connective => logical.Children.SelectMany(child => Terms(connective, child)),
        ScaInList inList when inList.IsNot == (connective == LogicalBoolOp.And) => inList.Values.Select(value => Node(inList.Column, value)),
        ScaBetween between when between.IsNot == (connective == LogicalBoolOp.Or) => [Node(between.Column, between.Low), Node(between.Column, between.High)],
        _ => [Units(op)],
    };

    private static double? Node(params ScalarOp[] children) =>
        children.Aggregate((double?)1.0, (sum, child) => sum + Units(child));

    private static double? Units(ScalarOp op) => op switch
    {
        ScaColRef or ScaConst or ScaParam => 1.0,
        ScaConvert { Child: ScaConst } => 1.0,
        ScaConvert convert => Node(convert.Child),
        ScaCollate collate => Node(collate.Child),
        ScaIsNull isNull => Node(isNull.Child) + 1.0,
        ScaComp comp => Node(comp.Left, comp.Right),
        ScaArithmetic arithmetic => Node(arithmetic.Left, arithmetic.Right),
        ScaLogical { Operator: LogicalBoolOp.Not } not => Negated(not.Children[0]),
        ScaLogical logical => Join(Terms(logical.Operator, logical).ToList()),
        ScaInList inList => Join(Terms(inList.IsNot ? LogicalBoolOp.And : LogicalBoolOp.Or, inList).ToList()),
        ScaBetween between => Join(Terms(between.IsNot ? LogicalBoolOp.Or : LogicalBoolOp.And, between).ToList()),
        ScaLike like => LikeUnits(like) + (like.IsNot ? 1.0 : 0.0),
        ScaCase branches => CaseUnits(branches),
        ScaIntrinsic intrinsic => IntrinsicUnits(intrinsic),
        _ => null,
    };

    private static double? Negated(ScalarOp op) => op switch
    {
        ScaComp or ScaLogical or ScaInList or ScaBetween or ScaIsNull => Units(op),
        ScaLike { IsNot: true } like => LikeUnits(like),
        _ => Node(op),
    };

    private static double? LikeUnits(ScaLike like) =>
        like.Escape is { } escape ? Node(like.Column, like.Pattern, escape) : Node(like.Column, like.Pattern);

    private static double? CaseUnits(ScaCase branches)
    {
        var units = branches.Else is { } other ? Units(other) : 1.0;
        foreach (var branch in branches.Branches)
        {
            units += Node(branch.When, branch.Then);
        }

        return units;
    }

    private static double? IntrinsicUnits(ScaIntrinsic intrinsic)
    {
        var arguments = intrinsic.Arguments.ToArray();
        if (intrinsic.FunctionName.Equals("NULLIF", StringComparison.OrdinalIgnoreCase))
        {
            return 2.0 + Node(arguments[0], arguments[1]) + Units(arguments[0]);
        }

        if (!intrinsic.FunctionName.Equals("COALESCE", StringComparison.OrdinalIgnoreCase))
        {
            return Node(arguments);
        }

        var units = Units(arguments[^1]);
        for (var i = arguments.Length - 2; i >= 0; i--)
        {
            units = 1.0 + Node(arguments[i]) + Units(arguments[i]) + units;
        }

        return units;
    }
}
