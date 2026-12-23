using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Algebrizer;

internal static class ImpliedConjuncts
{
    private sealed record Term(ScalarOp Conjunct, ColRefId Column, ComparisonOperator? Operator, object? Value);

    public static ScalarOp Drop(ScalarOp predicate, ColRefTable colRefs)
    {
        if (LiteralBindingScope.Current == LiteralBinding.SimpleParameterized)
        {
            return predicate;
        }

        var conjuncts = new List<ScalarOp>();
        ScalarOp.CollectConjuncts(predicate, conjuncts);
        var implied = new HashSet<ScalarOp>(ReferenceEqualityComparer.Instance);
        var columns = conjuncts
            .Select(conjunct => TermOf(conjunct, colRefs))
            .OfType<Term>()
            .GroupBy(static term => term.Column);
        foreach (var column in columns)
        {
            var terms = column.ToList();
            var type = colRefs.Get(column.Key).Type;
            for (var i = 0; i < terms.Count; i++)
            {
                if (IsImplied(terms, i, type))
                {
                    implied.Add(terms[i].Conjunct);
                }
            }
        }

        if (implied.Count == 0)
        {
            return predicate;
        }

        var remaining = conjuncts.Where(conjunct => !implied.Contains(conjunct)).ToList();
        return remaining.Count == 1
            ? remaining[0]
            : new ScaLogical(LogicalBoolOp.And, EquatableList.From(remaining));
    }

    private static bool IsImplied(List<Term> terms, int target, SqlType? type)
    {
        for (var other = 0; other < terms.Count; other++)
        {
            if (other != target
                && Implies(terms[other], terms[target], type)
                && (!Implies(terms[target], terms[other], type) || other < target))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Implies(Term held, Term claimed, SqlType? type)
    {
        if (claimed.Operator is not { } claim)
        {
            return held.Operator is not null;
        }

        if (held.Operator is not { } fact)
        {
            return false;
        }

        var order = Compare(held.Value, claimed.Value, type);
        return claim switch
        {
            ComparisonOperator.Equal => fact == ComparisonOperator.Equal && order == 0,
            ComparisonOperator.NotEqual => fact switch
            {
                ComparisonOperator.NotEqual => order == 0,
                ComparisonOperator.Equal => order != 0,
                ComparisonOperator.LessThan => order <= 0,
                ComparisonOperator.LessThanOrEqual => order < 0,
                ComparisonOperator.GreaterThan => order >= 0,
                ComparisonOperator.GreaterThanOrEqual => order > 0,
                _ => false,
            },
            ComparisonOperator.GreaterThan => fact switch
            {
                ComparisonOperator.GreaterThan => order >= 0,
                ComparisonOperator.GreaterThanOrEqual or ComparisonOperator.Equal => order > 0,
                _ => false,
            },
            ComparisonOperator.GreaterThanOrEqual =>
                fact is ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual or ComparisonOperator.Equal
                && order >= 0,
            ComparisonOperator.LessThan => fact switch
            {
                ComparisonOperator.LessThan => order <= 0,
                ComparisonOperator.LessThanOrEqual or ComparisonOperator.Equal => order < 0,
                _ => false,
            },
            ComparisonOperator.LessThanOrEqual =>
                fact is ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual or ComparisonOperator.Equal
                && order <= 0,
            _ => false,
        };
    }

    private static int Compare(object? left, object? right, SqlType? type)
    {
        if (left is string && right is string)
        {
            using var order = HistogramEvaluator.UseStringOrder(type);
            return HistogramEvaluator.CompareKeys(left, right);
        }

        return Convert.ToDecimal(left, System.Globalization.CultureInfo.InvariantCulture)
            .CompareTo(Convert.ToDecimal(right, System.Globalization.CultureInfo.InvariantCulture));
    }

    private static Term? TermOf(ScalarOp conjunct, ColRefTable colRefs) => conjunct switch
    {
        ScaComp { IsNullSafe: false, Left: ScaColRef column, Right: ScaConst { IsNull: false } constant } comparison
            when Comparable(colRefs.Get(column.ColRef).Type, constant.Value) =>
            new Term(conjunct, column.ColRef, comparison.Operator, constant.Value),
        ScaComp { IsNullSafe: false, Left: ScaConst { IsNull: false } constant, Right: ScaColRef column } comparison
            when Comparable(colRefs.Get(column.ColRef).Type, constant.Value) =>
            new Term(conjunct, column.ColRef, ScalarOp.FlipComparison(comparison.Operator), constant.Value),
        ScaIsNull { IsNotNull: true, Child: ScaColRef column } => new Term(conjunct, column.ColRef, null, null),
        _ => null,
    };

    private static bool Comparable(SqlType? type, object? value) => type is not null && type.Category switch
    {
        SqlTypeCategory.Bit or SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int
            or SqlTypeCategory.BigInt or SqlTypeCategory.SmallMoney or SqlTypeCategory.Money
            or SqlTypeCategory.Decimal or SqlTypeCategory.Real or SqlTypeCategory.Float =>
            value is byte or short or int or long or decimal,
        SqlTypeCategory.Char or SqlTypeCategory.VarChar =>
            value is string
            && EngineSqlSortOrder.SortKeyIdOf(type.Collation) is { } sortId
            && EngineSqlSortOrder.IsModelledKeyOrder(sortId),
        _ => false,
    };
}
