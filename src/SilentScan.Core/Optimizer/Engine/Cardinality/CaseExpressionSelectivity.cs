using System.Globalization;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static partial class CaseExpressionSelectivity
{
    private const double CardEpsilon = 1e-12;

    private static readonly string[] DateFormats = ["yyyyMMdd", "yyyy-MM-dd", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss"];

    private sealed record Conditional(IReadOnlyList<(ScalarOp When, ScalarOp Then)> Branches, ScalarOp Else);

    private sealed record Predicate(
        Func<ScalarOp, ScalarOp> OnColumn,
        Func<object?, bool> OnConstant,
        bool IsNullTest,
        IReadOnlyList<(ComparisonOperator Operator, object? Value)>? Terms = null);

    private sealed record Context(EngineStatsState Stats, ColRefTable ColRefs, CardinalityModelOptions Options, Predicate Predicate);

    public static bool TrySelectivity(
        EngineStatsState stats,
        ScalarOp predicate,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        if (predicate is ScaBetween between && IsConditional(between.Column) && !(options.Estimator == CardinalityEstimator.Legacy && IsIsNull(between.Column)))
        {
            return TryBetween(stats, between, colRefs, options, out selectivity);
        }

        if (options.Estimator == CardinalityEstimator.New
            && (TryConcatenated(stats, predicate, colRefs, options, out selectivity)
                || TryConcatenatedReplacement(stats, predicate, colRefs, options, out selectivity)))
        {
            return true;
        }

        if (options.Estimator == CardinalityEstimator.Legacy && TryLegacyHistogram(stats, predicate, colRefs, options, out selectivity))
        {
            return true;
        }

        if (Describe(predicate, colRefs) is not { } described)
        {
            return false;
        }

        var (expression, test) = described;
        var context = new Context(stats, colRefs, options, test);
        try
        {
            var computed = options.Estimator == CardinalityEstimator.Legacy
                ? Legacy(context, expression)
                : Current(context, expression);
            if (computed is not { } value)
            {
                return false;
            }

            selectivity = CardinalityConstants.ClampSelectivity(value);
            return true;
        }
        catch (UnmodeledEstimateException)
        {
            return false;
        }
    }

    private static bool TryBetween(
        EngineStatsState stats,
        ScaBetween between,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        var low = new ScaComp(between.IsNot ? ComparisonOperator.LessThan : ComparisonOperator.GreaterThanOrEqual, between.Column, between.Low, false);
        var high = new ScaComp(between.IsNot ? ComparisonOperator.GreaterThan : ComparisonOperator.LessThanOrEqual, between.Column, between.High, false);
        if (!TrySelectivity(stats, low, colRefs, options, out var fromLow) || !TrySelectivity(stats, high, colRefs, options, out var toHigh))
        {
            return false;
        }

        selectivity = between.IsNot
            ? FilterCardinalityEstimator.CombineOr([fromLow, toHigh], options)
            : FilterCardinalityEstimator.CombineAnd([fromLow, toHigh], options);
        return true;
    }

    private static (ScalarOp Expression, Predicate Test)? Describe(ScalarOp predicate, ColRefTable colRefs)
    {
        switch (predicate)
        {
            case ScaComp { IsNullSafe: false, Right: ScaConst { IsNull: false } right } comparison when IsConditional(comparison.Left):
                return (comparison.Left, Comparison(comparison.Operator, right, ComparedType(comparison.Left, colRefs)));
            case ScaComp { IsNullSafe: false, Left: ScaConst { IsNull: false } left } comparison when IsConditional(comparison.Right):
                return (comparison.Right, Comparison(ScalarOp.FlipComparison(comparison.Operator), left, ComparedType(comparison.Right, colRefs)));
            case ScaIsNull test when IsConditional(test.Child):
                return (test.Child, new Predicate(column => new ScaIsNull(column, test.IsNotNull), value => (value is null) != test.IsNotNull, !test.IsNotNull));
            case ScaInList list when IsConditional(list.Column) && list.Values.All(static value => value is ScaConst { IsNull: false }):
            {
                var type = ComparedType(list.Column, colRefs);
                var values = list.Values.Select(value => Typed((ScaConst)value, type)).ToList();
                return (list.Column, new Predicate(
                    column => new ScaInList(column, EquatableList.From<ScalarOp>(values), list.IsNot),
                    value => value is not null && values.Exists(item => Compare(value, item.Value!, type) == 0) != list.IsNot,
                    false));
            }

            case ScaBetween { Low: ScaConst { IsNull: false } low, High: ScaConst { IsNull: false } high } between when IsConditional(between.Column):
            {
                var type = ComparedType(between.Column, colRefs);
                var (from, to) = (Typed(low, type), Typed(high, type));
                return (between.Column, new Predicate(
                    column => new ScaBetween(column, from, to, between.IsNot),
                    value => value is not null && (Compare(value, from.Value!, type) >= 0 && Compare(value, to.Value!, type) <= 0) != between.IsNot,
                    false));
            }

            default:
                return null;
        }
    }

    private static bool IsIsNull(ScalarOp expression) =>
        expression is ScaIntrinsic function && function.FunctionName.Equals("ISNULL", StringComparison.OrdinalIgnoreCase);

    private static bool IsTemporal(SqlType? type) =>
        type is { Category: SqlTypeCategory.Date or SqlTypeCategory.SmallDateTime or SqlTypeCategory.DateTime or SqlTypeCategory.DateTime2 };

    private static ScaConst Typed(ScaConst constant, SqlType? type) =>
        constant.Value is string text && IsTemporal(type) && ToDate(text) is { } moment
            ? constant with { Value = moment, Type = type }
            : constant;

    private static ScalarOp Condition(Context context, ScalarOp condition) => condition switch
    {
        ScaComp { Left: ScaColRef column, Right: ScaConst constant } comparison =>
            comparison with { Right = Typed(constant, context.ColRefs.All[column.ColRef.Value].Type) },
        ScaComp { Left: ScaConst constant, Right: ScaColRef column } comparison =>
            comparison with { Left = Typed(constant, context.ColRefs.All[column.ColRef.Value].Type) },
        _ => condition,
    };

    private static SqlType? ComparedType(ScalarOp expression, ColRefTable colRefs) =>
        BranchColumnType(expression, colRefs) ?? ScalarTypeBinder.InferType(expression, colRefs);

    private static SqlType? BranchColumnType(ScalarOp expression, ColRefTable colRefs)
    {
        IEnumerable<ScalarOp> results = expression switch
        {
            ScaColRef => [],
            ScaCase searched => searched.Branches.Select(static branch => branch.Then).Concat(searched.Else is { } otherwise ? [otherwise] : []),
            ScaIntrinsic function when IsConditional(function) => function.FunctionName.ToUpperInvariant() switch
            {
                "IIF" => function.Arguments.Skip(1),
                "NULLIF" => function.Arguments.Take(1),
                _ => function.Arguments,
            },
            _ => [],
        };

        return expression is ScaColRef column
            ? colRefs.All[column.ColRef.Value].Type
            : results.Select(result => BranchColumnType(result, colRefs)).FirstOrDefault(static type => type is not null);
    }

    private static Predicate Comparison(ComparisonOperator operation, ScaConst literal, SqlType? type)
    {
        var constant = Typed(literal, type);
        return new Predicate(
            column => new ScaComp(operation, column, constant, false),
            value => value is not null && Holds(Compare(value, constant.Value!, type), operation),
            false,
            [(operation, constant.Value!)]);
    }

    private static bool Holds(int compared, ComparisonOperator operation) => operation switch
    {
        ComparisonOperator.Equal => compared == 0,
        ComparisonOperator.NotEqual => compared != 0,
        ComparisonOperator.LessThan => compared < 0,
        ComparisonOperator.LessThanOrEqual => compared <= 0,
        ComparisonOperator.GreaterThan => compared > 0,
        ComparisonOperator.GreaterThanOrEqual => compared >= 0,
        _ => throw new UnmodeledEstimateException("A comparison operator over a CASE expression is not modelled."),
    };

    private static int Compare(object left, object right, SqlType? type)
    {
        if (IsTemporal(type)
            && ToDate(left) is { } leftDate
            && ToDate(right) is { } rightDate)
        {
            return leftDate.CompareTo(rightDate);
        }

        if (ToNumber(left) is { } leftNumber && ToNumber(right) is { } rightNumber)
        {
            return leftNumber.CompareTo(rightNumber);
        }

        if (left is string plainLeft && right is string plainRight && type?.Collation is null)
        {
            if (string.Equals(plainLeft, plainRight, StringComparison.Ordinal))
            {
                return 0;
            }

            if (plainLeft.All(char.IsAsciiLetterOrDigit)
                && plainRight.All(char.IsAsciiLetterOrDigit)
                && !string.Equals(plainLeft, plainRight, StringComparison.OrdinalIgnoreCase))
            {
                return Math.Sign(string.Compare(plainLeft, plainRight, StringComparison.OrdinalIgnoreCase));
            }
        }

        if (left is string leftText && right is string rightText && type is { IsStringFamily: true })
        {
            return Math.Sign(EngineSqlSortOrder.CompareStrings(type, leftText, rightText));
        }

        throw new UnmodeledEstimateException("A constant of a CASE branch is compared through a conversion that is not modelled.");
    }

    private static decimal? ToNumber(object value) =>
        value is byte or short or int or long or decimal ? Convert.ToDecimal(value, CultureInfo.InvariantCulture) : null;

    private static DateTime? ToDate(object value) => value switch
    {
        DateTime moment => moment,
        DateOnly date => date.ToDateTime(TimeOnly.MinValue),
        string text when DateTime.TryParseExact(text, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) => parsed,
        _ => null,
    };

    private static bool IsConditional(ScalarOp expression) => expression switch
    {
        ScaCase => true,
        ScaIntrinsic function => function.FunctionName.ToUpperInvariant() switch
        {
            "ISNULL" or "NULLIF" => function.Arguments.Count == 2,
            "COALESCE" => function.Arguments.Count >= 2,
            "IIF" => function.Arguments.Count == 3,
            _ => false,
        },
        _ => false,
    };

    private static Conditional AsConditional(Context context, ScalarOp expression)
    {
        var missing = new ScaConst(null, null, true);
        switch (expression)
        {
            case ScaCase searched:
                return new Conditional(
                    [.. searched.Branches.Select(branch => (Condition(context, branch.When), branch.Then))],
                    searched.Else ?? missing);
            case ScaIntrinsic function:
            {
                var arguments = function.Arguments.ToList();
                return function.FunctionName.ToUpperInvariant() switch
                {
                    "ISNULL" => new Conditional([(new ScaIsNull(arguments[0], true), arguments[0])], Replacement(context, arguments)),
                    "IIF" => new Conditional([(Condition(context, arguments[0]), arguments[1])], arguments[2]),
                    "NULLIF" => new Conditional([(new ScaComp(ComparisonOperator.Equal, arguments[0], arguments[1], false), missing)], arguments[0]),
                    _ => new Conditional(
                        [.. arguments.Take(arguments.Count - 1).Select(static argument => ((ScalarOp)new ScaIsNull(argument, true), argument))],
                        arguments[^1]),
                };
            }

            default:
                throw new UnmodeledEstimateException("The expression is not a CASE expression.");
        }
    }

    private static ScalarOp Replacement(Context context, List<ScalarOp> arguments)
    {
        if (arguments[1] is not ScaConst { IsNull: false } constant)
        {
            return arguments[1];
        }

        var type = ComparedType(arguments[0], context.ColRefs);
        return context.Options.Estimator == CardinalityEstimator.New && FailsIntegerConversion(constant.Value!, type)
            ? constant
            : constant with { Value = ReplacementOfType(constant.Value!, type) };
    }

    private static bool FailsIntegerConversion(object value, SqlType? type) =>
        value is string text
        && type is { Category: SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt }
        && !long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

    private static double? Current(Context context, ScalarOp expression)
    {
        if (!HasBranchHistograms(context, expression) || expression.UsedColRefs().Count == 0)
        {
            return null;
        }

        return Walk(context, expression, [], 1.0);
    }

    private static bool HasBranchHistograms(Context context, ScalarOp expression)
    {
        var node = AsConditional(context, expression);
        return node.Branches.Select(static branch => branch.Then).Append(node.Else).All(result => result switch
        {
            ScaConst => true,
            ScaColRef column => HasHistogram(context, column.ColRef),
            ScaArithmetic when context.Predicate.Terms is not null => true,
            ScaArithmetic => throw new UnmodeledEstimateException("An arithmetic CASE branch is not modelled."),
            _ => IsConditional(result) && HasBranchHistograms(context, result),
        });
    }

    private static bool HasHistogram(Context context, ColRefId column) =>
        context.Stats.ColumnStats.TryGetValue(column, out var info) && info.LeadingStats is not null;

    private static double Walk(Context context, ScalarOp expression, List<ScalarOp> path, double scale)
    {
        var reached = new List<ScalarOp>(path);
        var matched = 0.0;
        foreach (var (fraction, when, result) in Arms(context, AsConditional(context, expression)))
        {
            matched += Leaf(context, result, when is null ? reached : [.. reached, when], scale * fraction);
            if (when is not null)
            {
                reached.Add(Negate(when));
            }
        }

        return matched;
    }

    private static double Leaf(Context context, ScalarOp result, List<ScalarOp> path, double fraction)
    {
        if (fraction <= CardEpsilon)
        {
            return 0.0;
        }

        if (IsConditional(result))
        {
            return Walk(context, result, path, fraction);
        }

        return result switch
        {
            ScaConst constant => context.Predicate.OnConstant(constant.IsNull ? null : constant.Value) ? fraction : 0.0,
            ScaColRef column => ColumnMatched(context, column, path, fraction),
            ScaArithmetic computed => ComputedMatched(context, computed, path, fraction),
            _ => throw new UnmodeledEstimateException("A CASE branch is not modelled."),
        };
    }

    private static double ComputedMatched(Context context, ScaArithmetic computed, List<ScalarOp> path, double fraction)
    {
        var columns = computed.UsedColRefs().ToList();
        if (context.Predicate.Terms is not { } terms
            || path.Exists(condition => condition is not ScaIsNull && condition.UsedColRefs().ToList().Exists(columns.Contains))
            || !EngineFunctionalHistogram.TrySelectivity(context.Stats, computed, terms, context.ColRefs, context.Options, out var selectivity))
        {
            throw new UnmodeledEstimateException("An arithmetic CASE branch is not modelled.");
        }

        return fraction * selectivity;
    }

    private static double ColumnMatched(Context context, ScaColRef column, List<ScalarOp> path, double fraction)
    {
        var onlyNullTests = path
            .Where(condition => condition.UsedColRefs().ToList().Contains(column.ColRef))
            .All(static condition => condition is ScaIsNull);
        var reached = onlyNullTests ? fraction : PathSelectivity(context, path);
        return reached * ColumnWithin(context, column, path);
    }

    private static ScalarOp Negate(ScalarOp condition) => condition switch
    {
        ScaIsNull test => new ScaIsNull(test.Child, !test.IsNotNull),
        ScaComp { IsNullSafe: false, Operator: var operation } comparison when Opposite(operation) is { } opposite =>
            comparison with { Operator = opposite },
        _ => new ScaLogical(LogicalBoolOp.Not, EquatableList.Of(condition)),
    };

    private static ComparisonOperator? Opposite(ComparisonOperator operation) => operation switch
    {
        ComparisonOperator.Equal => ComparisonOperator.NotEqual,
        ComparisonOperator.NotEqual => ComparisonOperator.Equal,
        ComparisonOperator.LessThan => ComparisonOperator.GreaterThanOrEqual,
        ComparisonOperator.LessThanOrEqual => ComparisonOperator.GreaterThan,
        ComparisonOperator.GreaterThan => ComparisonOperator.LessThanOrEqual,
        ComparisonOperator.GreaterThanOrEqual => ComparisonOperator.LessThan,
        _ => null,
    };

    private static List<ScalarOp> WithoutImplied(Context context, IReadOnlyList<ScalarOp> conjuncts)
    {
        var bounds = conjuncts.Select(ColumnBound).ToList();
        return
        [
            .. conjuncts.Where(conjunct => !(conjunct switch
            {
                ScaIsNull { IsNotNull: true, Child: ScaColRef tested } => bounds.Exists(bound => bound is { } other && other.Column == tested.ColRef),
                _ => ColumnBound(conjunct) is { Operator: ComparisonOperator.NotEqual } excluded
                    && bounds.Exists(bound => bound is { Operator: ComparisonOperator.Equal } equal
                        && equal.Column == excluded.Column
                        && Compare(equal.Value, excluded.Value, context.ColRefs.All[equal.Column.Value].Type) != 0),
            })),
        ];
    }

    private static double PathSelectivity(Context context, List<ScalarOp> conditions) =>
        conditions
            .GroupBy(static condition => string.Join(',', condition.UsedColRefs().ToList().Select(static column => column.Value).Order()))
            .Aggregate(1.0, (product, group) => product * Selectivity(context, [.. group]));

    private static double Selectivity(Context context, IReadOnlyList<ScalarOp> conditions)
    {
        var conjuncts = WithoutImplied(context, conditions);
        return conjuncts.Count == 0
            ? 1.0
            : SingleTableCeCalculator.EstimateSelectivity(
                context.Stats,
                conjuncts.Count == 1 ? conjuncts[0] : new ScaLogical(LogicalBoolOp.And, EquatableList.From(conjuncts)),
                context.ColRefs,
                context.Options);
    }

    private static double ColumnWithin(Context context, ScaColRef column, List<ScalarOp> path)
    {
        var predicate = context.Predicate.OnColumn(column);
        var own = path.Where(condition => condition.UsedColRefs().ToList().Contains(column.ColRef)).ToList();
        if (own.Count == 0)
        {
            return Selectivity(context, [predicate]);
        }

        if (own.Exists(condition => condition is ScaIsNull { IsNotNull: false, Child: ScaColRef tested } && tested.ColRef == column.ColRef))
        {
            return context.Predicate.IsNullTest ? 1.0 : 0.0;
        }

        var notNull = own.TrueForAll(condition => condition is ScaIsNull { IsNotNull: true, Child: ScaColRef tested } && tested.ColRef == column.ColRef);
        if (notNull && context.Predicate.IsNullTest)
        {
            return 0.0;
        }

        var within = Selectivity(context, own);
        if (within <= CardEpsilon)
        {
            return 0.0;
        }

        var joint = notNull ? Selectivity(context, [predicate]) : Selectivity(context, [.. own, predicate]);
        return CardinalityConstants.ClampSelectivity(joint / within);
    }

    private static double? Legacy(Context context, ScalarOp expression)
    {
        if (expression is ScaIntrinsic function && function.FunctionName.Equals("ISNULL", StringComparison.OrdinalIgnoreCase))
        {
            return LegacyIsNull(context, function);
        }

        if (context.Predicate.IsNullTest)
        {
            throw new UnmodeledEstimateException("IS NULL over a CASE expression is not modelled for the legacy cardinality estimator.");
        }

        var matched = 0.0;
        foreach (var (fraction, _, result) in Arms(context, AsConditional(context, expression)))
        {
            if (fraction <= CardEpsilon || IsConditional(result))
            {
                continue;
            }

            matched += result switch
            {
                ScaColRef column when HasHistogram(context, column.ColRef) => fraction * Selectivity(context, [context.Predicate.OnColumn(column)]),
                ScaConst { IsNull: false } constant => context.Predicate.OnConstant(constant.Value) ? fraction : 0.0,
                ScaConst => 0.0,
                _ => throw new UnmodeledEstimateException("A CASE branch without a histogram is not modelled for the legacy cardinality estimator."),
            };
        }

        return matched;
    }

    private static double? LegacyIsNull(Context context, ScaIntrinsic function)
    {
        var arguments = function.Arguments.ToList();
        if (arguments[0] is not ScaColRef column || !HasHistogram(context, column.ColRef))
        {
            return null;
        }

        var onColumn = Selectivity(context, [context.Predicate.OnColumn(column)]);
        if (arguments[1] is not ScaConst { IsNull: false } replacement)
        {
            return onColumn;
        }

        if (context.Predicate.IsNullTest)
        {
            return 0.0;
        }

        if (NullsReplaced(context, column.ColRef, replacement.Value!) is { } replaced)
        {
            return Selectivity(context with { Stats = context.Stats.WithColumns([replaced]) }, [context.Predicate.OnColumn(column)]);
        }

        return context.Predicate.OnConstant(ReplacementOfType(replacement.Value!, ComparedType(column, context.ColRefs)))
            ? onColumn + Selectivity(context, [new ScaIsNull(column, false)])
            : onColumn;
    }

    private static ColRefStatInfo? NullsReplaced(Context context, ColRefId column, object replacement)
    {
        var info = context.Stats.ColumnStats[column];
        var type = ComparedType(new ScaColRef(column), context.ColRefs);
        var value = ReplacementOfType(replacement, type);
        if (value is string text && IsTemporal(type) && ToDate(text) is { } moment)
        {
            value = moment;
        }

        if (info.LeadingStats is not { } statistic || ReplacedSteps(context.Stats, info, statistic, value) is not { } steps)
        {
            return null;
        }

        return info with
        {
            LeadingStats = statistic with { HistogramStepsRaw = steps, UniqueColumnRebuild = false },
            NullFraction = 0.0,
            IsUnique = false,
        };
    }

    private static List<CatalogHistogramStep>? ReplacedSteps(EngineStatsState stats, ColRefStatInfo info, CatalogStatisticsInfo statistic, object value)
    {
        if (statistic.HistogramSteps.All(static step => step.RangeHighKey is null))
        {
            var nullRows = statistic.HistogramSteps.Sum(static step => step.RangeRows + step.EqualRows);
            return nullRows > 0.0
                ? [new CatalogHistogramStep(value, Convert.ToString(value, CultureInfo.InvariantCulture), 0.0, nullRows, 0.0, 1.0)]
                : null;
        }

        return JoinCeCalculator.LoadLegacyStatistic(info, statistic, stats.BaseRowCount, null) is { } loaded
            && LegacyKeyDensity.IsRobust(stats.BaseRowCount, loaded.Histogram.StepCount)
                ? loaded.Histogram.ReplacingNulls(value)?.ToSteps()
                : null;
    }

    private static object ReplacementOfType(object value, SqlType? type)
    {
        if (type is null)
        {
            return value;
        }

        if (type.IsStringFamily)
        {
            var written = value is byte or short or int or long or decimal ? Convert.ToString(value, CultureInfo.InvariantCulture)! : value;
            return written is string text && type is { IsMax: false, Length: { } length } && text.Length > length
                ? text[..length]
                : written;
        }

        decimal number;
        switch (value)
        {
            case byte or short or int or long or decimal:
                number = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                break;
            case double or float when Math.Abs(Convert.ToDouble(value, CultureInfo.InvariantCulture)) < 7.9e27:
                number = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                break;
            case string written when decimal.TryParse(written, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed):
                number = parsed;
                break;
            default:
                return value;
        }

        return type.Category switch
        {
            SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt
                when Math.Abs(number) < long.MaxValue => (object)(long)Math.Truncate(number),
            SqlTypeCategory.Bit => number == 0m ? 0L : 1L,
            SqlTypeCategory.Decimal => Math.Round(number, Math.Clamp(type.Scale ?? 0, 0, 28), MidpointRounding.AwayFromZero),
            SqlTypeCategory.Money or SqlTypeCategory.SmallMoney => Math.Round(number, 4, MidpointRounding.AwayFromZero),
            _ => value,
        };
    }

    private static List<(double Fraction, ScalarOp? When, ScalarOp Result)> Arms(Context context, Conditional node)
    {
        var branches = node.Branches.ToList();
        var otherwise = node.Else;
        while (IsConditional(otherwise))
        {
            var nested = AsConditional(context, otherwise);
            branches.AddRange(nested.Branches);
            otherwise = nested.Else;
        }

        if (context.Options.Estimator == CardinalityEstimator.Legacy)
        {
            for (var i = 0; i < branches.Count; i++)
            {
                if (!IsConditional(branches[i].Then))
                {
                    continue;
                }

                var nested = AsConditional(context, branches[i].Then);
                branches.RemoveRange(i + 1, branches.Count - i - 1);
                branches.AddRange(nested.Branches);
                otherwise = nested.Else;
                while (IsConditional(otherwise))
                {
                    var deeper = AsConditional(context, otherwise);
                    branches.AddRange(deeper.Branches);
                    otherwise = deeper.Else;
                }
            }
        }

        var arms = new List<(double Fraction, ScalarOp? When, ScalarOp Result)>(branches.Count + 1);
        var remaining = 1.0;
        var taken = 0.0;
        var previous = 0.0;
        var covered = false;
        var coveredSelectivity = 0.0;
        for (var i = 0; i < branches.Count; i++)
        {
            var (when, then) = branches[i];
            var selectivity = Selectivity(context, [when]);
            if (i > 0)
            {
                taken = covered ? previous * remaining : taken + (previous * remaining);

                covered = false;
                switch (Relate(context, branches[i - 1].When, when))
                {
                    case Relation.Disjoint:
                        break;
                    case Relation.Covering:
                        covered = true;
                        coveredSelectivity = previous;
                        break;
                    default:
                        remaining = Math.Max(0.0, remaining - taken);
                        taken = 0.0;
                        break;
                }
            }

            var fraction = covered
                ? Math.Max(0.0, selectivity - coveredSelectivity) * remaining
                : selectivity * remaining;
            arms.Add((fraction, when, then));
            previous = selectivity;
        }

        arms.Add((Math.Max(0.0, 1.0 - arms.Sum(static arm => arm.Fraction)), null, otherwise));
        return arms;
    }

    private enum Relation
    {
        Unrelated,
        Disjoint,
        Covering,
    }

    private static Relation Relate(Context context, ScalarOp previous, ScalarOp current)
    {
        if (ColumnBound(previous) is not { } first
            || ColumnBound(current) is not { } second
            || first.Column != second.Column
            || !HasHistogram(context, first.Column))
        {
            return Relation.Unrelated;
        }

        if (first.Operator == ComparisonOperator.Equal && second.Operator == ComparisonOperator.Equal)
        {
            return Relation.Disjoint;
        }

        var compared = Compare(first.Value, second.Value, context.ColRefs.All[first.Column.Value].Type);
        var covers = first.Operator switch
        {
            ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual =>
                IsUpperBound(second.Operator)
                && (Holds(compared, second.Operator)
                    || (compared == 0 && (second.Operator == ComparisonOperator.LessThanOrEqual || first.Operator == ComparisonOperator.LessThan))),
            ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual =>
                IsLowerBound(second.Operator)
                && (Holds(compared, second.Operator)
                    || (compared == 0 && (second.Operator == ComparisonOperator.GreaterThanOrEqual || first.Operator == ComparisonOperator.GreaterThan))),
            ComparisonOperator.Equal => second.Operator != ComparisonOperator.NotEqual && Holds(compared, second.Operator),
            _ => false,
        };
        return covers ? Relation.Covering : Relation.Unrelated;
    }

    private static bool IsUpperBound(ComparisonOperator operation) =>
        operation is ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual;

    private static bool IsLowerBound(ComparisonOperator operation) =>
        operation is ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual;

    private static (ColRefId Column, ComparisonOperator Operator, object Value)? ColumnBound(ScalarOp condition) => condition switch
    {
        ScaComp { IsNullSafe: false, Left: ScaColRef column, Right: ScaConst { IsNull: false, Value: { } value } } comparison =>
            (column.ColRef, comparison.Operator, value),
        ScaComp { IsNullSafe: false, Left: ScaConst { IsNull: false, Value: { } value }, Right: ScaColRef column } comparison =>
            (column.ColRef, ScalarOp.FlipComparison(comparison.Operator), value),
        _ => null,
    };
}
