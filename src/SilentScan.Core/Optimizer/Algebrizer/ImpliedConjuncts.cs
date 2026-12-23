using System.Data.SqlTypes;
using System.Globalization;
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

        var order = Compare(held.Value!, claimed.Value!, type!);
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

    private static int Compare(object left, object right, SqlType type) => (left, right) switch
    {
        (decimal a, decimal b) => a.CompareTo(b),
        (double a, double b) => a.CompareTo(b),
        (float a, float b) => a.CompareTo(b),
        (long a, long b) => a.CompareTo(b),
        (byte[] a, byte[] b) => CompareBytes(a, b),
        (Guid a, Guid b) => new SqlGuid(a).CompareTo(new SqlGuid(b)),
        (string a, string b) when type.Category is SqlTypeCategory.NChar or SqlTypeCategory.NVarChar =>
            string.Compare(a, b, StringComparison.OrdinalIgnoreCase),
        _ => CompareInStringOrder(left, right, type),
    };

    private static int CompareInStringOrder(object left, object right, SqlType type)
    {
        using var order = HistogramEvaluator.UseStringOrder(type);
        return HistogramEvaluator.CompareKeys(left, right);
    }

    private static int CompareBytes(byte[] left, byte[] right)
    {
        var common = Math.Min(left.Length, right.Length);
        var order = left.AsSpan(0, common).SequenceCompareTo(right.AsSpan(0, common));
        if (order != 0 || left.Length == right.Length)
        {
            return order;
        }

        var longer = left.Length > right.Length ? left : right;
        if (!longer.AsSpan(common).ContainsAnyExcept((byte)0))
        {
            return 0;
        }

        return left.Length > right.Length ? 1 : -1;
    }

    private static Term? TermOf(ScalarOp conjunct, ColRefTable colRefs) => conjunct switch
    {
        ScaComp { IsNullSafe: false, Left: ScaColRef column, Right: ScaConst { IsNull: false } constant } comparison
            when KeyOf(colRefs.Get(column.ColRef).Type, constant) is { } key =>
            new Term(conjunct, column.ColRef, comparison.Operator, key),
        ScaComp { IsNullSafe: false, Left: ScaConst { IsNull: false } constant, Right: ScaColRef column } comparison
            when KeyOf(colRefs.Get(column.ColRef).Type, constant) is { } key =>
            new Term(conjunct, column.ColRef, ScalarOp.FlipComparison(comparison.Operator), key),
        ScaIsNull { IsNotNull: true, Child: ScaColRef column } => new Term(conjunct, column.ColRef, null, null),
        _ => null,
    };

    private static object? KeyOf(SqlType? type, ScaConst constant)
    {
        if (type is null || constant.Value is not { } value || constant.Type is { IsMax: true })
        {
            return null;
        }

        var source = constant.Type?.Category;
        return type.Category switch
        {
            SqlTypeCategory.Bit or SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int
                or SqlTypeCategory.BigInt or SqlTypeCategory.Decimal => ExactKey(value),
            SqlTypeCategory.Money or SqlTypeCategory.SmallMoney => MoneyKey(value),
            SqlTypeCategory.Float => FloatKey(value),
            SqlTypeCategory.Real => source is SqlTypeCategory.Float || FloatKey(value) is not double widened ? null : (float)widened,
            SqlTypeCategory.Date or SqlTypeCategory.Time or SqlTypeCategory.SmallDateTime or SqlTypeCategory.DateTime
                or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset => TemporalConstant.TryCreate(type, value)?.Ticks,
            SqlTypeCategory.Char or SqlTypeCategory.VarChar =>
                value is string
                && source is not (SqlTypeCategory.NChar or SqlTypeCategory.NVarChar)
                && EngineSqlSortOrder.SortKeyIdOf(type.Collation) is { } sortId
                && EngineSqlSortOrder.IsModelledKeyOrder(sortId)
                    ? value
                    : null,
            SqlTypeCategory.NChar or SqlTypeCategory.NVarChar =>
                value is string text && EngineSqlSortOrder.StringDomainOrderIsModelled(type, text) ? text : null,
            SqlTypeCategory.Binary or SqlTypeCategory.VarBinary => BinaryKey(value),
            SqlTypeCategory.UniqueIdentifier => value is string raw && Guid.TryParse(raw, out var parsed) ? parsed : null,
            _ => null,
        };
    }

    private static decimal? ExactKey(object value) => value is byte or short or int or long or decimal
        ? Convert.ToDecimal(value, CultureInfo.InvariantCulture)
        : null;

    private static decimal? MoneyKey(object value)
    {
        if (ExactKey(value) is { } exact)
        {
            return exact;
        }

        return value is string text
            && decimal.TryParse(text.TrimStart('$'), NumberStyles.Number, CultureInfo.InvariantCulture, out var money)
                ? Math.Round(money, 4, MidpointRounding.AwayFromZero)
                : null;
    }

    private static object? FloatKey(object value) => value switch
    {
        byte or short or int or long or decimal => Convert.ToDouble(value, CultureInfo.InvariantCulture),
        string text when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) => number,
        _ => null,
    };

    private static byte[]? BinaryKey(object value)
    {
        if (value is not string text || !text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var digits = text[2..];
        return Convert.FromHexString(digits.Length % 2 == 0 ? digits : "0" + digits);
    }
}
