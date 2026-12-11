using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Ir;

public enum LogicalBoolOp
{
    And,
    Or,
    Not,
}

public enum SubqueryKind
{
    Scalar,
    Exists,
    NotExists,
    In,
    NotIn,
}

public abstract record ScalarOp
{
    public abstract ColRefSet UsedColRefs();

    public virtual bool IsNullRejecting(ColRefId colRef) => false;

    public static IEnumerable<ScalarOp> FlattenConjuncts(ScalarOp predicate)
    {
        if (predicate is ScaLogical { Operator: LogicalBoolOp.And } andOp)
        {
            foreach (var child in andOp.Children)
            {
                foreach (var leaf in FlattenConjuncts(child))
                {
                    yield return leaf;
                }
            }

            yield break;
        }

        yield return predicate;
    }

    public static void CollectConjuncts(ScalarOp predicate, List<ScalarOp> output)
    {
        if (predicate is ScaLogical { Operator: LogicalBoolOp.And } andOp)
        {
            foreach (var child in andOp.Children)
            {
                CollectConjuncts(child, output);
            }

            return;
        }

        output.Add(predicate);
    }

    public static ComparisonOperator FlipComparison(ComparisonOperator op) => op switch
    {
        ComparisonOperator.LessThan => ComparisonOperator.GreaterThan,
        ComparisonOperator.LessThanOrEqual => ComparisonOperator.GreaterThanOrEqual,
        ComparisonOperator.GreaterThan => ComparisonOperator.LessThan,
        ComparisonOperator.GreaterThanOrEqual => ComparisonOperator.LessThanOrEqual,
        _ => op,
    };
}

public sealed record ScaColRef(ColRefId ColRef) : ScalarOp
{
    public override ColRefSet UsedColRefs() => ColRefSet.Singleton(ColRef);

    public override bool IsNullRejecting(ColRefId colRef) => ColRef == colRef;
}

public sealed record ScaConst(object? Value, SqlType? Type, bool IsNull) : ScalarOp
{
    public override ColRefSet UsedColRefs() => ColRefSet.Empty;
}

public sealed record ScaParam(string Name, SqlType? Type) : ScalarOp
{
    public override ColRefSet UsedColRefs() => ColRefSet.Empty;
}

public sealed record ScaConvert(ScalarOp Child, SqlType TargetType, bool IsImplicit) : ScalarOp
{
    public override ColRefSet UsedColRefs() => Child.UsedColRefs();

    public override bool IsNullRejecting(ColRefId colRef) => Child.IsNullRejecting(colRef);
}

public sealed record ScaComp(
    ComparisonOperator Operator,
    ScalarOp Left,
    ScalarOp Right,
    bool IsNullSafe = false) : ScalarOp
{
    public override ColRefSet UsedColRefs() => Left.UsedColRefs().Union(Right.UsedColRefs());

    public override bool IsNullRejecting(ColRefId colRef)
    {
        if (!IsNullSafe)
        {
            return Left.IsNullRejecting(colRef) || Right.IsNullRejecting(colRef);
        }

        if (Operator == ComparisonOperator.Equal)
        {
            if (Left.IsNullRejecting(colRef) && Right is ScaConst { IsNull: false })
            {
                return true;
            }

            if (Right.IsNullRejecting(colRef) && Left is ScaConst { IsNull: false })
            {
                return true;
            }
        }

        return false;
    }
}

public sealed record ScaIsNull(ScalarOp Child, bool IsNotNull) : ScalarOp
{
    public override ColRefSet UsedColRefs() => Child.UsedColRefs();

    public override bool IsNullRejecting(ColRefId colRef) => IsNotNull && Child.IsNullRejecting(colRef);
}

public sealed record ScaLogical(LogicalBoolOp Operator, EquatableList<ScalarOp> Children) : ScalarOp
{
    public override ColRefSet UsedColRefs()
    {
        var result = ColRefSet.Empty;
        foreach (var child in Children)
        {
            result = result.Union(child.UsedColRefs());
        }

        return result;
    }

    public override bool IsNullRejecting(ColRefId colRef) => Operator switch
    {
        LogicalBoolOp.And => Children.Any(c => c.IsNullRejecting(colRef)),
        LogicalBoolOp.Or => Children.Count > 0 && Children.All(c => c.IsNullRejecting(colRef)),
        LogicalBoolOp.Not when Children.Count == 1 => IsNegatedNullRejecting(Children[0], colRef),
        _ => false,
    };

    private static bool IsNegatedNullRejecting(ScalarOp inner, ColRefId colRef) => inner switch
    {
        ScaIsNull { IsNotNull: false } isNull => isNull.Child.IsNullRejecting(colRef),
        ScaComp { IsNullSafe: false } cmp => cmp.Left.IsNullRejecting(colRef) || cmp.Right.IsNullRejecting(colRef),
        ScaComp { IsNullSafe: true, Operator: ComparisonOperator.Equal } cmp =>
            (cmp.Left.IsNullRejecting(colRef) && cmp.Right is ScaConst { IsNull: true })
            || (cmp.Right.IsNullRejecting(colRef) && cmp.Left is ScaConst { IsNull: true }),
        ScaInList inList => inList.IsNullRejecting(colRef),
        ScaSubquery { Kind: SubqueryKind.NotIn, LeftExpr: { } le } => le.IsNullRejecting(colRef),
        ScaLike like => like.IsNullRejecting(colRef),
        ScaBetween btw => btw.IsNullRejecting(colRef),
        ScaLogical { Operator: LogicalBoolOp.Not, Children: [var inner2] } => inner2.IsNullRejecting(colRef),
        ScaLogical { Operator: LogicalBoolOp.Or } orOp => orOp.Children.Any(c => IsNegatedNullRejecting(c, colRef)),
        ScaLogical { Operator: LogicalBoolOp.And } andOp => andOp.Children.Count > 0 && andOp.Children.All(c => IsNegatedNullRejecting(c, colRef)),
        _ => false,
    };
}

public sealed record ScaArithmetic(string Operator, ScalarOp Left, ScalarOp Right) : ScalarOp
{
    public override ColRefSet UsedColRefs() => Left.UsedColRefs().Union(Right.UsedColRefs());

    public override bool IsNullRejecting(ColRefId colRef) =>
        Left.IsNullRejecting(colRef) || Right.IsNullRejecting(colRef);
}

public sealed record ScaIntrinsic(
    string FunctionName,
    EquatableList<ScalarOp> Arguments,
    bool RejectsNullArguments = false) : ScalarOp
{
    public override ColRefSet UsedColRefs()
    {
        var result = ColRefSet.Empty;
        foreach (var arg in Arguments)
        {
            result = result.Union(arg.UsedColRefs());
        }

        return result;
    }

    public override bool IsNullRejecting(ColRefId colRef) =>
        RejectsNullArguments && Arguments.Any(a => a.IsNullRejecting(colRef));
}

public sealed record ScaCaseBranch(ScalarOp When, ScalarOp Then);

public sealed record ScaCase(EquatableList<ScaCaseBranch> Branches, ScalarOp? Else) : ScalarOp
{
    public override ColRefSet UsedColRefs()
    {
        var result = Else is not null ? Else.UsedColRefs() : ColRefSet.Empty;
        foreach (var branch in Branches)
        {
            result = result.Union(branch.When.UsedColRefs()).Union(branch.Then.UsedColRefs());
        }

        return result;
    }
}

public sealed record ScaAggFunc(string AggregateName, ScalarOp? Argument, bool IsDistinct) : ScalarOp
{
    public override ColRefSet UsedColRefs() => Argument is not null ? Argument.UsedColRefs() : ColRefSet.Empty;
}

public sealed record ScaCollate(ScalarOp Child, string CollationName) : ScalarOp
{
    public override ColRefSet UsedColRefs() => Child.UsedColRefs();

    public override bool IsNullRejecting(ColRefId colRef) => Child.IsNullRejecting(colRef);
}

public sealed record ScaInList(ScalarOp Column, EquatableList<ScalarOp> Values, bool IsNot) : ScalarOp
{
    public override ColRefSet UsedColRefs()
    {
        var result = Column.UsedColRefs();
        foreach (var val in Values)
        {
            result = result.Union(val.UsedColRefs());
        }

        return result;
    }

    public override bool IsNullRejecting(ColRefId colRef) =>
        Values.Count > 0 && Column.IsNullRejecting(colRef);
}

public sealed record ScaLike(ScalarOp Column, ScalarOp Pattern, bool IsNot) : ScalarOp
{
    public override ColRefSet UsedColRefs() => Column.UsedColRefs().Union(Pattern.UsedColRefs());

    public override bool IsNullRejecting(ColRefId colRef) => Column.IsNullRejecting(colRef);
}

public sealed record ScaBetween(ScalarOp Column, ScalarOp Low, ScalarOp High, bool IsNot) : ScalarOp
{
    public override ColRefSet UsedColRefs() =>
        Column.UsedColRefs().Union(Low.UsedColRefs()).Union(High.UsedColRefs());

    public override bool IsNullRejecting(ColRefId colRef) =>
        Column.IsNullRejecting(colRef) || (!IsNot && (Low.IsNullRejecting(colRef) || High.IsNullRejecting(colRef)));
}

public sealed record ScaSubquery(RelOp Subquery, SubqueryKind Kind, ScalarOp? LeftExpr = null) : ScalarOp
{
    public override ColRefSet UsedColRefs() => LeftExpr is not null ? LeftExpr.UsedColRefs() : ColRefSet.Empty;

    public override bool IsNullRejecting(ColRefId colRef) =>
        Kind == SubqueryKind.In && LeftExpr is not null && LeftExpr.IsNullRejecting(colRef);
}

public sealed record ScaUnsupported(string Reason, ColRefSet ReferencedCols) : ScalarOp
{
    public override ColRefSet UsedColRefs() => ReferencedCols;
}
