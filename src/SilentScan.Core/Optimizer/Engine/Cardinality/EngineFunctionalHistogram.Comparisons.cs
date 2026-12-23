using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static partial class EngineFunctionalHistogram
{
    private abstract record ComparisonNode;

    private sealed record ComparisonLeaf(ScalarOp? Expression, IReadOnlyList<(ComparisonOperator Operator, object? Value)> Bounds) : ComparisonNode;

    private sealed record ComparisonLogical(bool IsAnd, IReadOnlyList<ComparisonNode> Children) : ComparisonNode;

    private sealed record ColumnHistogram(WalkHistogram Source, SqlType ColumnType, CatalogStatisticsInfo Statistics);

    public static bool TryPredicateSelectivity(
        EngineStatsState stats,
        ScalarOp predicate,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        return options.Estimator == CardinalityEstimator.New
            && predicate is ScaLogical or ScaInList or ScaBetween
            && Parse(predicate, colRefs) is { } parsed
            && ComparesAFunction(parsed.Node)
            && TryNodeSelectivity(stats, parsed.Column, parsed.Node, colRefs, options, out selectivity);
    }

    public static Dictionary<int, (int Leader, double Selectivity)> GroupComparisons(
        EngineStatsState stats,
        IReadOnlyList<ScalarOp> conjuncts,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        var groups = new Dictionary<int, (int Leader, double Selectivity)>();
        if (options.Estimator != CardinalityEstimator.New)
        {
            return groups;
        }

        var byColumn = new Dictionary<ColRefId, List<(int Index, ComparisonNode Node)>>();
        for (var i = 0; i < conjuncts.Count; i++)
        {
            if (Parse(conjuncts[i], colRefs) is not { } parsed)
            {
                continue;
            }

            if (!byColumn.TryGetValue(parsed.Column, out var members))
            {
                members = [];
                byColumn[parsed.Column] = members;
            }

            members.Add((i, parsed.Node));
        }

        foreach (var (column, members) in byColumn)
        {
            if (!members.Exists(static member => ComparesAFunction(member.Node)))
            {
                continue;
            }

            if (HoldsOneValue(column, members, conjuncts, colRefs))
            {
                foreach (var member in members.Where(static member => ComparesAFunction(member.Node)))
                {
                    groups[member.Index] = (-1, 1.0);
                }

                continue;
            }

            if (members.Count < 2)
            {
                continue;
            }

            var node = new ComparisonLogical(true, members.ConvertAll(static member => member.Node));
            if (!TryNodeSelectivity(stats, column, node, colRefs, options, out var selectivity))
            {
                continue;
            }

            foreach (var member in members)
            {
                groups[member.Index] = (members[0].Index, selectivity);
            }
        }

        return groups;
    }

    public static List<(ColRefId Column, List<int> Arms, double Selectivity)> GroupDisjuncts(
        EngineStatsState stats,
        IReadOnlyList<ScalarOp> disjuncts,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        var groups = new List<(ColRefId Column, List<int> Arms, double Selectivity)>();
        if (options.Estimator != CardinalityEstimator.New)
        {
            return groups;
        }

        var parsed = disjuncts.Select((disjunct, index) => (Index: index, Comparison: Parse(disjunct, colRefs)))
            .Where(static item => item.Comparison is not null)
            .GroupBy(static item => item.Comparison!.Value.Column);
        foreach (var members in parsed)
        {
            var nodes = members.Select(static item => item.Comparison!.Value.Node).ToList();
            if (nodes.Count > 1
                && nodes.Exists(ComparesAFunction)
                && TryNodeSelectivity(stats, members.Key, new ComparisonLogical(false, nodes), colRefs, options, out var selectivity))
            {
                groups.Add((members.Key, members.Select(static item => item.Index).ToList(), selectivity));
            }
        }

        return groups;
    }

    private static bool HoldsOneValue(
        ColRefId column,
        List<(int Index, ComparisonNode Node)> members,
        IReadOnlyList<ScalarOp> conjuncts,
        ColRefTable colRefs)
    {
        if (conjuncts.Any(conjunct => conjunct is ScaIsNull { IsNotNull: false, Child: ScaColRef tested } && tested.ColRef.Equals(column)))
        {
            return true;
        }

        if (colRefs.All[column.Value].Type is not { } columnType)
        {
            return false;
        }

        var intervals = members
            .Where(static member => !ComparesAFunction(member.Node))
            .Select(member => ColumnElements(member.Node, columnType))
            .Where(static elements => elements is not null)
            .ToList();
        return intervals.Count > 0
            && CardUtilSql12.CombineBounds(intervals, false) is [{ Code: EngineHistogramIntervalFilter.Equal }];
    }

    private static List<IntervalElement>? ColumnElements(ComparisonNode node, SqlType columnType)
    {
        if (node is ComparisonLeaf leaf)
        {
            return Elements(leaf.Bounds, columnType, true);
        }

        var logical = (ComparisonLogical)node;
        var children = logical.Children.Select(child => ColumnElements(child, columnType)).ToList();
        if (children.Exists(static child => child is null))
        {
            return null;
        }

        return children.Count == 1 ? children[0] : CardUtilSql12.CombineBounds(children, !logical.IsAnd);
    }

    private static bool ComparesAFunction(ComparisonNode node) => node switch
    {
        ComparisonLeaf leaf => leaf.Expression is not null,
        ComparisonLogical logical => logical.Children.Any(ComparesAFunction),
        _ => false,
    };

    private static (ColRefId Column, ComparisonNode Node)? Parse(ScalarOp predicate, ColRefTable colRefs)
    {
        switch (predicate)
        {
            case ScaComp { IsNullSafe: false, Right: ScaConst { IsNull: false, Value: { } value } } comparison:
                return ParseLeaf(comparison.Left, comparison.Operator, value, colRefs);
            case ScaComp { IsNullSafe: false, Left: ScaConst { IsNull: false, Value: { } value } } comparison:
                return ParseLeaf(comparison.Right, ScalarOp.FlipComparison(comparison.Operator), value, colRefs);
            case ScaBetween { Low: ScaConst { IsNull: false, Value: { } low }, High: ScaConst { IsNull: false, Value: { } high } } between:
                return ParseLeaf(between.Column, between.IsNot ? ComparisonOperator.LessThan : ComparisonOperator.GreaterThanOrEqual, low, colRefs) is { } first
                    && ParseLeaf(between.Column, between.IsNot ? ComparisonOperator.GreaterThan : ComparisonOperator.LessThanOrEqual, high, colRefs) is { } second
                        ? (first.Column, new ComparisonLogical(!between.IsNot, [first.Node, second.Node]))
                        : null;
            case ScaInList list:
                var points = new List<(ColRefId Column, ComparisonNode Node)>(list.Values.Count);
                foreach (var item in list.Values)
                {
                    if (item is not ScaConst { IsNull: false, Value: { } member }
                        || ParseLeaf(list.Column, list.IsNot ? ComparisonOperator.NotEqual : ComparisonOperator.Equal, member, colRefs) is not { } point)
                    {
                        return null;
                    }

                    points.Add(point);
                }

                return points.Count == 0
                    ? null
                    : (points[0].Column, new ComparisonLogical(list.IsNot, points.ConvertAll(static point => point.Node)));
            case ScaLogical { Operator: LogicalBoolOp.Not } negation:
                return negation.Children.Count == 1 && Parse(negation.Children[0], colRefs) is { } inner
                    ? (inner.Column, Negate(inner.Node))
                    : null;
            case ScaLogical { Operator: LogicalBoolOp.And or LogicalBoolOp.Or } logical:
                var children = new List<ComparisonNode>(logical.Children.Count);
                ColRefId? column = null;
                foreach (var child in logical.Children)
                {
                    if (Parse(child, colRefs) is not { } parsed || (column is { } known && !known.Equals(parsed.Column)))
                    {
                        return null;
                    }

                    column = parsed.Column;
                    children.Add(parsed.Node);
                }

                return column is { } shared
                    ? (shared, new ComparisonLogical(logical.Operator == LogicalBoolOp.And, children))
                    : null;
            default:
                return null;
        }
    }

    private static (ColRefId Column, ComparisonNode Node)? ParseLeaf(ScalarOp operand, ComparisonOperator op, object value, ColRefTable colRefs)
    {
        if (op is not (ComparisonOperator.Equal or ComparisonOperator.NotEqual or ComparisonOperator.LessThan
            or ComparisonOperator.LessThanOrEqual or ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual))
        {
            return null;
        }

        if (operand is ScaColRef column)
        {
            return (column.ColRef, new ComparisonLeaf(null, [(op, value)]));
        }

        return operand is (ScaArithmetic or ScaIntrinsic) && DescribeMonotone(operand, colRefs) is { } shape
            ? (shape.Column, new ComparisonLeaf(operand, [(op, value)]))
            : null;
    }

    private static ComparisonNode Negate(ComparisonNode node) => node switch
    {
        ComparisonLogical logical => new ComparisonLogical(!logical.IsAnd, logical.Children.Select(Negate).ToList()),
        ComparisonLeaf leaf => new ComparisonLeaf(leaf.Expression, leaf.Bounds.Select(static bound => (Negated(bound.Operator), bound.Value)).ToList()),
        _ => node,
    };

    private static ComparisonOperator Negated(ComparisonOperator op) => op switch
    {
        ComparisonOperator.Equal => ComparisonOperator.NotEqual,
        ComparisonOperator.NotEqual => ComparisonOperator.Equal,
        ComparisonOperator.LessThan => ComparisonOperator.GreaterThanOrEqual,
        ComparisonOperator.LessThanOrEqual => ComparisonOperator.GreaterThan,
        ComparisonOperator.GreaterThan => ComparisonOperator.LessThanOrEqual,
        ComparisonOperator.GreaterThanOrEqual => ComparisonOperator.LessThan,
        _ => op,
    };

    private static bool TryNodeSelectivity(
        EngineStatsState stats,
        ColRefId column,
        ComparisonNode node,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        if (!stats.ColumnStats.TryGetValue(column, out var info)
            || info.LeadingStats is not { } statistics
            || colRefs.All[column.Value].Type is not { } columnType
            || IsText(columnType))
        {
            return false;
        }

        try
        {
            if (WalkHistogram.Build(statistics, columnType) is not { } source || source.Kind != WalkKeyKind.Numeric)
            {
                return false;
            }

            return TrySourceSelectivity(stats, new ColumnHistogram(source, columnType, statistics), node, colRefs, options, out selectivity);
        }
        catch (UnmodeledEstimateException)
        {
            selectivity = 0.0;
            return false;
        }
    }

    private static bool TrySourceSelectivity(
        EngineStatsState stats,
        ColumnHistogram column,
        ComparisonNode node,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        var source = column.Source;
        if (source.TotalRows <= 0.0)
        {
            selectivity = CardinalityConstants.ClampSelectivity(0.0);
            return true;
        }

        if (!TryTranslateNode(column, node, colRefs, options, out var boundaries))
        {
            return false;
        }

        if (boundaries is null
            && column.Statistics is { FilterDefinition: null, Properties: { Rows: not null, RowsSampled: not null, ModificationCounter: not null } })
        {
            var outside = HistogramEvaluator.EvaluateOutOfBounds(
                column.Statistics,
                stats.BaseRowCount,
                IsPointOrList(node) ? null : Guess(node),
                options);
            if (outside > 0.0)
            {
                selectivity = outside;
                return true;
            }
        }

        if (!EngineHistogramIntervalFilter.TryTruncate(source, boundaries, false, out var filtered) || filtered is null)
        {
            return false;
        }

        selectivity = CardinalityConstants.ClampSelectivity(EngineHistogramJoinWalk.Clamp(filtered.TotalRows / source.TotalRows));
        return true;
    }

    private static bool TryTranslateNode(
        ColumnHistogram column,
        ComparisonNode node,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        out List<EngineHistogramIntervalFilter.Boundary>? boundaries)
    {
        boundaries = null;
        if (node is ComparisonLeaf leaf)
        {
            return TryTranslateLeaf(column, leaf, colRefs, options, out boundaries);
        }

        var logical = (ComparisonLogical)node;
        var isOr = !logical.IsAnd;
        var results = new List<List<EngineHistogramIntervalFilter.Boundary>?>(logical.Children.Count);
        var columnIntervals = new List<IReadOnlyList<IntervalElement>?>();
        foreach (var child in logical.Children)
        {
            if (child is ComparisonLeaf { Expression: null } own)
            {
                if (Elements(own.Bounds, column.ColumnType, true) is not { } elements)
                {
                    return false;
                }

                columnIntervals.Add(elements);
                continue;
            }

            if (!TryTranslateNode(column, child, colRefs, options, out var translated))
            {
                return false;
            }

            results.Add(translated);
        }

        if (columnIntervals.Count > 0)
        {
            var combined = columnIntervals.Count == 1 ? columnIntervals[0] : CardUtilSql12.CombineBounds(columnIntervals, isOr);
            List<EngineHistogramIntervalFilter.Boundary>? translated = null;
            if (combined is not null
                && !FunctionIntervalTranslation.TryTranslate(column.Source, Identity(column.ColumnType), combined, options.IntervalTranslationLevel, out translated))
            {
                return false;
            }

            results.Add(translated);
        }

        boundaries = results.Count == 1 ? results[0] : CardUtilSql12.CombineBoundaries(results, isOr);
        return true;
    }

    private static bool TryTranslateLeaf(
        ColumnHistogram column,
        ComparisonLeaf leaf,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        out List<EngineHistogramIntervalFilter.Boundary>? boundaries)
    {
        boundaries = null;
        if (leaf.Expression is not { } expression)
        {
            return Elements(leaf.Bounds, column.ColumnType, true) is { } own
                && FunctionIntervalTranslation.TryTranslate(column.Source, Identity(column.ColumnType), own, options.IntervalTranslationLevel, out boundaries);
        }

        if (DescribeMonotone(expression, colRefs) is not { } shape
            || ScalarTypeBinder.InferType(expression, colRefs) is not { } resultType
            || (expression is ScaArithmetic && !IsSupportedArithmeticResult(resultType)))
        {
            return false;
        }

        var argument = new Argument(expression, column.ColumnType, shape);
        var function = new HistogramKeyFunction(
            key => Mapped(key, argument, resultType, colRefs),
            shape.Increasing,
            shape.Injective,
            shape.Discrete,
            column.ColumnType);
        return Elements(leaf.Bounds, resultType, true) is { } elements
            && FunctionIntervalTranslation.TryTranslate(column.Source, function, elements, options.IntervalTranslationLevel, out boundaries);
    }

    private static HistogramKeyFunction Identity(SqlType columnType) =>
        new(static key => key, true, true, false, columnType);

    private static bool IsPointOrList(ComparisonNode node) => node switch
    {
        ComparisonLeaf leaf => leaf.Bounds.All(static bound => bound.Operator == ComparisonOperator.Equal),
        ComparisonLogical logical => !logical.IsAnd && logical.Children.All(IsPointOrList),
        _ => false,
    };

    private static double Guess(ComparisonNode node)
    {
        if (node is ComparisonLogical logical)
        {
            var product = 1.0;
            foreach (var child in logical.Children)
            {
                var childGuess = Guess(child);
                product *= logical.IsAnd ? childGuess : 1.0 - childGuess;
            }

            return logical.IsAnd ? product : 1.0 - product;
        }

        var miss = 1.0;
        var link = 1.0;
        var open = false;
        foreach (var (op, _) in ((ComparisonLeaf)node).Bounds)
        {
            switch (op)
            {
                case ComparisonOperator.Equal:
                    miss *= 1.0 - DefaultGuess(op);
                    break;
                case ComparisonOperator.NotEqual:
                    miss *= 1.0 - (link * DefaultGuess(ComparisonOperator.LessThan));
                    link = DefaultGuess(ComparisonOperator.GreaterThan);
                    open = true;
                    break;
                case ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual:
                    miss *= 1.0 - (link * DefaultGuess(op));
                    link = 1.0;
                    open = false;
                    break;
                default:
                    link = DefaultGuess(op);
                    open = true;
                    break;
            }
        }

        if (open)
        {
            miss *= 1.0 - link;
        }

        return 1.0 - miss;
    }

    private static double DefaultGuess(ComparisonOperator op) =>
        CardUtilSql12.ProbGuessFromCmp(EngineHistogramJoinWalk.CmpCode(op) ?? 0);

    private static (object Value, int Code)? Converted(object value, int code, SqlType type)
    {
        if (ToNumber(value) is not { } number || ConvertedNumber(number, type) is not { } converted)
        {
            return (value, code);
        }

        return (converted, converted == number ? code : AdjustedCode(code, converted < number));
    }

    private static int AdjustedCode(int code, bool convertedIsSmaller) => code switch
    {
        EngineHistogramIntervalFilter.LessThan or EngineHistogramIntervalFilter.LessThanOrEqual =>
            convertedIsSmaller ? EngineHistogramIntervalFilter.LessThanOrEqual : EngineHistogramIntervalFilter.LessThan,
        EngineHistogramIntervalFilter.Equal => 0,
        EngineHistogramIntervalFilter.GreaterThan or EngineHistogramIntervalFilter.GreaterThanOrEqual =>
            convertedIsSmaller ? EngineHistogramIntervalFilter.GreaterThan : EngineHistogramIntervalFilter.GreaterThanOrEqual,
        EngineHistogramIntervalFilter.NotEqual => 7,
        _ => code,
    };

    private static decimal? ConvertedNumber(decimal number, SqlType type) => type.Category switch
    {
        SqlTypeCategory.TinyInt => Math.Clamp(decimal.Truncate(number), byte.MinValue, byte.MaxValue),
        SqlTypeCategory.SmallInt => Math.Clamp(decimal.Truncate(number), short.MinValue, short.MaxValue),
        SqlTypeCategory.Int => Math.Clamp(decimal.Truncate(number), int.MinValue, int.MaxValue),
        SqlTypeCategory.BigInt => Math.Clamp(decimal.Truncate(number), long.MinValue, long.MaxValue),
        SqlTypeCategory.Money or SqlTypeCategory.SmallMoney => Math.Round(number, 4, MidpointRounding.AwayFromZero),
        SqlTypeCategory.Decimal when type.Scale is >= 0 and <= 28 => Math.Round(number, type.Scale.Value, MidpointRounding.AwayFromZero),
        _ => null,
    };
}
