using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class ConstraintProperty
{
    private const int MaximumStartupNodes = 0x30;

    public ScalarOp? StartupPredicate(ColRefEquivalenceClasses equivalences, ColRefTable? colRefs = null)
    {
        ArgumentNullException.ThrowIfNull(equivalences);

        if (IsContradiction)
        {
            return null;
        }

        var predicates = new List<ScalarOp>();
        foreach (var (column, comparisons) in ComparisonsByClass(equivalences))
        {
            var domain = ClassDomain(equivalences.GetClass(column).ToList());
            if (!HasInterval(domain))
            {
                continue;
            }

            foreach (var comparison in comparisons)
            {
                ExtractStartup(domain, column, comparison, colRefs, predicates);
            }
        }

        if (predicates.Count == 0)
        {
            return null;
        }

        var result = Join(LogicalBoolOp.And, predicates);
        return CountNodes(result) > MaximumStartupNodes ? null : result;
    }

    private static void ExtractStartup(
        ConstraintDomain domain,
        ColRefId column,
        ConstComparison comparison,
        ColRefTable? colRefs,
        List<ScalarOp> output)
    {
        var intervals = domain.Intervals;
        var notNull = !domain.AllowsNull;
        var expr = comparison.Expr;
        if (intervals.Count == 0)
        {
            if (!notNull && comparison.Mask == EqualMask)
            {
                output.Add(new ScaIsNull(expr, IsNotNull: false));
            }

            return;
        }

        ScaComp Compare(ComparisonOperator op, ConstraintBound bound) =>
            new(op, expr, new ScaConst((object?)bound.NumericValue ?? bound.StringValue, colRefs?.Get(column).Type, IsNull: false));

        switch (comparison.Mask)
        {
            case EqualMask:
                ExtractFromIntervals(intervals, notNull, expr, Compare, output);
                break;
            case NotEqualMask:
                if (intervals is [var only] && IsSingleValued(only))
                {
                    output.Add(Compare(ComparisonOperator.NotEqual, only.Low));
                }

                break;
            case GreaterMask:
            case EqualMask | GreaterMask:
                var high = intervals[^1].High;
                if (!high.IsPositiveInfinity)
                {
                    var op = comparison.Mask != GreaterMask && high.IsInclusive
                        ? ComparisonOperator.LessThanOrEqual
                        : ComparisonOperator.LessThan;
                    output.Add(Compare(op, high));
                }

                break;
            case LessMask:
            case LessMask | EqualMask:
                var low = intervals[0].Low;
                if (!low.IsNegativeInfinity)
                {
                    var op = comparison.Mask != LessMask && low.IsInclusive
                        ? ComparisonOperator.GreaterThanOrEqual
                        : ComparisonOperator.GreaterThan;
                    output.Add(Compare(op, low));
                }

                break;
        }
    }

    private static void ExtractFromIntervals(
        IReadOnlyList<ConstraintInterval> intervals,
        bool notNull,
        ScalarOp expr,
        Func<ComparisonOperator, ConstraintBound, ScaComp> compare,
        List<ScalarOp> output)
    {
        var disjuncts = new List<ScalarOp>();
        if (!notNull)
        {
            disjuncts.Add(new ScaIsNull(expr, IsNotNull: false));
        }

        for (var i = 0; i < intervals.Count; i++)
        {
            var current = intervals[i];
            if (IsSingleValued(current))
            {
                disjuncts.Add(compare(ComparisonOperator.Equal, current.Low));
                continue;
            }

            var conjuncts = new List<ScalarOp>();
            if (!current.Low.IsNegativeInfinity)
            {
                var op = current.Low.IsInclusive ? ComparisonOperator.GreaterThanOrEqual : ComparisonOperator.GreaterThan;
                conjuncts.Add(compare(op, current.Low));
            }

            while (i + 1 < intervals.Count && IsSingleValuedHole(intervals[i], intervals[i + 1]))
            {
                conjuncts.Add(compare(ComparisonOperator.NotEqual, intervals[i].High));
                i++;
            }

            var high = intervals[i].High;
            if (!high.IsPositiveInfinity)
            {
                var op = high.IsInclusive ? ComparisonOperator.LessThanOrEqual : ComparisonOperator.LessThan;
                conjuncts.Add(compare(op, high));
            }

            disjuncts.Add(Join(LogicalBoolOp.And, conjuncts));
        }

        var disjunction = Join(LogicalBoolOp.Or, disjuncts);
        if (disjunction is ScaLogical { Operator: LogicalBoolOp.And } conjunction)
        {
            output.AddRange(conjunction.Children);
        }
        else if (disjunction is not ScaConst { IsNull: false, Value: true })
        {
            output.Add(disjunction);
        }
    }

    private static ScalarOp Join(LogicalBoolOp op, List<ScalarOp> children) => children.Count switch
    {
        0 => new ScaConst(op == LogicalBoolOp.And, null, IsNull: false),
        1 => children[0],
        _ => new ScaLogical(op, EquatableList.From(children)),
    };

    private static bool IsSingleValued(ConstraintInterval interval) =>
        !interval.Low.IsNegativeInfinity
        && !interval.High.IsPositiveInfinity
        && interval.Low.IsInclusive
        && interval.High.IsInclusive
        && interval.Low.CompareTo(interval.High) == 0;

    private static bool IsSingleValuedHole(ConstraintInterval current, ConstraintInterval next) =>
        !current.High.IsPositiveInfinity
        && !next.Low.IsNegativeInfinity
        && !current.High.IsInclusive
        && !next.Low.IsInclusive
        && current.High.CompareTo(next.Low) == 0;

    private static int CountNodes(ScalarOp op) => op switch
    {
        ScaComp comparison => 1 + CountNodes(comparison.Left) + CountNodes(comparison.Right),
        ScaIsNull isNull => 2 + CountNodes(isNull.Child),
        ScaLogical logical => 1 + logical.Children.Sum(CountNodes),
        ScaArithmetic arithmetic => 1 + CountNodes(arithmetic.Left) + CountNodes(arithmetic.Right),
        ScaConvert convert => 1 + CountNodes(convert.Child),
        ScaIntrinsic intrinsic => 1 + intrinsic.Arguments.Sum(CountNodes),
        _ => 1,
    };
}
