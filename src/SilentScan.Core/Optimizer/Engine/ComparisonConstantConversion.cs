using System.Data.SqlTypes;
using System.Globalization;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine;

public static class ComparisonConstantConversion
{
    private const string UnconvertibleConstantName = "@__unconvertible";

    private const int DateTimeMinimumYear = 1753;

    private const int DateTimeFractionDigits = 3;

    private const int MoneyScale = 4;

    private static readonly DateTime BaseDate = new(1900, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

    private static readonly DateTime SmallDateTimeMaximum = new(2079, 6, 6, 23, 59, 0, DateTimeKind.Unspecified);

    public static RelOp Apply(RelOp root, ColRefTable colRefs, bool trivialPlanDisabled = false)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(colRefs);

        var fullOptimization = trivialPlanDisabled
            || HasJoin(root)
            || TrivialPlanEligibility.Evaluate(root, colRefs, StringComparer.OrdinalIgnoreCase) == TrivialPlanVerdict.NotEligible;
        return ConvertTree(root, colRefs, fullOptimization);
    }

    private static bool HasJoin(RelOp op) => op switch
    {
        RelJoin => true,
        RelSelect select => HasJoin(select.Child),
        RelProject project => HasJoin(project.Child),
        RelGroupBy group => HasJoin(group.Child),
        RelSort sort => HasJoin(sort.Child),
        RelSequenceProject sequence => HasJoin(sequence.Child),
        RelTop top => HasJoin(top.Child),
        RelUnionAll union => HasJoin(union.Left) || HasJoin(union.Right),
        RelSpool spool => HasJoin(spool.Child),
        _ => false,
    };

    private static bool IsAboveGroupBy(RelOp op) => op switch
    {
        RelGroupBy { GroupByCols.Count: > 0 } => true,
        RelSelect select => IsAboveGroupBy(select.Child),
        RelProject project => IsAboveGroupBy(project.Child),
        _ => false,
    };

    private static ScalarOp Filter(ScalarOp predicate, ColRefTable colRefs, bool joined)
    {
        var converted = Apply(predicate, colRefs);
        return joined ? UseMeasuredDensity(converted) : converted;
    }

    private static ScalarOp UseMeasuredDensity(ScalarOp predicate) => predicate switch
    {
        ScaLogical logical => logical with { Children = EquatableList.From(logical.Children.Select(UseMeasuredDensity)) },
        ScaComp { Operator: ComparisonOperator.Equal, Left: ScaConvert { Child: ScaColRef } convert, Right: ScaConst } comparison =>
            comparison with { Left = convert with { MeasuredDensity = true } },
        ScaComp { Operator: ComparisonOperator.Equal, Left: ScaIntrinsic function, Right: ScaConst } comparison =>
            comparison with { Left = function with { MeasuredDensity = true } },
        ScaComp { Operator: ComparisonOperator.Equal, Left: ScaConst, Right: ScaIntrinsic function } comparison =>
            comparison with { Right = function with { MeasuredDensity = true } },
        _ => predicate,
    };

    private static RelOp ConvertTree(RelOp root, ColRefTable colRefs, bool joined) =>
        root switch
        {
            RelSelect select => select with { Child = ConvertTree(select.Child, colRefs, joined), Predicate = Filter(select.Predicate, colRefs, joined || IsAboveGroupBy(select.Child)) },
            RelJoin join => join with
            {
                Left = ConvertTree(join.Left, colRefs, joined),
                Right = ConvertTree(join.Right, colRefs, joined),
                ResidualPredicate = join.ResidualPredicate is null ? null : Filter(join.ResidualPredicate, colRefs, joined),
            },
            RelProject project => project with { Child = ConvertTree(project.Child, colRefs, joined) },
            RelGroupBy group => group with { Child = ConvertTree(group.Child, colRefs, joined) },
            RelSort sort => sort with { Child = ConvertTree(sort.Child, colRefs, joined) },
            RelSequenceProject sequence => sequence with { Child = ConvertTree(sequence.Child, colRefs, joined) },
            RelTop top => top with { Child = ConvertTree(top.Child, colRefs, joined) },
            RelUnionAll union => union with { Left = ConvertTree(union.Left, colRefs, joined), Right = ConvertTree(union.Right, colRefs, joined) },
            RelSpool spool => spool with { Child = ConvertTree(spool.Child, colRefs, joined) },
            _ => root,
        };

    public static ScalarOp Apply(ScalarOp predicate, ColRefTable colRefs)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(colRefs);

        return predicate switch
        {
            ScaLogical { Operator: LogicalBoolOp.Or } or => UseMeasuredDensity(
                or with { Children = EquatableList.From(or.Children.Select(child => Apply(child, colRefs))) }),
            ScaLogical logical => logical with { Children = EquatableList.From(logical.Children.Select(child => Apply(child, colRefs))) },
            ScaCase branches => branches with
            {
                Branches = EquatableList.From(branches.Branches.Select(branch => branch with { When = Apply(branch.When, colRefs) })),
            },
            ScaComp comparison => Comparison(comparison, colRefs),
            ScaBetween between => Between(between, colRefs),
            ScaInList list => InList(list, colRefs),
            _ => predicate,
        };
    }

    private static ScaComp Comparison(ScaComp comparison, ColRefTable colRefs)
    {
        var left = FoldCall(FoldConversion(comparison.Left), colRefs);
        var right = FoldCall(FoldConversion(comparison.Right), colRefs);
        var folded = comparison with { Left = left, Right = right };
        var columnOnLeft = left is ScaColRef;
        if ((columnOnLeft ? left : right) is not ScaColRef column
            || (columnOnLeft ? right : left) is not { } other
            || other is not (ScaConst { IsNull: false } or ScaParam)
            || colRefs.Get(column.ColRef).Type is not { } columnType)
        {
            return folded;
        }

        if (ColumnConversionTarget(columnType, [other]) is { } target)
        {
            return new ScaComp(
                columnOnLeft ? comparison.Operator : ScalarOp.FlipComparison(comparison.Operator),
                new ScaConvert(column, target, IsImplicit: true),
                Operand(other, target),
                comparison.IsNullSafe);
        }

        if (other is not ScaConst constant)
        {
            return folded;
        }

        var converted = ToColumnType(constant, columnType);
        return columnOnLeft ? folded with { Right = converted } : folded with { Left = converted };
    }

    private static ScalarOp Between(ScaBetween between, ColRefTable colRefs)
    {
        var low = FoldCall(FoldConversion(between.Low), colRefs);
        var high = FoldCall(FoldConversion(between.High), colRefs);
        var folded = between with { Low = low, High = high };
        if (between.Column is not ScaColRef column || colRefs.Get(column.ColRef).Type is not { } columnType)
        {
            return folded;
        }

        if (ColumnConversionTarget(columnType, [low, high]) is { } target)
        {
            var wrapped = new ScaConvert(column, target, IsImplicit: true);
            var (lowOperator, highOperator, connective) = between.IsNot
                ? (ComparisonOperator.LessThan, ComparisonOperator.GreaterThan, LogicalBoolOp.Or)
                : (ComparisonOperator.GreaterThanOrEqual, ComparisonOperator.LessThanOrEqual, LogicalBoolOp.And);
            return new ScaLogical(
                connective,
                EquatableList.Of<ScalarOp>(
                    new ScaComp(lowOperator, wrapped, Operand(low, target)),
                    new ScaComp(highOperator, wrapped, Operand(high, target))));
        }

        return folded with { Low = Operand(low, columnType), High = Operand(high, columnType) };
    }

    private static ScalarOp InList(ScaInList list, ColRefTable colRefs)
    {
        var values = list.Values.Select(value => FoldCall(FoldConversion(value), colRefs)).ToList();
        var folded = list with { Values = EquatableList.From(values) };
        if (list.Column is not ScaColRef column || colRefs.Get(column.ColRef).Type is not { } columnType)
        {
            return folded;
        }

        if (ColumnConversionTarget(columnType, values) is { } target)
        {
            var wrapped = new ScaConvert(column, target, IsImplicit: true);
            var comparisonOperator = list.IsNot ? ComparisonOperator.NotEqual : ComparisonOperator.Equal;
            var comparisons = values
                .Select(value => (ScalarOp)new ScaComp(comparisonOperator, wrapped, Operand(value, target)))
                .ToList();
            if (comparisons.Count == 1)
            {
                return comparisons[0];
            }

            var combined = new ScaLogical(list.IsNot ? LogicalBoolOp.And : LogicalBoolOp.Or, EquatableList.From(comparisons));
            return list.IsNot ? combined : UseMeasuredDensity(combined);
        }

        return folded with { Values = EquatableList.From(values.Select(value => Operand(value, columnType))) };
    }

    private static ScalarOp Operand(ScalarOp operand, SqlType type) =>
        operand is ScaConst { IsNull: false } constant ? ToColumnType(constant, type) : operand;

    private static SqlType? ColumnConversionTarget(SqlType columnType, IEnumerable<ScalarOp> operands) =>
        columnType.IsStringFamily
            ? operands
                .Select(operand => operand switch
                {
                    ScaConst { IsNull: false, Type: { } constantType } => constantType,
                    ScaParam { Type: { } parameterType } => parameterType,
                    _ => null,
                })
                .Where(type => type is not null && HasHigherPrecedenceThanStrings(type))
                .OrderByDescending(type => Precedence(type!.Category))
                .FirstOrDefault()
            : null;

    private static bool HasHigherPrecedenceThanStrings(SqlType type) =>
        type.IsNumericFamily || type.IsDateTimeFamily || type.Category is SqlTypeCategory.Bit or SqlTypeCategory.UniqueIdentifier;

    private static int Precedence(SqlTypeCategory category) => category switch
    {
        SqlTypeCategory.DateTimeOffset => 17,
        SqlTypeCategory.DateTime2 => 16,
        SqlTypeCategory.DateTime => 15,
        SqlTypeCategory.SmallDateTime => 14,
        SqlTypeCategory.Date => 13,
        SqlTypeCategory.Time => 12,
        SqlTypeCategory.Float => 11,
        SqlTypeCategory.Real => 10,
        SqlTypeCategory.Decimal => 9,
        SqlTypeCategory.Money => 8,
        SqlTypeCategory.SmallMoney => 7,
        SqlTypeCategory.BigInt => 6,
        SqlTypeCategory.Int => 5,
        SqlTypeCategory.SmallInt => 4,
        SqlTypeCategory.TinyInt => 3,
        SqlTypeCategory.Bit => 2,
        _ => 1,
    };

    private static ScalarOp FoldCall(ScalarOp operand, ColRefTable colRefs) =>
        operand is ScaIntrinsic call
        && IntrinsicEvaluator.Constant(call, colRefs) is { } value
        && ScalarTypeBinder.InferType(call, colRefs) is { } type
        && (type.IsNumericFamily || type.IsDateTimeFamily)
            ? new ScaConst(value, type, false)
            : operand;

    private static ScalarOp FoldConversion(ScalarOp operand)
    {
        if (operand is not ScaConvert { IsImplicit: false, Child: ScaConst { IsNull: false, Value: { } value } source } convert
            || convert.DeclarationError != 0
            || convert.TargetType.IsStringFamily
            || (convert.Flavor is { } flavor && flavor != "TRY"))
        {
            return operand;
        }

        var target = convert.TargetType;
        var textual = value is string && source.Type is not null;
        if (!textual && !(IsNumber(value) && (target.IsNumericFamily || target.Category == SqlTypeCategory.Bit)))
        {
            return operand;
        }

        var converted = textual ? FromText((string)value, target) : FromNumber(value, target, truncate: true);
        if (converted is not null)
        {
            return new ScaConst(converted, target, false);
        }

        return convert.Flavor == "TRY" && IsSupportedTarget(target.Category) ? new ScaConst(null, target, true) : operand;
    }

    internal static ScalarOp ToColumnType(ScaConst constant, SqlType columnType)
    {
        if (constant.Value is not { } value || constant.Type is not { } sourceType || !IsSupportedTarget(columnType.Category))
        {
            return constant;
        }

        if (value is string text)
        {
            if (sourceType.Category is SqlTypeCategory.Binary or SqlTypeCategory.VarBinary)
            {
                return constant;
            }

            return FromText(text, columnType) is { } parsed
                ? new ScaConst(parsed, columnType, false)
                : new ScaParam(UnconvertibleConstantName, columnType);
        }

        if (IsNumber(value)
            && (columnType.Category is SqlTypeCategory.Bit or SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime))
        {
            return FromNumber(value, columnType, truncate: false) is { } number
                ? new ScaConst(number, columnType, false)
                : new ScaParam(UnconvertibleConstantName, columnType);
        }

        return constant;
    }

    private static bool IsNumber(object value) => value is byte or short or int or long or decimal or float or double;

    private static bool IsSupportedTarget(SqlTypeCategory category) => category is SqlTypeCategory.Date or SqlTypeCategory.Time
        or SqlTypeCategory.SmallDateTime or SqlTypeCategory.DateTime or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset
        or SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt
        or SqlTypeCategory.Bit or SqlTypeCategory.Decimal or SqlTypeCategory.Money or SqlTypeCategory.SmallMoney
        or SqlTypeCategory.Real or SqlTypeCategory.Float or SqlTypeCategory.UniqueIdentifier;

    private static object? FromNumber(object value, SqlType type, bool truncate)
    {
        var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
        switch (type.Category)
        {
            case SqlTypeCategory.Bit:
                return number != 0.0;
            case SqlTypeCategory.Float:
                return number;
            case SqlTypeCategory.Real:
                return (float)number;
            case SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime:
                var days = (BaseDate - new DateTime(DateTimeMinimumYear, 1, 1, 0, 0, 0, DateTimeKind.Unspecified)).Days;
                return number >= -days && number < (DateTime.MaxValue - BaseDate).Days
                    ? Temporal(type, BaseDate.AddDays(number))
                    : null;
            default:
                if (number is > (double)long.MaxValue or < long.MinValue)
                {
                    return null;
                }

                var exact = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                if (truncate && type.Category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt)
                {
                    exact = decimal.Truncate(exact);
                }

                return Exact(exact, type);
        }
    }

    private static object? Exact(decimal value, SqlType type) => type.Category switch
    {
        SqlTypeCategory.TinyInt => (object?)Whole(value, byte.MinValue, byte.MaxValue),
        SqlTypeCategory.SmallInt => Whole(value, short.MinValue, short.MaxValue),
        SqlTypeCategory.Int => Whole(value, int.MinValue, int.MaxValue),
        SqlTypeCategory.BigInt => Whole(value, long.MinValue, long.MaxValue),
        SqlTypeCategory.Money or SqlTypeCategory.SmallMoney => Math.Round(value, MoneyScale, MidpointRounding.AwayFromZero),
        _ => Scaled(value, type),
    };

    private static long? Whole(decimal value, long minimum, long maximum) =>
        value >= minimum && value <= maximum ? (long)value : null;

    private static decimal? Scaled(decimal value, SqlType type)
    {
        var precision = type.Precision ?? SqlType.DefaultDecimalPrecision;
        var scale = type.Scale ?? 0;
        var rounded = Math.Round(value, Math.Min(scale, 28), MidpointRounding.AwayFromZero);
        var whole = precision - scale;
        return whole < 29 && Math.Abs(decimal.Truncate(rounded)) >= PowerOfTen(Math.Max(0, whole)) ? null : rounded;
    }

    private static decimal PowerOfTen(int exponent)
    {
        var result = 1m;
        for (var i = 0; i < exponent; i++)
        {
            result *= 10m;
        }

        return result;
    }

    private static object? FromText(string text, SqlType type)
    {
        var trimmed = text.Trim();
        switch (type.Category)
        {
            case SqlTypeCategory.Date or SqlTypeCategory.Time or SqlTypeCategory.SmallDateTime or SqlTypeCategory.DateTime
                or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset:
                return TemporalFromText(trimmed, type);
            case SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt:
                if (trimmed.Length == 0)
                {
                    return 0L;
                }

                return long.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole)
                    ? Exact(whole, type)
                    : null;
            case SqlTypeCategory.Bit:
                if (bool.TryParse(trimmed, out var flag))
                {
                    return flag;
                }

                if (trimmed.Length == 0)
                {
                    return false;
                }

                return long.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var bit)
                    ? bit != 0
                    : null;
            case SqlTypeCategory.Decimal:
                return decimal.TryParse(trimmed, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var exact)
                    ? Exact(exact, type)
                    : null;
            case SqlTypeCategory.Money or SqlTypeCategory.SmallMoney:
                return decimal.TryParse(trimmed.Replace("$", string.Empty, StringComparison.Ordinal), NumberStyles.Number, CultureInfo.InvariantCulture, out var money)
                    ? Exact(money, type)
                    : null;
            case SqlTypeCategory.Float:
                return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var approximate) ? approximate : null;
            case SqlTypeCategory.Real:
                return float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var single) ? single : null;
            case SqlTypeCategory.UniqueIdentifier:
                return Guid.TryParse(trimmed, out var identifier) ? identifier : null;
            default:
                return null;
        }
    }

    private static object? TemporalFromText(string text, SqlType type)
    {
        if (type.Category is SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime && FractionDigits(text) > DateTimeFractionDigits)
        {
            return null;
        }

        var clock = IsYearOnly(text) && type.Category is SqlTypeCategory.Date or SqlTypeCategory.DateTime or SqlTypeCategory.DateTime2
            ? text + "0101"
            : text;
        if (TemporalConstant.TryCreate(type, text.Length == 0 ? BaseDate : clock) is not { } constant)
        {
            return null;
        }

        if (type.Category == SqlTypeCategory.DateTimeOffset)
        {
            return new DateTimeOffset(constant.Ticks, TimeSpan.Zero);
        }

        if (type.Category == SqlTypeCategory.Time)
        {
            return TimeSpan.FromTicks(constant.Ticks % TimeSpan.TicksPerDay);
        }

        var moment = new DateTime(constant.Ticks, DateTimeKind.Unspecified);
        if (moment.Date == DateTime.MinValue)
        {
            moment = BaseDate + moment.TimeOfDay;
        }

        return InRange(moment, type.Category);
    }

    private static bool IsYearOnly(string text) => text.Length == 4 && text.All(char.IsAsciiDigit);

    private static object? Temporal(SqlType type, DateTime moment) =>
        TemporalConstant.TryCreate(type, moment) is { } constant
            ? InRange(new DateTime(constant.Ticks, DateTimeKind.Unspecified), type.Category)
            : null;

    private static object? InRange(DateTime moment, SqlTypeCategory category) => category switch
    {
        SqlTypeCategory.DateTime => moment.Year >= DateTimeMinimumYear ? new SqlDateTime(moment).Value : null,
        SqlTypeCategory.SmallDateTime => moment >= BaseDate && moment <= SmallDateTimeMaximum ? moment : null,
        _ => moment,
    };

    private static int FractionDigits(string text)
    {
        var point = text.LastIndexOf('.');
        if (point < 0 || !text.Contains(':', StringComparison.Ordinal))
        {
            return 0;
        }

        return text.Skip(point + 1).TakeWhile(char.IsAsciiDigit).Count();
    }
}
