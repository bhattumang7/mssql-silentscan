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
    public const int UnknownClassNo = -1;

    public virtual int ClassNo => UnknownClassNo;

    public ColRefSet UsedColRefs() => CollectColRefsCore(this, includeAgg: true);

    internal ColRefSet UsedNonAggColRefs() => CollectColRefsCore(this, includeAgg: false);

    public virtual bool IsNullRejecting(ColRefId colRef) => false;

    internal static ColRefSet CollectRelOuterRefs(RelOp op) => DeriveRelScopeRefs(op).OuterRefs;

    private static ColRefSet CollectColRefsCore(ScalarOp op, bool includeAgg)
    {
        switch (op)
        {
            case ScaColRef c:
                return ColRefSet.Singleton(c.ColRef);
            case ScaConst or ScaParam:
                return ColRefSet.Empty;
            case ScaConvert cv:
                return CollectColRefsCore(cv.Child, includeAgg);
            case ScaComp cmp:
                return CollectColRefsCore(cmp.Left, includeAgg).Union(CollectColRefsCore(cmp.Right, includeAgg));
            case ScaIsNull isn:
                return CollectColRefsCore(isn.Child, includeAgg);
            case ScaLogical l:
                return UnionColRefs(l.Children, includeAgg);
            case ScaArithmetic a:
                return CollectColRefsCore(a.Left, includeAgg).Union(CollectColRefsCore(a.Right, includeAgg));
            case ScaIntrinsic f:
                return UnionColRefs(f.Arguments, includeAgg);
            case ScaCase cs:
            {
                var result = cs.Else is not null ? CollectColRefsCore(cs.Else, includeAgg) : ColRefSet.Empty;
                foreach (var branch in cs.Branches)
                {
                    result = result
                        .Union(CollectColRefsCore(branch.When, includeAgg))
                        .Union(CollectColRefsCore(branch.Then, includeAgg));
                }

                return result;
            }
            case ScaAggFunc agg:
                return includeAgg && agg.Argument is not null
                    ? CollectColRefsCore(agg.Argument, includeAgg: true)
                    : ColRefSet.Empty;
            case ScaCollate col:
                return CollectColRefsCore(col.Child, includeAgg);
            case ScaInList inList:
                return CollectColRefsCore(inList.Column, includeAgg).Union(UnionColRefs(inList.Values, includeAgg));
            case ScaLike lk:
                return CollectColRefsCore(lk.Column, includeAgg).Union(CollectColRefsCore(lk.Pattern, includeAgg));
            case ScaBetween btw:
                return CollectColRefsCore(btw.Column, includeAgg)
                    .Union(CollectColRefsCore(btw.Low, includeAgg))
                    .Union(CollectColRefsCore(btw.High, includeAgg));
            case ScaSubquery sub:
                return (sub.LeftExpr is not null ? CollectColRefsCore(sub.LeftExpr, includeAgg) : ColRefSet.Empty)
                    .Union(CollectRelOuterRefs(sub.Subquery));
            case ScaUnsupported u:
                return u.ReferencedCols;
            default:
                return ColRefSet.Empty;
        }
    }

    private static ColRefSet UnionColRefs(IEnumerable<ScalarOp> ops, bool includeAgg)
    {
        var result = ColRefSet.Empty;
        foreach (var item in ops)
        {
            result = result.Union(CollectColRefsCore(item, includeAgg));
        }

        return result;
    }

    private static (ColRefSet OutputCols, ColRefSet OuterRefs, ColRefSet AggChildCols) DeriveRelScopeRefs(RelOp op) => op switch
    {
        RelGet get => (ColRefSet.From(get.OutputCols), ColRefSet.Empty, ColRefSet.Empty),
        RelConstTableGet c => (ColRefSet.From(c.OutputCols), ColRefSet.Empty, ColRefSet.Empty),
        RelRecRef r => (ColRefSet.From(r.OutputCols), ColRefSet.Empty, ColRefSet.Empty),
        RelSelect sel => DeriveSelectRefs(DeriveRelScopeRefs(sel.Child), sel.Predicate),
        RelProject proj => DeriveProjectRefs(
            DeriveRelScopeRefs(proj.Child),
            ColRefSet.From(proj.OutputCols),
            proj.Assignments),
        RelJoin join => DeriveJoinRefs(
            DeriveRelScopeRefs(join.Left),
            DeriveRelScopeRefs(join.Right),
            join),
        RelGroupBy gb => DeriveGroupByRefs(DeriveRelScopeRefs(gb.Child), gb),
        RelSort sort => DeriveSortRefs(DeriveRelScopeRefs(sort.Child), sort.OrderBy),
        RelSequenceProject seq => DeriveSequenceProjectRefs(DeriveRelScopeRefs(seq.Child), seq),
        RelTop top => DeriveRelScopeRefs(top.Child),
        RelUnionAll u => (
            ColRefSet.From(u.ColumnMappings.Select(m => m.OutputCol)),
            DeriveRelScopeRefs(u.Left).OuterRefs.Union(DeriveRelScopeRefs(u.Right).OuterRefs),
            ColRefSet.Empty),
        RelSpool sp => (ColRefSet.From(sp.OutputCols), DeriveRelScopeRefs(sp.Child).OuterRefs, ColRefSet.Empty),
        _ => (ColRefSet.Empty, ColRefSet.Empty, ColRefSet.Empty),
    };

    private static (ColRefSet OutputCols, ColRefSet OuterRefs, ColRefSet AggChildCols) DeriveSelectRefs(
        (ColRefSet OutputCols, ColRefSet OuterRefs, ColRefSet AggChildCols) child,
        ScalarOp predicate)
    {
        var addedOuter = predicate.UsedOuterColRefs(child.OutputCols, child.AggChildCols);
        return (child.OutputCols, child.OuterRefs.Union(addedOuter), child.AggChildCols);
    }

    private static (ColRefSet OutputCols, ColRefSet OuterRefs, ColRefSet AggChildCols) DeriveProjectRefs(
        (ColRefSet OutputCols, ColRefSet OuterRefs, ColRefSet AggChildCols) child,
        ColRefSet outputCols,
        IReadOnlyList<ProjectAssignment> assignments)
    {
        var outer = child.OuterRefs;
        foreach (var assign in assignments)
        {
            outer = outer.Union(assign.Expression.UsedOuterColRefs(child.OutputCols, child.AggChildCols));
        }

        return (outputCols, outer, child.AggChildCols);
    }

    private static (ColRefSet OutputCols, ColRefSet OuterRefs, ColRefSet AggChildCols) DeriveJoinRefs(
        (ColRefSet OutputCols, ColRefSet OuterRefs, ColRefSet AggChildCols) left,
        (ColRefSet OutputCols, ColRefSet OuterRefs, ColRefSet AggChildCols) right,
        RelJoin join)
    {
        var outputCols = join.Kind switch
        {
            JoinKind.LeftSemi or JoinKind.LeftAntiSemi => left.OutputCols,
            JoinKind.RightSemi or JoinKind.RightAntiSemi => right.OutputCols,
            _ => left.OutputCols.Union(right.OutputCols),
        };
        var outer = left.OuterRefs.Union(join.IsApply ? right.OuterRefs.Except(left.OutputCols) : right.OuterRefs);
        foreach (var pred in join.Predicates)
        {
            if (!left.OutputCols.Contains(pred.LeftCol))
            {
                outer = outer.Add(pred.LeftCol);
            }

            if (!right.OutputCols.Contains(pred.RightCol))
            {
                outer = outer.Add(pred.RightCol);
            }
        }

        if (join.ResidualPredicate is not null)
        {
            var combined = left.OutputCols.Union(right.OutputCols);
            outer = outer.Union(join.ResidualPredicate.UsedColRefs().Except(combined));
        }

        return (outputCols, outer, ColRefSet.Empty);
    }

    private static (ColRefSet OutputCols, ColRefSet OuterRefs, ColRefSet AggChildCols) DeriveGroupByRefs(
        (ColRefSet OutputCols, ColRefSet OuterRefs, ColRefSet AggChildCols) child,
        RelGroupBy gb)
    {
        var gbCols = ColRefSet.From(gb.GroupByCols);
        var aggInputs = gb.AggInputCols is not null ? ColRefSet.From(gb.AggInputCols) : ColRefSet.Empty;
        var outer = child.OuterRefs
            .Union(gbCols.Except(child.OutputCols))
            .Union(aggInputs.Except(child.OutputCols));
        return (ColRefSet.From(gb.OutputCols), outer, child.OutputCols);
    }

    private static (ColRefSet OutputCols, ColRefSet OuterRefs, ColRefSet AggChildCols) DeriveSortRefs(
        (ColRefSet OutputCols, ColRefSet OuterRefs, ColRefSet AggChildCols) child,
        IReadOnlyList<ColRefSortKey> orderBy)
    {
        var outer = child.OuterRefs;
        foreach (var k in orderBy.Where(k => !child.OutputCols.Contains(k.ColRef) && !child.AggChildCols.Contains(k.ColRef)))
        {
            outer = outer.Add(k.ColRef);
        }

        return (child.OutputCols, outer, child.AggChildCols);
    }

    private static (ColRefSet OutputCols, ColRefSet OuterRefs, ColRefSet AggChildCols) DeriveSequenceProjectRefs(
        (ColRefSet OutputCols, ColRefSet OuterRefs, ColRefSet AggChildCols) child,
        RelSequenceProject seq)
    {
        var outer = child.OuterRefs;
        foreach (var col in seq.PartitionByCols.Where(col => !child.OutputCols.Contains(col) && !child.AggChildCols.Contains(col)))
        {
            outer = outer.Add(col);
        }

        foreach (var k in seq.OrderBy.Where(k => !child.OutputCols.Contains(k.ColRef) && !child.AggChildCols.Contains(k.ColRef)))
        {
            outer = outer.Add(k.ColRef);
        }

        return (ColRefSet.From(seq.OutputCols), outer, child.AggChildCols);
    }

    internal ColRefSet UsedOuterColRefs(ColRefSet childOutputs, ColRefSet aggChildOutputs)
    {
        if (aggChildOutputs.IsEmpty)
        {
            return UsedColRefs().Except(childOutputs);
        }

        var nonAgg = UsedNonAggColRefs().Except(childOutputs);
        var allAllowedForAgg = childOutputs.Union(aggChildOutputs);
        var aggOnly = UsedColRefs().Except(allAllowedForAgg);
        return nonAgg.Union(aggOnly);
    }

    public static IEnumerable<ScalarOp> FlattenDisjuncts(ScalarOp predicate) =>
        predicate is ScaLogical { Operator: LogicalBoolOp.Or } orOp
            ? orOp.Children.SelectMany(FlattenDisjuncts)
            : [predicate];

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
    public override int ClassNo => ScalarClassNo.Identifier;

    public override bool IsNullRejecting(ColRefId colRef) => ColRef == colRef;
}

public sealed record ScaConst(object? Value, SqlType? Type, bool IsNull) : ScalarOp
{
    public byte VariantTag { get; init; }

    public override int ClassNo => ScalarClassNo.Constant;
}

public sealed record ScaParam(string Name, SqlType? Type) : ScalarOp;

public sealed record ScaConvert(ScalarOp Child, SqlType TargetType, bool IsImplicit, string? Flavor = null) : ScalarOp
{
    public bool MeasuredDensity { get; init; }

    public int DeclarationError { get; init; }

    public override bool IsNullRejecting(ColRefId colRef) => Child.IsNullRejecting(colRef);
}

public sealed record ScaComp(
    ComparisonOperator Operator,
    ScalarOp Left,
    ScalarOp Right,
    bool IsNullSafe = false) : ScalarOp
{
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
    public override bool IsNullRejecting(ColRefId colRef) => IsNotNull && Child.IsNullRejecting(colRef);
}

public sealed record ScaLogical(LogicalBoolOp Operator, EquatableList<ScalarOp> Children) : ScalarOp
{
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
        ScaBetween btw => btw.IsBetweenNullRejecting(colRef, negated: !btw.IsNot),
        ScaCase cs => cs.IsNullRejecting(colRef),
        ScaLogical { Operator: LogicalBoolOp.Not, Children: [var inner2] } => inner2.IsNullRejecting(colRef),
        ScaLogical { Operator: LogicalBoolOp.Or } orOp => orOp.Children.Any(c => IsNegatedNullRejecting(c, colRef)),
        ScaLogical { Operator: LogicalBoolOp.And } andOp => andOp.Children.Count > 0 && andOp.Children.All(c => IsNegatedNullRejecting(c, colRef)),
        _ => false,
    };
}

public sealed record ScaArithmetic(string Operator, ScalarOp Left, ScalarOp Right) : ScalarOp
{
    public bool IsUnary { get; init; }

    public override bool IsNullRejecting(ColRefId colRef) =>
        Left.IsNullRejecting(colRef) || Right.IsNullRejecting(colRef);
}

public sealed record ScaIntrinsic(
    string FunctionName,
    EquatableList<ScalarOp> Arguments,
    bool RejectsNullArguments = false,
    SqlType? ExplicitReturnType = null) : ScalarOp
{
    public bool MeasuredDensity { get; init; }

    public override bool IsNullRejecting(ColRefId colRef) =>
        RejectsNullArguments && Arguments.Any(a => a.IsNullRejecting(colRef));
}

public sealed record ScaCaseBranch(ScalarOp When, ScalarOp Then);

public sealed record ScaCase(EquatableList<ScaCaseBranch> Branches, ScalarOp? Else) : ScalarOp
{
    public override bool IsNullRejecting(ColRefId colRef)
    {
        if (Branches.Count == 0)
        {
            return Else?.IsNullRejecting(colRef) ?? false;
        }

        var elseRejects = Else is null || Else.IsNullRejecting(colRef);
        for (var i = Branches.Count - 1; i >= 0; i--)
        {
            var branch = Branches[i];
            elseRejects = (branch.When.IsNullRejecting(colRef) || branch.Then.IsNullRejecting(colRef)) && elseRejects;
        }

        return elseRejects;
    }
}

public sealed record ScaAggFunc(string AggregateName, ScalarOp? Argument, bool IsDistinct) : ScalarOp
{
    public AggregateCall? Call { get; init; }
}

public sealed record ScaCollate(ScalarOp Child, string CollationName) : ScalarOp
{
    public override bool IsNullRejecting(ColRefId colRef) => Child.IsNullRejecting(colRef);
}

public sealed record ScaInList(ScalarOp Column, EquatableList<ScalarOp> Values, bool IsNot) : ScalarOp
{
    public override bool IsNullRejecting(ColRefId colRef) =>
        Values.Count > 0 && Column.IsNullRejecting(colRef);
}

public sealed record ScaLike(ScalarOp Column, ScalarOp Pattern, bool IsNot, ScalarOp? Escape = null) : ScalarOp
{
    public override bool IsNullRejecting(ColRefId colRef) => Column.IsNullRejecting(colRef);
}

public sealed record ScaBetween(ScalarOp Column, ScalarOp Low, ScalarOp High, bool IsNot) : ScalarOp
{
    public override bool IsNullRejecting(ColRefId colRef) => IsBetweenNullRejecting(colRef, negated: IsNot);

    internal bool IsBetweenNullRejecting(ColRefId colRef, bool negated) =>
        Column.IsNullRejecting(colRef)
        || (negated
            ? Low.IsNullRejecting(colRef) && High.IsNullRejecting(colRef)
            : Low.IsNullRejecting(colRef) || High.IsNullRejecting(colRef));
}

public sealed record ScaSubquery(RelOp Subquery, SubqueryKind Kind, ScalarOp? LeftExpr = null) : ScalarOp
{
    public override bool IsNullRejecting(ColRefId colRef) =>
        Kind == SubqueryKind.In && LeftExpr is not null && LeftExpr.IsNullRejecting(colRef);
}

public sealed record ScaUnsupported(string Reason, ColRefSet ReferencedCols) : ScalarOp
{
    public ScalarOp? ComplementOperand { get; init; }
}
